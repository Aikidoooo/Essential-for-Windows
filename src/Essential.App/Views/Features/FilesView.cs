using System.Diagnostics;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.Core.Features.Downloader;
using Essential.Core.Features.Files;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;
using Windows.UI;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 ファイル参照・統合メディア処理スタジオ：
/// 初期状態は「ファイルを選択」と「ファイル情報」ウィジェットのみを表示し、
/// 選択後は画像／動画／音声ごとのチェック式バッチ処理・リアルタイムプレビュー・最小マウス移動レイアウトを提供する。
/// </summary>
public sealed class FilesView : UserControl
{
    private enum BatchOp
    {
        Compress,
        ImageUpscale,
        BackgroundRemoval,
        VideoExtension,
        DolbyVision,
        FrameExtract,
        MakeGif,
        AudioExtension,
        AudioKey,
        AudioTrim,
        AudioMixer
    }

    private sealed class ToolCardItem
    {
        public required BatchOp Op { get; init; }
        public required Border Card { get; init; }
        public required CheckBox Check { get; init; }
        public required StackPanel DetailPanel { get; init; }
    }

    private readonly StackPanel _rootStack = new() { Spacing = 16 };
    private readonly Grid _mainGrid = new() { ColumnSpacing = 16 };
    private readonly StackPanel _leftHost = new() { Spacing = 16 };
    private readonly StackPanel _rightHost = new() { Spacing = 12 };

    private readonly InfoBar _statusBar = FluentKit.CreateStatusInfoBar();
    private readonly ProgressBar _progressBar = new() { Maximum = 100, Visibility = Visibility.Collapsed };

    private ReferencedFile? _selected;
    private string _outputDir = YtDlpDownloadEngine.DefaultOutputDirectory;
    private CancellationTokenSource? _opCts;
    private CancellationTokenSource? _framePreviewCts;
    private bool _isBusy;
    private bool _isPickingFile;
    private bool _isFullscreenOpen;
    private Action? _closeFullscreenOverlay;

    // プレビュー要素（切替時にハンドル解放）
    private MediaPlayerElement? _activeMediaPlayer;
    private DispatcherTimer? _videoTransportTimer;
    private Image? _videoFrameImage;
    private byte[]? _latestVideoFrameBytes;
    private Image? _audioWaveImage;
    private float[]? _cachedWavePeaks;

    // 選択済み操作とパラメータ状態
    private readonly HashSet<BatchOp> _checkedOps = [];
    private readonly List<ToolCardItem> _toolCards = [];
    private Button? _executeBatchBtn;

    // 圧縮設定
    private int _compressMb = 20;
    private bool _compressCustom;

    // 画像高画質化設定
    private UpscaleMode _upscaleMode = UpscaleMode.Quality;

    // 動画・音声拡張子変換設定
    private OutputVideoCodec _videoCodec = OutputVideoCodec.H264;
    private VideoContainerFormat _videoTargetFormat = VideoContainerFormat.Mp4;
    private VideoContainerFormat _audioTargetFormat = VideoContainerFormat.Mp3;

    // フレーム切り取り設定
    private long _frameMillis;
    private TextBlock? _frameTimeLabel;
    private NumberBox? _frameSecBox;
    private Slider? _frameSlider;

    // GIF設定
    private GifPreset _gifPreset = GifPreset.Standard;

    // 音声キー・切り取り設定
    private int _audioKeySemitones;
    private long _trimStartMs;
    private long _trimEndMs;

    // 6ステムミキサー
    private readonly Dictionary<string, Slider> _stemSliders = new();
    private IReadOnlyDictionary<string, string>? _separatedStems;
    private string? _lastStemsDir;
    private StackPanel? _stemsResultPanel;

    public FilesView(Action onBack)
    {
        _rootStack.Children.Add(FluentKit.CreateFeatureHeader(
            "ファイル参照",
            onBack,
            FluentKit.CreateSecondaryButton("保存先を開く", (_, _) =>
            {
                Directory.CreateDirectory(_outputDir);
                Process.Start(new ProcessStartInfo { FileName = _outputDir, UseShellExecute = true });
            })));

        _rootStack.Children.Add(_mainGrid);
        Content = FluentKit.WrapCenteredPage(_rootStack, 1140);
        Unloaded += (_, _) => ReleaseMediaPreview();
        RebuildWorkspace();
    }

    private void ReleaseMediaPreview()
    {
        _closeFullscreenOverlay?.Invoke();
        _framePreviewCts?.Cancel();
        if (_videoTransportTimer is not null)
        {
            _videoTransportTimer.Stop();
            _videoTransportTimer = null;
        }
        if (_activeMediaPlayer is not null)
        {
            try
            {
                _activeMediaPlayer.MediaPlayer?.Pause();
                _activeMediaPlayer.Source = null;
            }
            catch { }
            _activeMediaPlayer = null;
        }
        _videoFrameImage = null;
        _latestVideoFrameBytes = null;
        _audioWaveImage = null;
    }

    private void RebuildWorkspace()
    {
        ReleaseMediaPreview();
        _mainGrid.Children.Clear();
        _mainGrid.ColumnDefinitions.Clear();
        _leftHost.Children.Clear();
        _rightHost.Children.Clear();
        _toolCards.Clear();

        if (_selected is null)
        {
            // 初期状態：ファイルを選択するボタン + ファイル情報ウィジェットのみ
            _mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var pickCard = BuildInitialPickerCard();
            var infoCard = BuildFileInfoWidget(null);

            Grid.SetColumn(pickCard, 0);
            Grid.SetColumn(infoCard, 1);
            _mainGrid.Children.Add(pickCard);
            _mainGrid.Children.Add(infoCard);
            ProgressiveMotion.AnimateEntrance(_mainGrid, 0);
            return;
        }

        // ファイル選択後：左(ファイル情報＆プレビュー) / 右(操作チェックリスト＆実行)
        _mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        _mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.22, GridUnitType.Star) });

        _leftHost.Children.Add(BuildFileInfoWidget(_selected));
        _rightHost.Children.Add(BuildBatchOperationsCard(_selected));

        Grid.SetColumn(_leftHost, 0);
        Grid.SetColumn(_rightHost, 1);
        _mainGrid.Children.Add(_leftHost);
        _mainGrid.Children.Add(_rightHost);
        ProgressiveMotion.AnimateEntrance(_mainGrid, 0);
    }

    private Border BuildInitialPickerCard()
    {
        var pickBtn = FluentKit.CreatePrimaryButton("ファイルを選択", async (_, _) => await PickFileAsync());
        pickBtn.HorizontalAlignment = HorizontalAlignment.Center;
        pickBtn.Padding = new Thickness(24, 10, 24, 10);
        // ボタン押下イベントが親の dropZone.Tapped へ伝播してピッカーが二重に開くのを防ぐ
        pickBtn.Tapped += (_, e) => e.Handled = true;

        var dropZone = new Border
        {
            MinHeight = 260,
            CornerRadius = new CornerRadius(8),
            BorderBrush = FluentKit.ResourceBrush("EssentialAccentBrush"),
            BorderThickness = new Thickness(1.5),
            Background = FluentKit.ResourceBrush("EssentialCardSecondaryFillBrush"),
            AllowDrop = true,
            Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 14,
                Padding = new Thickness(24),
                Children =
                {
                    new FontIcon { Glyph = "\uE8E5", FontSize = 36, Foreground = FluentKit.ResourceBrush("EssentialAccentBrush") },
                    new TextBlock
                    {
                        Text = "画像・動画・音声ファイルを参照",
                        Style = FluentKit.ResourceStyle("EssentialSectionTitleStyle"),
                        HorizontalAlignment = HorizontalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = "ここへファイルをドロップするか、下のボタンから選択してください",
                        Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                        TextAlignment = TextAlignment.Center
                    },
                    pickBtn
                }
            }
        };

        dropZone.DragOver += (_, e) =>
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
            }
        };
        dropZone.Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.FirstOrDefault() is StorageFile file && !string.IsNullOrWhiteSpace(file.Path))
            {
                LoadSelectedFile(file.Path);
            }
        };
        dropZone.Tapped += async (_, e) =>
        {
            if (_isPickingFile || IsDescendantOfButton(e.OriginalSource as DependencyObject)) return;
            await PickFileAsync();
        };

        return FluentKit.CreateWidgetCard("ファイルを選択", "\uE8B7", 0xFF0078D4u, dropZone);
    }

    private Border BuildFileInfoWidget(ReferencedFile? file)
    {
        var stack = new StackPanel { Spacing = 12 };

        // ファイル名・サイズ・形式 メタ行
        var metaTable = new Grid { ColumnSpacing = 12, RowSpacing = 6 };
        metaTable.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        metaTable.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaTable.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        metaTable.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        metaTable.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void AddMetaRow(int row, string label, string value)
        {
            var l = new TextBlock { Text = label, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), VerticalAlignment = VerticalAlignment.Center };
            var v = new TextBlock { Text = value, Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetRow(l, row); Grid.SetColumn(l, 0);
            Grid.SetRow(v, row); Grid.SetColumn(v, 1);
            metaTable.Children.Add(l);
            metaTable.Children.Add(v);
        }

        if (file is null)
        {
            AddMetaRow(0, "ファイル名", "—");
            AddMetaRow(1, "サイズ", "—");
            AddMetaRow(2, "形式", "—");
        }
        else
        {
            string sizeLabel = file.SizeBytes >= 1024 * 1024
                ? $"{file.SizeBytes / (1024.0 * 1024.0):F2} MB"
                : $"{file.SizeBytes / 1024.0:F1} KB";
            string ext = Path.GetExtension(file.FilePath).TrimStart('.').ToUpperInvariant();
            string formatLabel = file.Type switch
            {
                ReferencedMediaType.Image => $"{ext} · {file.WidthPixels}×{file.HeightPixels}",
                ReferencedMediaType.Video => $"{ext} · {file.WidthPixels}×{file.HeightPixels} · {file.DurationMillis / 1000.0:F1}秒" + (file.IsDolbyVision ? " · Dolby Vision" : ""),
                _ => $"{ext} · {file.DurationMillis / 1000.0:F1}秒" + (!string.IsNullOrWhiteSpace(file.VideoCodec) ? $" · {file.VideoCodec}" : "")
            };
            AddMetaRow(0, "ファイル名", file.Name);
            AddMetaRow(1, "サイズ", sizeLabel);
            AddMetaRow(2, "形式", formatLabel);
        }

        stack.Children.Add(FluentKit.CreateCard(metaTable, new Thickness(12, 10, 12, 10), 6, secondary: true));

        // プレビュー領域
        var previewBox = new Border
        {
            MinHeight = 230,
            MaxHeight = 320,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(40, 20, 24, 32)),
            BorderBrush = FluentKit.ResourceBrush("EssentialCardStrokeBrush"),
            BorderThickness = new Thickness(1)
        };

        if (file is null)
        {
            previewBox.Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uEB9F", FontSize = 28, Foreground = FluentKit.ResourceBrush("EssentialMutedTextBrush") },
                    new TextBlock { Text = "ファイルプレビュー", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") }
                }
            };
            stack.Children.Add(previewBox);
            return FluentKit.CreateWidgetCard("ファイル情報", "\uE946", 0xFF107C10u, stack);
        }

        if (file.Type == ReferencedMediaType.Image)
        {
            previewBox.MinHeight = 240;
            previewBox.MaxHeight = 340;
            var img = new Image { MaxHeight = 340, Stretch = Stretch.Uniform };
            img.Source = CreateFullQualityImageSource(file.FilePath, img);
            previewBox.Child = img;
            AttachLongPressFullscreen(previewBox, file);
        }
        else if (file.Type == ReferencedMediaType.Video)
        {
            // 動画上に標準オーバーレイが被らないよう標準 TransportControls を無効化し、映像下部に専用操作バーを配置する
            previewBox.MinHeight = 240;
            previewBox.MaxHeight = 340;
            var playerEl = new MediaPlayerElement
            {
                AreTransportControlsEnabled = false,
                AutoPlay = false,
                Stretch = Stretch.Uniform,
                MinHeight = 240,
                MaxHeight = 340
            };
            try
            {
                playerEl.Source = MediaSource.CreateFromUri(new Uri(file.FilePath));
            }
            catch { }
            _activeMediaPlayer = playerEl;

            _videoFrameImage = new Image
            {
                MaxHeight = 340,
                Stretch = Stretch.Uniform,
                Visibility = Visibility.Collapsed
            };

            previewBox.Child = new Grid { Children = { playerEl, _videoFrameImage } };
            stack.Children.Add(previewBox);

            // 映像の下に独立配置する再生コントロールバー
            double totalDurationMs = file.DurationMillis > 0 ? file.DurationMillis : 1000.0;
            var playPauseIcon = new FontIcon { Glyph = "\uE768", FontSize = 13 };
            var playPauseBtn = new Button
            {
                Width = 34,
                Height = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Style = FluentKit.ResourceStyle("EssentialSecondaryActionButtonStyle"),
                Content = playPauseIcon,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(playPauseBtn, "再生 / 一時停止");
            ProgressiveMotion.AttachPressSpring(playPauseBtn, 0.95f);

            var back5Btn = FluentKit.CreateSubtleButton("-5秒");
            back5Btn.Padding = new Thickness(8, 3, 8, 3);
            back5Btn.MinHeight = 28;
            back5Btn.FontSize = 11;

            var fwd5Btn = FluentKit.CreateSubtleButton("+5秒");
            fwd5Btn.Padding = new Thickness(8, 3, 8, 3);
            fwd5Btn.MinHeight = 28;
            fwd5Btn.FontSize = 11;

            var muteIcon = new FontIcon { Glyph = "\uE767", FontSize = 13 };
            var muteBtn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Style = FluentKit.ResourceStyle("EssentialSubtleActionButtonStyle"),
                Content = muteIcon,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(muteBtn, "ミュート切替");
            ProgressiveMotion.AttachPressSpring(muteBtn, 0.95f);

            var currentTimeText = new TextBlock
            {
                Text = "0:00",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(currentTimeText, FontNumeralAlignment.Tabular);

            var totalTimeText = new TextBlock
            {
                Text = FormatShortMediaTime(TimeSpan.FromMilliseconds(totalDurationMs)),
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(totalTimeText, FontNumeralAlignment.Tabular);

            var seekSlider = new Slider
            {
                Minimum = 0,
                Maximum = totalDurationMs,
                Value = 0,
                StepFrequency = 50,
                VerticalAlignment = VerticalAlignment.Center,
                IsThumbToolTipEnabled = false
            };

            var togglePreviewBtn = FluentKit.CreateSubtleButton("切出フレーム確認切替", (_, _) =>
            {
                if (_videoFrameImage is null) return;
                bool showFrame = _videoFrameImage.Visibility == Visibility.Collapsed;
                if (showFrame)
                {
                    try { playerEl.MediaPlayer?.Pause(); } catch { }
                }
                _videoFrameImage.Visibility = showFrame ? Visibility.Visible : Visibility.Collapsed;
                playerEl.Visibility = showFrame ? Visibility.Collapsed : Visibility.Visible;
                if (showFrame) _ = RefreshVideoFramePreviewAsync();
            });
            togglePreviewBtn.MinHeight = 28;
            togglePreviewBtn.Padding = new Thickness(10, 3, 10, 3);
            togglePreviewBtn.FontSize = 11;

            void TogglePlayPause()
            {
                if (playerEl.MediaPlayer is not { } mp) return;
                if (mp.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                    mp.Pause();
                else
                    mp.Play();
            }

            void JumpSeconds(double deltaSec)
            {
                if (playerEl.MediaPlayer is not { } mp) return;
                double maxMs = mp.PlaybackSession.NaturalDuration.TotalMilliseconds;
                if (maxMs <= 0) maxMs = totalDurationMs;
                double next = Math.Clamp(mp.PlaybackSession.Position.TotalMilliseconds + deltaSec * 1000.0, 0.0, maxMs);
                mp.PlaybackSession.Position = TimeSpan.FromMilliseconds(next);
            }

            bool isSyncingSlider = false;
            playPauseBtn.Click += (_, _) => TogglePlayPause();
            bool suppressNextTap = AttachLongPressFullscreen(previewBox, file, () => suppressNextTap = true);
            playerEl.Tapped += (_, _) =>
            {
                if (suppressNextTap)
                {
                    suppressNextTap = false;
                    return;
                }
                TogglePlayPause();
            };
            back5Btn.Click += (_, _) => JumpSeconds(-5);
            fwd5Btn.Click += (_, _) => JumpSeconds(5);
            muteBtn.Click += (_, _) =>
            {
                if (playerEl.MediaPlayer is not { } mp) return;
                mp.IsMuted = !mp.IsMuted;
                muteIcon.Glyph = mp.IsMuted ? "\uE74F" : "\uE767";
            };
            seekSlider.ValueChanged += (_, e) =>
            {
                if (isSyncingSlider) return;
                if (playerEl.MediaPlayer is not { } mp) return;
                try
                {
                    mp.PlaybackSession.Position = TimeSpan.FromMilliseconds(e.NewValue);
                    currentTimeText.Text = FormatShortMediaTime(TimeSpan.FromMilliseconds(e.NewValue));
                }
                catch { }
            };

            var transportTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            transportTimer.Tick += (_, _) =>
            {
                if (playerEl.MediaPlayer is not { } mp) return;
                try
                {
                    var session = mp.PlaybackSession;
                    playPauseIcon.Glyph = session.PlaybackState == MediaPlaybackState.Playing ? "\uE769" : "\uE768";
                    muteIcon.Glyph = mp.IsMuted ? "\uE74F" : "\uE767";

                    double natMs = session.NaturalDuration.TotalMilliseconds;
                    if (natMs > 0 && Math.Abs(seekSlider.Maximum - natMs) > 100)
                    {
                        seekSlider.Maximum = natMs;
                        totalTimeText.Text = FormatShortMediaTime(session.NaturalDuration);
                    }
                    double posMs = Math.Clamp(session.Position.TotalMilliseconds, 0.0, seekSlider.Maximum);
                    currentTimeText.Text = FormatShortMediaTime(session.Position);
                    if (Math.Abs(seekSlider.Value - posMs) > 40)
                    {
                        isSyncingSlider = true;
                        try { seekSlider.Value = posMs; }
                        finally { isSyncingSlider = false; }
                    }
                }
                catch { }
            };
            _videoTransportTimer = transportTimer;
            transportTimer.Start();

            var seekRow = new Grid { ColumnSpacing = 8 };
            seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            seekRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(currentTimeText, 0);
            Grid.SetColumn(seekSlider, 1);
            Grid.SetColumn(totalTimeText, 2);
            seekRow.Children.Add(currentTimeText);
            seekRow.Children.Add(seekSlider);
            seekRow.Children.Add(totalTimeText);

            var buttonRow = new Grid { ColumnSpacing = 6 };
            buttonRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttonRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var leftControls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { playPauseBtn, back5Btn, fwd5Btn, muteBtn }
            };
            Grid.SetColumn(leftControls, 0);
            Grid.SetColumn(togglePreviewBtn, 1);
            buttonRow.Children.Add(leftControls);
            buttonRow.Children.Add(togglePreviewBtn);

            var transportCard = FluentKit.CreateCard(new StackPanel
            {
                Spacing = 4,
                Children = { seekRow, buttonRow }
            }, new Thickness(12, 8, 12, 8), 8, secondary: true);

            stack.Children.Add(transportCard);
        }
        else
        {
            var playerEl = new MediaPlayerElement
            {
                AreTransportControlsEnabled = true,
                AutoPlay = false,
                Height = 96
            };
            try
            {
                playerEl.Source = MediaSource.CreateFromUri(new Uri(file.FilePath));
            }
            catch { }
            _activeMediaPlayer = playerEl;

            _audioWaveImage = new Image { Height = 104, Stretch = Stretch.Fill };
            previewBox.MinHeight = 200;
            previewBox.Padding = new Thickness(10);
            previewBox.Child = new StackPanel
            {
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _audioWaveImage, playerEl }
            };
            _ = LoadAudioWaveformAsync(file.FilePath);
        }

        if (file.Type != ReferencedMediaType.Video)
        {
            stack.Children.Add(previewBox);
        }

        // 保存先 & ファイル変更アクション（左パネル下部）
        var folderBtn = FluentKit.CreateSecondaryButton("保存先を変更", async (_, _) =>
        {
            var picked = await Win32PlatformHelper.PickFolderAsync();
            if (picked is not null)
            {
                _outputDir = picked;
                RebuildWorkspace();
            }
        });
        var folderCaption = new TextBlock
        {
            Text = $"保存先: {_outputDir}",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(folderCaption, 0);
        Grid.SetColumn(folderBtn, 1);
        folderRow.Children.Add(folderCaption);
        folderRow.Children.Add(folderBtn);
        stack.Children.Add(folderRow);

        var changeBtn = FluentKit.CreateSubtleButton("ファイルを変更", async (_, _) => await PickFileAsync());
        return FluentKit.CreateWidgetCard("ファイル情報", "\uE946", 0xFF107C10u, stack, changeBtn);
    }

    private Border BuildBatchOperationsCard(ReferencedFile file)
    {
        var listStack = new StackPanel { Spacing = 8 };

        switch (file.Type)
        {
            case ReferencedMediaType.Image:
                listStack.Children.Add(BuildUpscaleToolCard());
                listStack.Children.Add(BuildCompressToolCard());
                listStack.Children.Add(BuildBackgroundRemovalToolCard());
                break;

            case ReferencedMediaType.Video:
                listStack.Children.Add(BuildCompressToolCard());
                listStack.Children.Add(BuildVideoExtensionToolCard());
                listStack.Children.Add(BuildDolbyVisionToolCard(file));
                listStack.Children.Add(BuildFrameExtractToolCard(file));
                listStack.Children.Add(BuildMakeGifToolCard());
                listStack.Children.Add(BuildAudioMixerToolCard());
                break;

            case ReferencedMediaType.Audio:
                listStack.Children.Add(BuildCompressToolCard());
                listStack.Children.Add(BuildAudioExtensionToolCard());
                listStack.Children.Add(BuildAudioKeyToolCard());
                listStack.Children.Add(BuildAudioTrimToolCard(file));
                listStack.Children.Add(BuildAudioMixerToolCard());
                break;
        }

        _executeBatchBtn = FluentKit.CreatePrimaryButton("実行", async (_, _) => await ExecuteBatchAsync());
        _executeBatchBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _executeBatchBtn.MinHeight = 40;

        var body = new StackPanel
        {
            Spacing = 12,
            Children = { listStack, _executeBatchBtn, _progressBar, _statusBar }
        };

        ApplyOperationExclusionStates();
        return FluentKit.CreateWidgetCard("処理メニュー（複数選択でまとめて実行）", "\uE90F", 0xFFD83B01u, body);
    }

    private Border CreateSelectableToolCard(BatchOp op, string title, UIElement? detailContent)
    {
        var check = new CheckBox
        {
            Content = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14 },
            IsChecked = _checkedOps.Contains(op),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var detailPanel = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(28, 6, 0, 2),
            Visibility = _checkedOps.Contains(op) && detailContent is not null ? Visibility.Visible : Visibility.Collapsed
        };
        if (detailContent is not null) detailPanel.Children.Add(detailContent);

        check.Click += (_, _) =>
        {
            bool isChecked = check.IsChecked == true;
            if (isChecked)
            {
                if (op is BatchOp.MakeGif or BatchOp.AudioMixer)
                {
                    // GIF化・ボーカル楽器ミキサーは単独のみ動作
                    _checkedOps.Clear();
                }
                else
                {
                    _checkedOps.Remove(BatchOp.MakeGif);
                    _checkedOps.Remove(BatchOp.AudioMixer);
                }
                _checkedOps.Add(op);
            }
            else
            {
                _checkedOps.Remove(op);
            }
            ApplyOperationExclusionStates();
        };

        var stack = new StackPanel { Spacing = 2, Children = { check, detailPanel } };
        var card = FluentKit.CreateCard(stack, new Thickness(12, 8, 12, 8), 8, secondary: true);
        _toolCards.Add(new ToolCardItem { Op = op, Card = card, Check = check, DetailPanel = detailPanel });
        return card;
    }

    private void ApplyOperationExclusionStates()
    {
        bool gifExclusive = _checkedOps.Contains(BatchOp.MakeGif);
        bool mixerExclusive = _checkedOps.Contains(BatchOp.AudioMixer);

        foreach (var item in _toolCards)
        {
            bool isChecked = _checkedOps.Contains(item.Op);
            item.Check.IsChecked = isChecked;

            bool blocked = (gifExclusive && item.Op != BatchOp.MakeGif) ||
                           (mixerExclusive && item.Op != BatchOp.AudioMixer);
            item.Check.IsEnabled = !_isBusy && !blocked;
            item.Card.Opacity = blocked ? 0.45 : 1.0;
            item.DetailPanel.Visibility = isChecked && !blocked && item.DetailPanel.Children.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (_executeBatchBtn is not null)
        {
            _executeBatchBtn.IsEnabled = !_isBusy && _checkedOps.Count > 0;
            _executeBatchBtn.Content = _checkedOps.Count == 0
                ? "処理を選択してください"
                : mixerExclusive
                    ? "6ステム分離を実行"
                    : $"選択した処理を実行（{_checkedOps.Count}件）";
        }
    }

    private Border BuildCompressToolCard()
    {
        var presetGrid = new Grid { ColumnSpacing = 6 };
        var customBox = new NumberBox
        {
            Header = "目標サイズ (MB)",
            Value = _compressMb,
            Minimum = 1,
            Maximum = 2000,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Visibility = _compressCustom ? Visibility.Visible : Visibility.Collapsed
        };
        customBox.ValueChanged += (_, e) =>
        {
            if (!double.IsNaN(e.NewValue)) _compressMb = Math.Clamp((int)e.NewValue, 1, 2000);
        };

        var options = new (string Label, int? Mb)[]
        {
            ("20MB以下", 20), ("50MB以下", 50), ("100MB以下", 100), ("500MB以下", 500), ("自由", null)
        };
        var buttons = new List<Button>();

        void RefreshButtons()
        {
            for (int i = 0; i < options.Length; i++)
            {
                bool active = options[i].Mb is { } mb ? (!_compressCustom && _compressMb == mb) : _compressCustom;
                buttons[i].Style = FluentKit.ResourceStyle(active ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
            }
            customBox.Visibility = _compressCustom ? Visibility.Visible : Visibility.Collapsed;
        }

        for (int i = 0; i < options.Length; i++)
        {
            presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var opt = options[i];
            var btn = FluentKit.CreateSecondaryButton(opt.Label, (_, _) =>
            {
                if (opt.Mb is { } mb)
                {
                    _compressCustom = false;
                    _compressMb = mb;
                    customBox.Value = mb;
                }
                else
                {
                    _compressCustom = true;
                }
                RefreshButtons();
            });
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btn.Padding = new Thickness(6, 5, 6, 5);
            btn.FontSize = 12;
            buttons.Add(btn);
            Grid.SetColumn(btn, i);
            presetGrid.Children.Add(btn);
        }
        RefreshButtons();

        return CreateSelectableToolCard(BatchOp.Compress, "圧縮", new StackPanel { Spacing = 8, Children = { presetGrid, customBox } });
    }

    private Border BuildUpscaleToolCard()
    {
        var grid = new Grid { ColumnSpacing = 8 };
        var modes = new (UpscaleMode Mode, string Label)[]
        {
            (UpscaleMode.Fast, "高速"),
            (UpscaleMode.Quality, "高画質化"),
            (UpscaleMode.Ultra, "超高画質化")
        };
        var btns = new List<Button>();
        var hint = new TextBlock { Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };

        void Refresh()
        {
            for (int i = 0; i < modes.Length; i++)
            {
                bool active = modes[i].Mode == _upscaleMode;
                btns[i].Style = FluentKit.ResourceStyle(active ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
            }
            hint.Text = _upscaleMode switch
            {
                UpscaleMode.Fast => "高速モデル (x4v3): 軽量・最短時間で高解像度化",
                UpscaleMode.Quality => "標準高画質 (x2): 輪郭の自然さと速度を両立",
                _ => "超高画質 (x4): 高重複タイル処理で最高精度のディテール復元"
            };
        }

        for (int i = 0; i < modes.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var m = modes[i];
            var btn = FluentKit.CreateSecondaryButton(m.Label, (_, _) =>
            {
                _upscaleMode = m.Mode;
                Refresh();
            });
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btns.Add(btn);
            Grid.SetColumn(btn, i);
            grid.Children.Add(btn);
        }
        Refresh();

        return CreateSelectableToolCard(BatchOp.ImageUpscale, "画像高画質化 (AI)", new StackPanel { Spacing = 6, Children = { grid, hint } });
    }

    private Border BuildBackgroundRemovalToolCard()
    {
        var note = new TextBlock
        {
            Text = "U²-Netp AI モデルで背景を透明化した PNG を出力します（高画質化・圧縮の後に実行されます）。",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        };
        return CreateSelectableToolCard(BatchOp.BackgroundRemoval, "背景透過", note);
    }

    private Border BuildVideoExtensionToolCard()
    {
        var codecGrid = new Grid { ColumnSpacing = 8 };
        codecGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        codecGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var h264Btn = FluentKit.CreateSecondaryButton("H.264", null!);
        var h265Btn = FluentKit.CreateSecondaryButton("H.265", null!);
        h264Btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        h265Btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(h264Btn, 0);
        Grid.SetColumn(h265Btn, 1);
        codecGrid.Children.Add(h264Btn);
        codecGrid.Children.Add(h265Btn);

        var videoFmts = new[] { VideoContainerFormat.Mp4, VideoContainerFormat.Mkv, VideoContainerFormat.Mov, VideoContainerFormat.Webm, VideoContainerFormat.Avi };
        var audioFmts = new[] { VideoContainerFormat.Mp3, VideoContainerFormat.Aac, VideoContainerFormat.Ogg, VideoContainerFormat.Flac, VideoContainerFormat.Opus };

        var vGrid = new Grid { ColumnSpacing = 6 };
        var aGrid = new Grid { ColumnSpacing = 6 };
        var fmtButtons = new Dictionary<VideoContainerFormat, Button>();

        void RefreshFormatUi()
        {
            bool codecApplicable = !FfmpegRunner.IsAudioOnlyFormat(_videoTargetFormat) && _videoTargetFormat != VideoContainerFormat.Webm;
            h264Btn.IsEnabled = codecApplicable;
            h265Btn.IsEnabled = codecApplicable;
            h264Btn.Style = FluentKit.ResourceStyle(_videoCodec == OutputVideoCodec.H264 ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
            h265Btn.Style = FluentKit.ResourceStyle(_videoCodec == OutputVideoCodec.H265 ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");

            foreach (var kv in fmtButtons)
            {
                kv.Value.Style = FluentKit.ResourceStyle(kv.Key == _videoTargetFormat ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
            }
        }

        h264Btn.Click += (_, _) => { _videoCodec = OutputVideoCodec.H264; RefreshFormatUi(); };
        h265Btn.Click += (_, _) => { _videoCodec = OutputVideoCodec.H265; RefreshFormatUi(); };

        void PopulateFormatRow(Grid targetGrid, VideoContainerFormat[] items)
        {
            for (int i = 0; i < items.Length; i++)
            {
                targetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var fmt = items[i];
                var btn = FluentKit.CreateSecondaryButton(fmt == VideoContainerFormat.Webm ? "WebM" : fmt.ToString().ToLowerInvariant(), (_, _) =>
                {
                    _videoTargetFormat = fmt;
                    RefreshFormatUi();
                });
                btn.HorizontalAlignment = HorizontalAlignment.Stretch;
                btn.Padding = new Thickness(4, 5, 4, 5);
                fmtButtons[fmt] = btn;
                Grid.SetColumn(btn, i);
                targetGrid.Children.Add(btn);
            }
        }

        PopulateFormatRow(vGrid, videoFmts);
        PopulateFormatRow(aGrid, audioFmts);
        RefreshFormatUi();

        var content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "映像コーデック", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                codecGrid,
                new TextBlock { Text = "動画コンテナ", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                vGrid,
                new TextBlock { Text = "音声として切り取り", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                aGrid
            }
        };
        return CreateSelectableToolCard(BatchOp.VideoExtension, "拡張子変換（動画 / 音声切り取り）", content);
    }

    private Border BuildDolbyVisionToolCard(ReferencedFile file)
    {
        var label = new TextBlock
        {
            Text = file.IsDolbyVision
                ? "Dolby Vision 映像を検出しました。標準 BT.709 (SDR) へ変換します。"
                : "Dolby Vision 未使用の動画です（必要時は標準 SDR 再エンコードを実行できます）。",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        };
        return CreateSelectableToolCard(BatchOp.DolbyVision, "Dolby Vision 変換", label);
    }

    private Border BuildFrameExtractToolCard(ReferencedFile file)
    {
        long maxMs = Math.Max(1L, file.DurationMillis);
        double fps = file.FrameRate > 0f ? file.FrameRate : 30.0;
        long frameMs = Math.Max(1L, (long)Math.Round(1000.0 / fps));

        _frameTimeLabel = new TextBlock { Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"), FontSize = 13 };
        _frameSecBox = new NumberBox
        {
            Header = "位置 (秒)",
            Minimum = 0,
            Maximum = maxMs / 1000.0,
            SmallChange = frameMs / 1000.0,
            Value = _frameMillis / 1000.0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };
        _frameSlider = new Slider
        {
            Minimum = 0,
            Maximum = maxMs,
            Value = _frameMillis
        };

        void SyncFramePosition(long ms, bool seekPlayer)
        {
            _frameMillis = Math.Clamp(ms, 0L, maxMs);
            long frameNo = (long)Math.Round(_frameMillis / 1000.0 * fps);
            if (_frameTimeLabel is not null)
                _frameTimeLabel.Text = $"{_frameMillis / 1000.0:F2} 秒  (約 {frameNo} フレーム / {fps:F1} fps)";
            if (_frameSlider is not null && Math.Abs(_frameSlider.Value - _frameMillis) > 1)
                _frameSlider.Value = _frameMillis;
            if (_frameSecBox is not null && Math.Abs(_frameSecBox.Value - _frameMillis / 1000.0) > 0.005)
                _frameSecBox.Value = Math.Round(_frameMillis / 1000.0, 3);

            if (seekPlayer && _activeMediaPlayer?.MediaPlayer is { } mp)
            {
                try { mp.PlaybackSession.Position = TimeSpan.FromMilliseconds(_frameMillis); } catch { }
            }
            if (_videoFrameImage?.Visibility == Visibility.Visible)
            {
                _ = RefreshVideoFramePreviewAsync();
            }
        }

        _frameSlider.ValueChanged += (_, e) => SyncFramePosition((long)e.NewValue, true);
        _frameSecBox.ValueChanged += (_, e) =>
        {
            if (!double.IsNaN(e.NewValue)) SyncFramePosition((long)Math.Round(e.NewValue * 1000.0), true);
        };

        var stepGrid = new Grid { ColumnSpacing = 6 };
        var steps = new (string Label, long Delta)[]
        {
            ("-10フレーム", -frameMs * 10),
            ("-1フレーム", -frameMs),
            ("+1フレーム", frameMs),
            ("+10フレーム", frameMs * 10)
        };
        for (int i = 0; i < steps.Length; i++)
        {
            stepGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var st = steps[i];
            var btn = FluentKit.CreateSecondaryButton(st.Label, (_, _) => SyncFramePosition(_frameMillis + st.Delta, true));
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btn.Padding = new Thickness(4, 5, 4, 5);
            btn.FontSize = 12;
            Grid.SetColumn(btn, i);
            stepGrid.Children.Add(btn);
        }

        var captureFromPlayerBtn = FluentKit.CreateSubtleButton("現在の再生位置を取得", (_, _) =>
        {
            if (_activeMediaPlayer?.MediaPlayer is { } mp)
            {
                try { SyncFramePosition((long)mp.PlaybackSession.Position.TotalMilliseconds, false); } catch { }
            }
        });
        captureFromPlayerBtn.HorizontalAlignment = HorizontalAlignment.Right;

        SyncFramePosition(_frameMillis, false);
        var content = new StackPanel
        {
            Spacing = 8,
            Children = { _frameTimeLabel, _frameSlider, _frameSecBox, stepGrid, captureFromPlayerBtn }
        };
        return CreateSelectableToolCard(BatchOp.FrameExtract, "フレーム切り取り", content);
    }

    private Border BuildMakeGifToolCard()
    {
        var grid = new Grid { ColumnSpacing = 8 };
        var presets = new (GifPreset Preset, string Label)[]
        {
            (GifPreset.Compact, "軽量 (8fps)"),
            (GifPreset.Standard, "標準 (12fps)"),
            (GifPreset.Smooth, "滑らか (20fps)")
        };
        var btns = new List<Button>();

        void Refresh()
        {
            for (int i = 0; i < presets.Length; i++)
            {
                btns[i].Style = FluentKit.ResourceStyle(presets[i].Preset == _gifPreset ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
            }
        }

        for (int i = 0; i < presets.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var p = presets[i];
            var btn = FluentKit.CreateSecondaryButton(p.Label, (_, _) => { _gifPreset = p.Preset; Refresh(); });
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btns.Add(btn);
            Grid.SetColumn(btn, i);
            grid.Children.Add(btn);
        }
        Refresh();

        return CreateSelectableToolCard(BatchOp.MakeGif, "GIF化（単独動作）", grid);
    }

    private Border BuildAudioExtensionToolCard()
    {
        var codecGrid = new Grid { ColumnSpacing = 8 };
        codecGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        codecGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var h264Btn = FluentKit.CreateSecondaryButton("H.264", null!);
        var h265Btn = FluentKit.CreateSecondaryButton("H.265", null!);
        h264Btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        h265Btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(h264Btn, 0);
        Grid.SetColumn(h265Btn, 1);
        codecGrid.Children.Add(h264Btn);
        codecGrid.Children.Add(h265Btn);

        var audioFmts = new[] { VideoContainerFormat.Mp3, VideoContainerFormat.Aac, VideoContainerFormat.Ogg, VideoContainerFormat.Flac, VideoContainerFormat.Opus };
        var fmtGrid = new Grid { ColumnSpacing = 6 };
        var fmtBtns = new Dictionary<VideoContainerFormat, Button>();

        void Refresh()
        {
            h264Btn.Style = FluentKit.ResourceStyle(_videoCodec == OutputVideoCodec.H264 ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
            h265Btn.Style = FluentKit.ResourceStyle(_videoCodec == OutputVideoCodec.H265 ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
            foreach (var kv in fmtBtns)
                kv.Value.Style = FluentKit.ResourceStyle(kv.Key == _audioTargetFormat ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
        }

        h264Btn.Click += (_, _) => { _videoCodec = OutputVideoCodec.H264; Refresh(); };
        h265Btn.Click += (_, _) => { _videoCodec = OutputVideoCodec.H265; Refresh(); };

        for (int i = 0; i < audioFmts.Length; i++)
        {
            fmtGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var fmt = audioFmts[i];
            var btn = FluentKit.CreateSecondaryButton(fmt.ToString().ToLowerInvariant(), (_, _) => { _audioTargetFormat = fmt; Refresh(); });
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btn.Padding = new Thickness(4, 5, 4, 5);
            fmtBtns[fmt] = btn;
            Grid.SetColumn(btn, i);
            fmtGrid.Children.Add(btn);
        }
        Refresh();

        return CreateSelectableToolCard(BatchOp.AudioExtension, "拡張子変換", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "コーデック設定", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                codecGrid,
                new TextBlock { Text = "出力音声形式", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                fmtGrid
            }
        });
    }

    private Border BuildAudioKeyToolCard()
    {
        var label = new TextBlock
        {
            Text = $"キー変更: {(_audioKeySemitones > 0 ? "+" + _audioKeySemitones : _audioKeySemitones.ToString())} 半音",
            Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"),
            FontSize = 13
        };
        var slider = new Slider { Minimum = -10, Maximum = 10, StepFrequency = 1, Value = _audioKeySemitones };

        void SetKey(int k)
        {
            _audioKeySemitones = Math.Clamp(k, -10, 10);
            label.Text = $"キー変更: {(_audioKeySemitones > 0 ? "+" + _audioKeySemitones : _audioKeySemitones.ToString())} 半音";
            if ((int)slider.Value != _audioKeySemitones) slider.Value = _audioKeySemitones;
        }
        slider.ValueChanged += (_, e) => SetKey((int)Math.Round(e.NewValue));

        var quickGrid = new Grid { ColumnSpacing = 6 };
        var steps = new[] { ("-2", -2), ("-1", -1), ("0 (原曲)", 0), ("+1", 1), ("+2", 2) };
        for (int i = 0; i < steps.Length; i++)
        {
            quickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var (text, val) = steps[i];
            var btn = FluentKit.CreateSecondaryButton(text, (_, _) => SetKey(val == 0 ? 0 : _audioKeySemitones + val));
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(btn, i);
            quickGrid.Children.Add(btn);
        }

        return CreateSelectableToolCard(BatchOp.AudioKey, "キー変換 (-10〜+10)", new StackPanel { Spacing = 8, Children = { label, slider, quickGrid } });
    }

    private Border BuildAudioTrimToolCard(ReferencedFile file)
    {
        long maxMs = Math.Max(1000L, file.DurationMillis);
        if (_trimEndMs <= 0 || _trimEndMs > maxMs) _trimEndMs = maxMs;

        var startBox = new NumberBox
        {
            Header = "開始地点 (秒)",
            Minimum = 0,
            Maximum = maxMs / 1000.0,
            Value = _trimStartMs / 1000.0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };
        var endBox = new NumberBox
        {
            Header = "終了地点 (秒)",
            Minimum = 0.1,
            Maximum = maxMs / 1000.0,
            Value = _trimEndMs / 1000.0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };

        void UpdateTrim(long start, long end)
        {
            _trimStartMs = Math.Clamp(start, 0L, Math.Max(0L, maxMs - 100));
            _trimEndMs = Math.Clamp(end, _trimStartMs + 100, maxMs);
            if (_cachedWavePeaks is not null) RenderWaveformBitmap(_cachedWavePeaks);
        }

        startBox.ValueChanged += (_, e) =>
        {
            if (!double.IsNaN(e.NewValue)) UpdateTrim((long)Math.Round(e.NewValue * 1000.0), _trimEndMs);
        };
        endBox.ValueChanged += (_, e) =>
        {
            if (!double.IsNaN(e.NewValue)) UpdateTrim(_trimStartMs, (long)Math.Round(e.NewValue * 1000.0));
        };

        return CreateSelectableToolCard(BatchOp.AudioTrim, "音声切り取り", FluentKit.CreateTwoColumnGrid(startBox, endBox, 10));
    }

    private Border BuildAudioMixerToolCard()
    {
        var mixerGrid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        mixerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mixerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int stemRows = (int)Math.Ceiling(AudioStemSeparationEngine.StemNames.Length / 2.0);
        for (int r = 0; r < stemRows; r++) mixerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _stemSliders.Clear();
        for (int i = 0; i < AudioStemSeparationEngine.StemNames.Length; i++)
        {
            string stem = AudioStemSeparationEngine.StemNames[i];
            var slider = new Slider { Header = $"{AudioStemSeparationEngine.GetJapaneseLabel(stem)} (%)", Minimum = 0, Maximum = 200, Value = 100 };
            _stemSliders[stem] = slider;
            Grid.SetRow(slider, i / 2);
            Grid.SetColumn(slider, i % 2);
            mixerGrid.Children.Add(slider);
        }

        var mixSaveBtn = FluentKit.CreatePrimaryButton("調整したバランスでミックス保存", async (_, _) => await MixStemsAsync());
        mixSaveBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        var openStemsFolderBtn = FluentKit.CreateSecondaryButton("個別ステムを開く", (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_lastStemsDir) && Directory.Exists(_lastStemsDir))
                Process.Start(new ProcessStartInfo { FileName = _lastStemsDir, UseShellExecute = true });
        });
        openStemsFolderBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        _stemsResultPanel = new StackPanel
        {
            Spacing = 10,
            Visibility = _separatedStems is not null ? Visibility.Visible : Visibility.Collapsed,
            Children = { mixerGrid, FluentKit.CreateTwoColumnGrid(mixSaveBtn, openStemsFolderBtn, 8) }
        };

        var hint = new TextBlock
        {
            Text = "ボーカル・ピアノ・ギター・ベース・ドラム・その他へ分離します（単独動作）。",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        };
        return CreateSelectableToolCard(BatchOp.AudioMixer, "ボーカル・楽器ミキサー（単独動作）", new StackPanel { Spacing = 8, Children = { hint, _stemsResultPanel } });
    }

    private async Task PickFileAsync()
    {
        if (_isPickingFile) return;
        _isPickingFile = true;
        try
        {
            var path = await Win32PlatformHelper.PickSingleFileAsync();
            if (path is null) return;
            LoadSelectedFile(path);
        }
        finally
        {
            _isPickingFile = false;
        }
    }

    private static bool IsDescendantOfButton(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Button) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private static ImageSource? CreateFullQualityImageSource(string filePath, Image? targetControl = null)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff")
        {
            try
            {
                var bi = new BitmapImage(new Uri(filePath))
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache
                };
                if (targetControl is not null)
                {
                    bi.ImageFailed += (_, _) =>
                    {
                        try
                        {
                            using var bmp = SKBitmap.Decode(filePath);
                            if (bmp is not null) targetControl.Source = Win32PlatformHelper.ToWriteableBitmap(bmp);
                        }
                        catch { }
                    };
                }
                return bi;
            }
            catch { }
        }

        try
        {
            using var sk = SKBitmap.Decode(filePath);
            if (sk is not null) return Win32PlatformHelper.ToWriteableBitmap(sk);
        }
        catch { }
        return null;
    }

    private bool AttachLongPressFullscreen(FrameworkElement target, ReferencedFile file, Action? onHoldFired = null)
    {
        ToolTipService.SetToolTip(target, "長押しで全画面プレビュー");
        target.IsHoldingEnabled = true;

        DispatcherTimer? holdTimer = null;
        Point pressPoint = default;

        void CancelHold()
        {
            if (holdTimer is not null)
            {
                holdTimer.Stop();
                holdTimer = null;
            }
        }

        target.Holding += (_, e) =>
        {
            if (e.HoldingState == Microsoft.UI.Input.HoldingState.Started)
            {
                CancelHold();
                onHoldFired?.Invoke();
                ShowFullscreenPreview(file);
                e.Handled = true;
            }
        };

        target.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                !e.GetCurrentPoint(target).Properties.IsLeftButtonPressed)
            {
                return;
            }
            pressPoint = e.GetCurrentPoint(target).Position;
            CancelHold();
            holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            holdTimer.Tick += (_, _) =>
            {
                CancelHold();
                onHoldFired?.Invoke();
                ShowFullscreenPreview(file);
            };
            holdTimer.Start();
        }), true);

        target.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (holdTimer is null) return;
            var pt = e.GetCurrentPoint(target).Position;
            if (Math.Abs(pt.X - pressPoint.X) > 10 || Math.Abs(pt.Y - pressPoint.Y) > 10)
            {
                CancelHold();
            }
        }), true);

        target.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => CancelHold()), true);
        target.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => CancelHold()), true);
        target.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => CancelHold()), true);
        return false;
    }

    private void ShowFullscreenPreview(ReferencedFile file)
    {
        if (_isFullscreenOpen || XamlRoot is null) return;
        _isFullscreenOpen = true;

        bool wasVideoFrameMode = file.Type == ReferencedMediaType.Video &&
                                 _videoFrameImage?.Visibility == Visibility.Visible;

        double startMs = 0;
        bool wasPlaying = false;
        if (file.Type == ReferencedMediaType.Video && !wasVideoFrameMode && _activeMediaPlayer?.MediaPlayer is { } inlineMp)
        {
            try
            {
                wasPlaying = inlineMp.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
                startMs = inlineMp.PlaybackSession.Position.TotalMilliseconds;
                inlineMp.Pause();
            }
            catch { }
        }

        var rootOverlay = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(244, 10, 12, 16)),
            IsTabStop = true
        };
        rootOverlay.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootOverlay.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootOverlay.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        string resInfo = (file.WidthPixels > 0 && file.HeightPixels > 0)
            ? $" · {file.WidthPixels}×{file.HeightPixels}"
            : "";
        var headerTitle = new TextBlock
        {
            Text = $"{file.Name}{resInfo}",
            Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"),
            Foreground = new SolidColorBrush(Colors.White),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var closeBtn = FluentKit.CreateSecondaryButton("全画面を閉じる (Esc)", (_, _) => _closeFullscreenOverlay?.Invoke());
        var topBar = new Grid
        {
            Padding = new Thickness(20, 14, 20, 10),
            Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0))
        };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(headerTitle, 0);
        Grid.SetColumn(closeBtn, 1);
        topBar.Children.Add(headerTitle);
        topBar.Children.Add(closeBtn);
        Grid.SetRow(topBar, 0);
        rootOverlay.Children.Add(topBar);

        MediaPlayerElement? fsPlayer = null;
        DispatcherTimer? fsTimer = null;

        if (file.Type == ReferencedMediaType.Image || wasVideoFrameMode)
        {
            var fullImg = new Image
            {
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (file.Type == ReferencedMediaType.Image)
            {
                fullImg.Source = CreateFullQualityImageSource(file.FilePath, fullImg);
            }
            else if (_latestVideoFrameBytes is { Length: > 0 })
            {
                using var sk = SKBitmap.Decode(_latestVideoFrameBytes);
                if (sk is not null) fullImg.Source = Win32PlatformHelper.ToWriteableBitmap(sk);
            }
            else if (_videoFrameImage?.Source is not null)
            {
                fullImg.Source = _videoFrameImage.Source;
            }

            var stage = new Grid { Padding = new Thickness(16), Children = { fullImg } };
            Grid.SetRow(stage, 1);
            rootOverlay.Children.Add(stage);
        }
        else if (file.Type == ReferencedMediaType.Video)
        {
            fsPlayer = new MediaPlayerElement
            {
                AreTransportControlsEnabled = false,
                AutoPlay = false,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            try
            {
                fsPlayer.Source = MediaSource.CreateFromUri(new Uri(file.FilePath));
                if (fsPlayer.MediaPlayer is { } fsMp)
                {
                    fsMp.MediaOpened += (sender, _) =>
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            try
                            {
                                if (startMs > 0) sender.PlaybackSession.Position = TimeSpan.FromMilliseconds(startMs);
                                if (wasPlaying) sender.Play();
                            }
                            catch { }
                        });
                    };
                }
            }
            catch { }

            var stage = new Grid { Padding = new Thickness(12), Children = { fsPlayer } };
            Grid.SetRow(stage, 1);
            rootOverlay.Children.Add(stage);

            double totalMs = file.DurationMillis > 0 ? file.DurationMillis : 1000.0;
            var fsPlayIcon = new FontIcon { Glyph = "\uE768", FontSize = 14 };
            var fsPlayBtn = new Button
            {
                Width = 38,
                Height = 32,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Style = FluentKit.ResourceStyle("EssentialSecondaryActionButtonStyle"),
                Content = fsPlayIcon
            };
            var fsBackBtn = FluentKit.CreateSubtleButton("-5秒");
            var fsFwdBtn = FluentKit.CreateSubtleButton("+5秒");
            var fsCurText = new TextBlock { Text = FormatShortMediaTime(TimeSpan.FromMilliseconds(startMs)), Foreground = new SolidColorBrush(Colors.White), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            Typography.SetNumeralAlignment(fsCurText, FontNumeralAlignment.Tabular);
            var fsTotText = new TextBlock { Text = FormatShortMediaTime(TimeSpan.FromMilliseconds(totalMs)), Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            Typography.SetNumeralAlignment(fsTotText, FontNumeralAlignment.Tabular);

            var fsSlider = new Slider
            {
                Minimum = 0,
                Maximum = totalMs,
                Value = Math.Clamp(startMs, 0.0, totalMs),
                StepFrequency = 50,
                VerticalAlignment = VerticalAlignment.Center,
                IsThumbToolTipEnabled = false
            };

            bool fsSync = false;
            void ToggleFsPlay()
            {
                if (fsPlayer?.MediaPlayer is not { } m) return;
                if (m.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) m.Pause();
                else m.Play();
            }
            fsPlayBtn.Click += (_, _) => ToggleFsPlay();
            fsPlayer.Tapped += (_, _) => ToggleFsPlay();
            fsBackBtn.Click += (_, _) =>
            {
                if (fsPlayer?.MediaPlayer is not { } m) return;
                m.PlaybackSession.Position = TimeSpan.FromMilliseconds(Math.Max(0.0, m.PlaybackSession.Position.TotalMilliseconds - 5000.0));
            };
            fsFwdBtn.Click += (_, _) =>
            {
                if (fsPlayer?.MediaPlayer is not { } m) return;
                double max = m.PlaybackSession.NaturalDuration.TotalMilliseconds > 0 ? m.PlaybackSession.NaturalDuration.TotalMilliseconds : fsSlider.Maximum;
                m.PlaybackSession.Position = TimeSpan.FromMilliseconds(Math.Min(max, m.PlaybackSession.Position.TotalMilliseconds + 5000.0));
            };
            fsSlider.ValueChanged += (_, e) =>
            {
                if (fsSync || fsPlayer?.MediaPlayer is not { } m) return;
                try { m.PlaybackSession.Position = TimeSpan.FromMilliseconds(e.NewValue); } catch { }
            };

            fsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            fsTimer.Tick += (_, _) =>
            {
                if (fsPlayer?.MediaPlayer is not { } m) return;
                try
                {
                    var s = m.PlaybackSession;
                    fsPlayIcon.Glyph = s.PlaybackState == MediaPlaybackState.Playing ? "\uE769" : "\uE768";
                    double nat = s.NaturalDuration.TotalMilliseconds;
                    if (nat > 0 && Math.Abs(fsSlider.Maximum - nat) > 100)
                    {
                        fsSlider.Maximum = nat;
                        fsTotText.Text = FormatShortMediaTime(s.NaturalDuration);
                    }
                    double pos = Math.Clamp(s.Position.TotalMilliseconds, 0.0, fsSlider.Maximum);
                    fsCurText.Text = FormatShortMediaTime(s.Position);
                    if (Math.Abs(fsSlider.Value - pos) > 40)
                    {
                        fsSync = true;
                        try { fsSlider.Value = pos; }
                        finally { fsSync = false; }
                    }
                }
                catch { }
            };
            fsTimer.Start();

            var barGrid = new Grid { Padding = new Thickness(20, 10, 20, 16), ColumnSpacing = 12, Background = new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)) };
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var btnCluster = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { fsPlayBtn, fsBackBtn, fsFwdBtn } };
            Grid.SetColumn(btnCluster, 0);
            Grid.SetColumn(fsCurText, 1);
            Grid.SetColumn(fsSlider, 2);
            Grid.SetColumn(fsTotText, 3);
            barGrid.Children.Add(btnCluster);
            barGrid.Children.Add(fsCurText);
            barGrid.Children.Add(fsSlider);
            barGrid.Children.Add(fsTotText);
            Grid.SetRow(barGrid, 2);
            rootOverlay.Children.Add(barGrid);
        }

        var popup = new Popup
        {
            XamlRoot = XamlRoot,
            HorizontalOffset = 0,
            VerticalOffset = 0,
            IsLightDismissEnabled = false,
            Child = rootOverlay
        };

        void SyncSize()
        {
            if (XamlRoot is null) return;
            rootOverlay.Width = XamlRoot.Size.Width;
            rootOverlay.Height = XamlRoot.Size.Height;
        }
        SyncSize();

        void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => SyncSize();
        XamlRoot.Changed += OnXamlRootChanged;

        _closeFullscreenOverlay = () =>
        {
            if (!_isFullscreenOpen) return;
            _isFullscreenOpen = false;
            _closeFullscreenOverlay = null;
            fsTimer?.Stop();
            if (fsPlayer?.MediaPlayer is { } fm && _activeMediaPlayer?.MediaPlayer is { } im)
            {
                try
                {
                    im.PlaybackSession.Position = fm.PlaybackSession.Position;
                }
                catch { }
            }
            if (fsPlayer is not null)
            {
                try
                {
                    fsPlayer.MediaPlayer?.Pause();
                    fsPlayer.Source = null;
                }
                catch { }
            }
            if (XamlRoot is not null) XamlRoot.Changed -= OnXamlRootChanged;
            popup.IsOpen = false;
        };

        rootOverlay.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                _closeFullscreenOverlay?.Invoke();
                e.Handled = true;
            }
        };

        popup.IsOpen = true;
        rootOverlay.Focus(FocusState.Programmatic);
    }

    private void LoadSelectedFile(string path)
    {
        _selected = MediaFileEngine.InspectFile(path);
        _checkedOps.Clear();
        _separatedStems = null;
        _cachedWavePeaks = null;
        _frameMillis = 0;
        _trimStartMs = 0;
        _trimEndMs = Math.Max(1000L, _selected.DurationMillis);
        _audioKeySemitones = 0;
        FluentKit.SetInfoBar(_statusBar, $"読み込みました: {_selected.Name}", InfoBarSeverity.Success);
        RebuildWorkspace();
    }

    private async Task RefreshVideoFramePreviewAsync()
    {
        if (_selected is null || _selected.Type != ReferencedMediaType.Video || _videoFrameImage is null) return;
        _framePreviewCts?.Cancel();
        _framePreviewCts = new CancellationTokenSource();
        var ct = _framePreviewCts.Token;
        try
        {
            await Task.Delay(70, ct);
            byte[] png = await MediaFileEngine.ExtractPreviewFrameBytesAsync(_selected.FilePath, _frameMillis, 0, ct);
            using var bmp = SKBitmap.Decode(png);
            if (bmp is not null && !ct.IsCancellationRequested)
            {
                _latestVideoFrameBytes = png;
                _videoFrameImage.Source = Win32PlatformHelper.ToWriteableBitmap(bmp);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task LoadAudioWaveformAsync(string path)
    {
        try
        {
            _cachedWavePeaks = await MediaFileEngine.ExtractWaveformPeaksAsync(path, 180);
            RenderWaveformBitmap(_cachedWavePeaks);
        }
        catch { }
    }

    private void RenderWaveformBitmap(float[] peaks)
    {
        if (_audioWaveImage is null || peaks.Length == 0) return;
        const int w = 1120, h = 208;
        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);

        long dur = Math.Max(1L, _selected?.DurationMillis ?? 1L);
        double startRatio = Math.Clamp(_trimStartMs / (double)dur, 0.0, 1.0);
        double endRatio = Math.Clamp(_trimEndMs / (double)dur, startRatio, 1.0);
        bool trimActive = _checkedOps.Contains(BatchOp.AudioTrim);

        using var activePaint = new SKPaint { Color = new SKColor(0x38, 0x9E, 0xFF, 235), IsAntialias = true };
        using var mutedPaint = new SKPaint { Color = new SKColor(0x90, 0x98, 0xA8, 100), IsAntialias = true };

        float barW = (float)w / peaks.Length;
        for (int i = 0; i < peaks.Length; i++)
        {
            double pos = (i + 0.5) / peaks.Length;
            bool inRange = !trimActive || (pos >= startRatio && pos <= endRatio);
            float barH = Math.Max(4f, peaks[i] * (h - 14));
            float y = (h - barH) * 0.5f;
            canvas.DrawRoundRect(i * barW + 1f, y, Math.Max(1.5f, barW - 2f), barH, 2f, 2f, inRange ? activePaint : mutedPaint);
        }
        _audioWaveImage.Source = Win32PlatformHelper.ToWriteableBitmap(bmp);
    }

    private string UniqueOutputPath(string stem, string suffix, string extWithDot)
    {
        Directory.CreateDirectory(_outputDir);
        string cleanStem = Path.GetFileNameWithoutExtension(stem);
        string candidate = Path.Combine(_outputDir, $"{cleanStem}_{suffix}{extWithDot}");
        if (!File.Exists(candidate)) return candidate;
        for (int i = 1; i < 1000; i++)
        {
            string p = Path.Combine(_outputDir, $"{cleanStem}_{suffix}_{i}{extWithDot}");
            if (!File.Exists(p)) return p;
        }
        return Path.Combine(_outputDir, $"{cleanStem}_{suffix}_{Guid.NewGuid():N}{extWithDot}");
    }

    private async Task ExecuteBatchAsync()
    {
        if (_selected is null || _checkedOps.Count == 0 || _isBusy) return;

        _opCts?.Cancel();
        _opCts = new CancellationTokenSource();
        var ct = _opCts.Token;

        _isBusy = true;
        ApplyOperationExclusionStates();
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.IsIndeterminate = true;

        var savedOutputs = new List<string>();
        var temps = new List<string>();

        try
        {
            if (_checkedOps.Contains(BatchOp.AudioMixer))
            {
                await RunStemSeparationAsync(ct);
                return;
            }

            if (_selected.Type == ReferencedMediaType.Image)
            {
                // 厳密な順序：画像高画質化 > 圧縮 > 背景透過
                var pipeline = new[] { BatchOp.ImageUpscale, BatchOp.Compress, BatchOp.BackgroundRemoval }
                    .Where(_checkedOps.Contains)
                    .ToList();

                string currentPath = _selected.FilePath;
                for (int i = 0; i < pipeline.Count; i++)
                {
                    var step = pipeline[i];
                    bool isLast = i == pipeline.Count - 1;
                    string stepExt = step == BatchOp.Compress && !pipeline.Skip(i + 1).Contains(BatchOp.BackgroundRemoval) ? ".jpg" : ".png";
                    string dest = isLast
                        ? UniqueOutputPath(_selected.Name, "processed", stepExt)
                        : Path.Combine(Path.GetTempPath(), $"essential_img_step_{Guid.NewGuid():N}{stepExt}");
                    if (!isLast) temps.Add(dest);

                    switch (step)
                    {
                        case BatchOp.ImageUpscale:
                            FluentKit.SetInfoBar(_statusBar, $"AI高画質化 ({_upscaleMode}) を実行中...", InfoBarSeverity.Informational);
                            var pUp = new Progress<float?>(v =>
                            {
                                if (v is { } r) { _progressBar.IsIndeterminate = false; _progressBar.Value = r * 100.0; }
                                else _progressBar.IsIndeterminate = true;
                            });
                            await MediaFileEngine.UpscaleImageAsync(currentPath, dest, _upscaleMode, pUp, ct: ct);
                            break;

                        case BatchOp.Compress:
                            FluentKit.SetInfoBar(_statusBar, $"画像を {_compressMb}MB 以下へ圧縮中...", InfoBarSeverity.Informational);
                            _progressBar.IsIndeterminate = true;
                            var curFile = MediaFileEngine.InspectFile(currentPath);
                            await MediaFileEngine.CompressToTargetSizeAsync(curFile, dest, _compressMb, ct: ct);
                            break;

                        case BatchOp.BackgroundRemoval:
                            FluentKit.SetInfoBar(_statusBar, "AI背景透過を実行中...", InfoBarSeverity.Informational);
                            var pBg = new Progress<float?>(v =>
                            {
                                if (v is { } r) { _progressBar.IsIndeterminate = false; _progressBar.Value = r * 100.0; }
                                else _progressBar.IsIndeterminate = true;
                            });
                            await MediaFileEngine.RemoveBackgroundAsync(currentPath, dest, pBg, ct: ct);
                            break;
                    }

                    currentPath = dest;
                    if (isLast) savedOutputs.Add(dest);
                }
            }
            else if (_selected.Type == ReferencedMediaType.Video)
            {
                if (_checkedOps.Contains(BatchOp.MakeGif))
                {
                    FluentKit.SetInfoBar(_statusBar, $"GIFを生成中 ({_gifPreset})...", InfoBarSeverity.Informational);
                    string gifOut = UniqueOutputPath(_selected.Name, "gif", ".gif");
                    await MediaFileEngine.MakeGifAsync(_selected.FilePath, gifOut, _gifPreset, ct);
                    savedOutputs.Add(gifOut);
                }
                else
                {
                    // 動画処理の組合せ（圧縮 / 拡張子変換 / Dolby Vision変換）+ フレーム切り取り追加出力
                    bool doCompress = _checkedOps.Contains(BatchOp.Compress);
                    bool doConvert = _checkedOps.Contains(BatchOp.VideoExtension);
                    bool doDv = _checkedOps.Contains(BatchOp.DolbyVision);
                    bool doFrame = _checkedOps.Contains(BatchOp.FrameExtract);

                    if (doCompress || doConvert || doDv)
                    {
                        var targetFmt = doConvert ? _videoTargetFormat : VideoContainerFormat.Mp4;
                        bool audioOnly = FfmpegRunner.IsAudioOnlyFormat(targetFmt);
                        string targetExt = "." + FfmpegRunner.GetExtension(targetFmt);

                        string currentVideo = _selected.FilePath;
                        if (doConvert && audioOnly)
                        {
                            FluentKit.SetInfoBar(_statusBar, $"音声を {targetExt.TrimStart('.').ToUpperInvariant()} 形式で切り取り中...", InfoBarSeverity.Informational);
                            if (!doCompress)
                            {
                                string audioOut = UniqueOutputPath(_selected.Name, "audio", targetExt);
                                await MediaFileEngine.ConvertAsync(currentVideo, audioOut, targetFmt, _videoCodec, copyStreams: false, ct);
                                savedOutputs.Add(audioOut);
                            }
                            else
                            {
                                string tmpAudio = Path.Combine(Path.GetTempPath(), $"essential_aud_ext_{Guid.NewGuid():N}{targetExt}");
                                temps.Add(tmpAudio);
                                await MediaFileEngine.ConvertAsync(currentVideo, tmpAudio, targetFmt, _videoCodec, copyStreams: false, ct);
                                FluentKit.SetInfoBar(_statusBar, $"抽出した音声を {_compressMb}MB 以下へ圧縮中...", InfoBarSeverity.Informational);
                                string compAudioOut = UniqueOutputPath(_selected.Name, "audio_compressed", targetExt);
                                await MediaFileEngine.CompressToTargetSizeAsync(MediaFileEngine.InspectFile(tmpAudio), compAudioOut, _compressMb, _videoCodec, ct);
                                savedOutputs.Add(compAudioOut);
                            }
                        }
                        else
                        {
                            if (doDv)
                            {
                                FluentKit.SetInfoBar(_statusBar, "Dolby Vision 未使用の動画へ変換中...", InfoBarSeverity.Informational);
                                bool isLastVideoStep = !doCompress && !doConvert;
                                string dvOut = isLastVideoStep
                                    ? UniqueOutputPath(_selected.Name, "sdr", targetExt)
                                    : Path.Combine(Path.GetTempPath(), $"essential_dv_{Guid.NewGuid():N}{targetExt}");
                                if (!isLastVideoStep) temps.Add(dvOut);
                                await MediaFileEngine.ConvertDolbyVisionToStandardAsync(currentVideo, dvOut, targetFmt, _videoCodec, ct);
                                currentVideo = dvOut;
                                if (isLastVideoStep) savedOutputs.Add(dvOut);
                            }

                            if (doConvert && !doCompress)
                            {
                                FluentKit.SetInfoBar(_statusBar, $"{targetExt.TrimStart('.').ToUpperInvariant()} 形式へ変換中...", InfoBarSeverity.Informational);
                                string convOut = UniqueOutputPath(_selected.Name, "converted", targetExt);
                                await MediaFileEngine.ConvertAsync(currentVideo, convOut, targetFmt, _videoCodec, copyStreams: false, ct);
                                savedOutputs.Add(convOut);
                            }
                            else if (doCompress)
                            {
                                FluentKit.SetInfoBar(_statusBar, $"{_compressMb}MB 以下へ圧縮中...", InfoBarSeverity.Informational);
                                string compOut = UniqueOutputPath(_selected.Name, "compressed", targetExt);
                                var curVideoFile = MediaFileEngine.InspectFile(currentVideo);
                                await MediaFileEngine.CompressToTargetSizeAsync(curVideoFile, compOut, _compressMb, _videoCodec, ct);
                                savedOutputs.Add(compOut);
                            }
                        }
                    }

                    if (doFrame)
                    {
                        FluentKit.SetInfoBar(_statusBar, "指定フレームをPNGへ切り出し中...", InfoBarSeverity.Informational);
                        string frameOut = UniqueOutputPath(_selected.Name, $"frame_{_frameMillis}ms", ".png");
                        await MediaFileEngine.ExtractFramePngAsync(_selected.FilePath, _frameMillis, frameOut, ct);
                        savedOutputs.Add(frameOut);
                    }
                }
            }
            else if (_selected.Type == ReferencedMediaType.Audio)
            {
                bool doTrim = _checkedOps.Contains(BatchOp.AudioTrim);
                bool doKey = _checkedOps.Contains(BatchOp.AudioKey);
                bool doConvert = _checkedOps.Contains(BatchOp.AudioExtension);
                bool doCompress = _checkedOps.Contains(BatchOp.Compress);

                string targetExt = doConvert
                    ? "." + FfmpegRunner.GetExtension(_audioTargetFormat)
                    : Path.GetExtension(_selected.FilePath).ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(targetExt)) targetExt = ".mp3";

                string currentAudio = _selected.FilePath;
                var steps = new List<string>();
                if (doTrim) steps.Add("trim");
                if (doKey) steps.Add("key");
                if (doCompress) steps.Add("compress");
                else if (doConvert) steps.Add("convert");

                for (int i = 0; i < steps.Count; i++)
                {
                    string step = steps[i];
                    bool isLast = i == steps.Count - 1;
                    string outExt = isLast ? targetExt : ".wav";
                    string dest = isLast
                        ? UniqueOutputPath(_selected.Name, "audio", outExt)
                        : Path.Combine(Path.GetTempPath(), $"essential_aud_{Guid.NewGuid():N}{outExt}");
                    if (!isLast) temps.Add(dest);

                    switch (step)
                    {
                        case "trim":
                            FluentKit.SetInfoBar(_statusBar, "音声を切り取り中...", InfoBarSeverity.Informational);
                            await MediaFileEngine.TrimAudioAsync(currentAudio, dest, _trimStartMs, _trimEndMs, ct);
                            break;
                        case "key":
                            FluentKit.SetInfoBar(_statusBar, $"キーを {_audioKeySemitones:+#;-#;0} 半音へ変換中...", InfoBarSeverity.Informational);
                            await MediaFileEngine.ChangeAudioKeyAsync(currentAudio, dest, _audioKeySemitones, ct);
                            break;
                        case "compress":
                            FluentKit.SetInfoBar(_statusBar, $"音声を {_compressMb}MB 以下へ圧縮中...", InfoBarSeverity.Informational);
                            var curAud = MediaFileEngine.InspectFile(currentAudio);
                            await MediaFileEngine.CompressToTargetSizeAsync(curAud, dest, _compressMb, ct: ct);
                            break;
                        case "convert":
                            FluentKit.SetInfoBar(_statusBar, $"{targetExt.TrimStart('.').ToUpperInvariant()} 形式へ変換中...", InfoBarSeverity.Informational);
                            await MediaFileEngine.ConvertAsync(currentAudio, dest, _audioTargetFormat, _videoCodec, ct: ct);
                            break;
                    }
                    currentAudio = dest;
                    if (isLast) savedOutputs.Add(dest);
                }
            }

            _progressBar.IsIndeterminate = false;
            _progressBar.Value = 100;
            FluentKit.SetInfoBar(_statusBar, $"処理完了 ({savedOutputs.Count}件): {string.Join(", ", savedOutputs.Select(Path.GetFileName))}", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            FluentKit.SetInfoBar(_statusBar, "処理を中止しました。", InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            foreach (var t in temps)
            {
                try { if (File.Exists(t)) File.Delete(t); } catch { }
            }
            _isBusy = false;
            ApplyOperationExclusionStates();
        }
    }

    private async Task RunStemSeparationAsync(CancellationToken ct)
    {
        if (_selected is null) return;
        string outDir = Path.Combine(_outputDir, "Stems_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        _lastStemsDir = outDir;

        var progress = new Progress<(float? P, string Msg)>(info =>
        {
            if (info.P is { } v) { _progressBar.IsIndeterminate = false; _progressBar.Value = v * 100.0; }
            else _progressBar.IsIndeterminate = true;
            FluentKit.SetInfoBar(_statusBar, info.Msg, InfoBarSeverity.Informational);
        });

        _separatedStems = await AudioStemSeparationEngine.Separate6StemsAsync(_selected.FilePath, outDir, progress, ct: ct);
        if (_stemsResultPanel is not null) _stemsResultPanel.Visibility = Visibility.Visible;
        FluentKit.SetInfoBar(_statusBar, $"6 ステム分離完了（ボーカル/ピアノ/ギター/ベース/ドラム/その他）: {outDir}", InfoBarSeverity.Success);
    }

    private async Task MixStemsAsync()
    {
        if (_separatedStems is null) return;
        var outPath = await Win32PlatformHelper.PickSaveFileAsync("Essential_StemMix", "WAV音声", ".wav");
        if (outPath is null) return;

        var paths = AudioStemSeparationEngine.StemNames.Select(n => _separatedStems[n]).ToList();
        var gains = AudioStemSeparationEngine.StemNames.Select(n => (float)(_stemSliders[n].Value / 100.0)).ToArray();
        bool ok = AudioStemSeparationEngine.MixStemsWithNative(paths, gains, outPath);
        FluentKit.SetInfoBar(_statusBar, ok ? $"ミックスを保存しました: {outPath}" : "ミックスに失敗しました。", ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
    }

    private static string FormatShortMediaTime(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
    }
}
