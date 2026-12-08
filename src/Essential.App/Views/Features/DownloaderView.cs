using System.Diagnostics;
using Essential.App.Navigation;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.Core.Features.Downloader;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 ダウンローダー画面：
/// 上段フル幅「抽出と保存設定」（左: 2つの対象URL＋常時表示クリアボタン・保存先 / 右: 種類・品質・形式・開始/検索ボタン）、
/// 中段フル幅「同時ダウンロードキュー（最大 6 件並列実行）」、
/// 下段フル幅「検出した公開画像」（横スクロール・左上チェック四角選択・長押し大画面プレビュー）。
/// </summary>
public sealed class DownloaderView : UserControl
{
    private sealed record ChoiceItem<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private sealed class DiscoveredImageTileState
    {
        public required ImageCandidate Candidate { get; init; }
        public required Border CardBorder { get; init; }
        public required Border CheckSquare { get; init; }
        public required FontIcon CheckGlyph { get; init; }
        public bool IsSelected { get; set; }
        public byte[]? ImageBytes { get; set; }
    }

    private sealed class HeaderStatusSlot
    {
        public required Border Container { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock PercentText { get; init; }
        public required TextBlock SpeedText { get; init; }
        public required ProgressBar GaugeBar { get; init; }
    }

    private sealed class DownloadJobRowState
    {
        public required string Id { get; init; }
        public required long SequenceOrder { get; init; }
        public required string ShortTitle { get; init; }
        public required Stopwatch ElapsedWatch { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required Border RowCard { get; init; }
        public required TextBlock MetricsText { get; init; }
        public required TextBlock StatusText { get; init; }
        public required ProgressBar Bar { get; init; }
        public required Button ActionButton { get; init; }
        public bool IsRunning { get; set; } = true;
        public bool IsCompletedSuccessfully { get; set; }
        public double Percent { get; set; }
        public double SpeedBytesPerSec { get; set; }
        public string SpeedText { get; set; } = "--";
        public double? EtaSeconds { get; set; }
        public string LastMessage { get; set; } = "";
        public long LastUiTickMs { get; set; }
    }

    private static readonly SemaphoreSlim PreviewFetchGate = new(4, 4);

    private readonly ConcurrentDownloadLimiter _concurrencyLimiter = new(YtDlpDownloadEngine.MaxConcurrentDownloads);
    private readonly TextBox _urlBox1 = new() { PlaceholderText = "https://... (対象 URL 1)" };
    private readonly TextBox _urlBox2 = new() { PlaceholderText = "https://... (対象 URL 2 · 任意)" };
    private readonly ComboBox _typeBox = new() { Header = "種類", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _qualityBox = new() { Header = "品質", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _formatBox = new() { Header = "形式", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _fixedSpecNote = new() { Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };
    private readonly Button _startBtn;
    private readonly Button _discoverBtn;
    private readonly Button _cancelAllBtn;
    private readonly Button _clearFinishedBtn;
    private readonly TextBlock _concurrentBadgeText = new() { Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _jobsPanel = new() { Spacing = 8 };
    private readonly TextBlock _jobsEmptyText = new()
    {
        Text = "URL を入力して「ダウンロード開始」を押すと、最大 6 件まで同時に進行状況を管理できます。",
        Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
        Margin = new Thickness(2, 4, 2, 4)
    };
    private readonly InfoBar _statusBar = FluentKit.CreateStatusInfoBar("URL を 1 つまたは 2 つ入力し、ダウンロードまたは公開画像の検索を実行できます。");
    private readonly TextBlock _folderText = new() { Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };
    private readonly TextBlock _selectedCountText = new() { Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _imageStripPanel = new() { Orientation = Orientation.Horizontal, Spacing = 12, Padding = new Thickness(2, 4, 2, 8) };
    private readonly List<DiscoveredImageTileState> _imageTiles = [];
    private readonly List<DownloadJobRowState> _jobRows = [];
    private readonly HeaderStatusSlot[] _headerSlots = new HeaderStatusSlot[2];
    private long _jobSequence;
    private long _lastHeaderRefreshMs;
    private CancellationTokenSource? _previewLoadCts;
    private string _outputDir = YtDlpDownloadEngine.DefaultOutputDirectory;
    private bool _hasDiscoveredImages;

    public DownloaderView(AppShellContext shell, Action onBack)
    {
        var root = new StackPanel { Spacing = 18 };
        root.Children.Add(CreateDownloaderHeader(onBack));

        _typeBox.ItemsSource = new ChoiceItem<DownloadMediaType>[]
        {
            new("Video", DownloadMediaType.Video),
            new("Audio", DownloadMediaType.Audio),
            new("Image", DownloadMediaType.Image),
            new("GIF", DownloadMediaType.Gif)
        };
        _typeBox.SelectedIndex = 0;

        // 左側：2つの対象 URL 欄（右端に常時表示の×クリアボタン内蔵）＋ 一括クリア ＋ 保存先設定
        var clearAllUrlsBtn = FluentKit.CreateSubtleButton("すべてクリア", (_, _) =>
        {
            _urlBox1.Text = "";
            _urlBox2.Text = "";
            if (_hasDiscoveredImages) ResetImageDiscoveryState();
        });
        clearAllUrlsBtn.Padding = new Thickness(8, 2, 8, 2);
        clearAllUrlsBtn.MinHeight = 24;
        clearAllUrlsBtn.FontSize = 11;

        var urlHeaderRow = new Grid { ColumnSpacing = 8 };
        urlHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var urlHeaderTitle = new TextBlock
        {
            Text = "対象 URL（2 件まで入力可）",
            Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(urlHeaderTitle, 0);
        Grid.SetColumn(clearAllUrlsBtn, 1);
        urlHeaderRow.Children.Add(urlHeaderTitle);
        urlHeaderRow.Children.Add(clearAllUrlsBtn);

        var urlRow1 = CreateUrlInputRow(_urlBox1, "クリップボードから URL 1 を貼り付け");
        var urlRow2 = CreateUrlInputRow(_urlBox2, "クリップボードから URL 2 を貼り付け");

        void OnUrlChanged()
        {
            if (_hasDiscoveredImages &&
                string.IsNullOrWhiteSpace(_urlBox1.Text) &&
                string.IsNullOrWhiteSpace(_urlBox2.Text))
            {
                ResetImageDiscoveryState();
            }
        }
        _urlBox1.TextChanged += (_, _) => OnUrlChanged();
        _urlBox2.TextChanged += (_, _) => OnUrlChanged();

        _folderText.Text = _outputDir;
        var folderBtn = FluentKit.CreateSecondaryButton("保存先を変更", async (_, _) =>
        {
            var picked = await Win32PlatformHelper.PickFolderAsync();
            if (picked is not null)
            {
                _outputDir = picked;
                _folderText.Text = _outputDir;
            }
        });

        var folderRow = new Grid { ColumnSpacing = 10 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var folderStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "保存先フォルダ", Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"), FontSize = 12 },
                _folderText
            }
        };
        Grid.SetColumn(folderStack, 0);
        Grid.SetColumn(folderBtn, 1);
        folderRow.Children.Add(folderStack);
        folderRow.Children.Add(folderBtn);

        var leftSettings = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Top,
            Children = { urlHeaderRow, urlRow1, urlRow2, folderRow }
        };

        // 右側：種類・品質・形式・アクションボタン
        var optionsGrid = new Grid { ColumnSpacing = 10 };
        optionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        optionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        optionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_typeBox, 0);
        Grid.SetColumn(_qualityBox, 1);
        Grid.SetColumn(_formatBox, 2);
        optionsGrid.Children.Add(_typeBox);
        optionsGrid.Children.Add(_qualityBox);
        optionsGrid.Children.Add(_formatBox);

        _startBtn = FluentKit.CreatePrimaryButton("ダウンロード開始", async (_, _) => await StartDownloadAsync());
        _startBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _discoverBtn = FluentKit.CreateSecondaryButton("公開画像を検索", async (_, _) => await DiscoverImagesAsync());
        _discoverBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _cancelAllBtn = FluentKit.CreateSecondaryButton("すべて中止", (_, _) => CancelAllRunningJobs());
        _cancelAllBtn.IsEnabled = false;

        var actionGrid = new Grid { ColumnSpacing = 8 };
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_startBtn, 0);
        Grid.SetColumn(_discoverBtn, 1);
        Grid.SetColumn(_cancelAllBtn, 2);
        actionGrid.Children.Add(_startBtn);
        actionGrid.Children.Add(_discoverBtn);
        actionGrid.Children.Add(_cancelAllBtn);

        var rightSettings = new StackPanel
        {
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Top,
            Children = { optionsGrid, _fixedSpecNote, actionGrid }
        };

        _typeBox.SelectionChanged += (_, _) => UpdateQualityAndFormatOptions();
        UpdateQualityAndFormatOptions();

        var topSplit = FluentKit.CreateTwoColumnGrid(leftSettings, rightSettings, 20, 1.12, 1.0);
        var topCard = FluentKit.CreateWidgetCard("抽出と保存設定", "\uE896", 0xFFD83B01u, new StackPanel
        {
            Spacing = 12,
            Children = { topSplit, _statusBar }
        });
        ProgressiveMotion.AnimateEntrance(topCard, 0);
        root.Children.Add(topCard);

        // 中段フル幅：同時ダウンロードキュー（最大 6 件並列）
        _clearFinishedBtn = FluentKit.CreateSubtleButton("完了を整理", (_, _) => ClearFinishedJobRows());
        _clearFinishedBtn.IsEnabled = false;
        var jobsHeaderRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _concurrentBadgeText, _clearFinishedBtn }
        };
        _jobsPanel.Children.Add(_jobsEmptyText);
        UpdateConcurrentJobsHeader();

        var jobsCard = FluentKit.CreateWidgetCard(
            "同時ダウンロード状況",
            "\uE896",
            0xFF107C10u,
            _jobsPanel,
            jobsHeaderRight);
        ProgressiveMotion.AnimateEntrance(jobsCard, 1);
        root.Children.Add(jobsCard);

        // 下段フル幅：検出した公開画像（横スクロール・左上チェック選択・長押しプレビュー）
        ResetImageDiscoveryState();

        var selectTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                _selectedCountText,
                FluentKit.CreateSubtleButton("全選択", (_, _) =>
                {
                    foreach (var tile in _imageTiles) SetTileSelection(tile, true);
                    UpdateDownloadButtonState();
                }),
                FluentKit.CreateSubtleButton("解除", (_, _) =>
                {
                    foreach (var tile in _imageTiles) SetTileSelection(tile, false);
                    UpdateDownloadButtonState();
                })
            }
        };

        var stripScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MinHeight = 236,
            Content = _imageStripPanel
        };

        var bottomCard = FluentKit.CreateWidgetCard(
            "検出した公開画像",
            "\uEB9F",
            0xFF0078D4u,
            stripScroll,
            selectTools);
        ProgressiveMotion.AnimateEntrance(bottomCard, 2);
        root.Children.Add(bottomCard);

        Content = FluentKit.WrapCenteredPage(root, 1140);
        Unloaded += (_, _) => _previewLoadCts?.Cancel();
    }

    private DownloadMediaType SelectedMediaType =>
        _typeBox.SelectedItem is ChoiceItem<DownloadMediaType> item ? item.Value : DownloadMediaType.Video;

    private Grid CreateDownloaderHeader(Action onBack)
    {
        var grid = new Grid
        {
            Margin = new Thickness(0, 0, 0, 8),
            ColumnSpacing = 12
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var backBtn = new Button
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(0),
            Style = FluentKit.ResourceStyle("EssentialSecondaryActionButtonStyle"),
            Content = new FontIcon { Glyph = "\uE72B", FontSize = 14 },
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(backBtn, "戻る");
        backBtn.Click += (_, _) => onBack();
        ProgressiveMotion.AttachPressSpring(backBtn, 0.96f);
        Grid.SetColumn(backBtn, 0);

        var titleText = new TextBlock
        {
            Text = "ダウンローダー",
            Style = FluentKit.ResourceStyle("EssentialHeroTitleStyle"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 1);

        // 題名の横に配置するコンパクト進捗スロット（完了が速い順・最大2件まで表示）
        var strip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0)
        };
        for (int i = 0; i < _headerSlots.Length; i++)
        {
            var slot = CreateHeaderStatusSlot();
            _headerSlots[i] = slot;
            strip.Children.Add(slot.Container);
        }
        Grid.SetColumn(strip, 2);

        var openFolderBtn = FluentKit.CreateSecondaryButton("保存フォルダを開く", (_, _) =>
        {
            Directory.CreateDirectory(_outputDir);
            Process.Start(new ProcessStartInfo { FileName = _outputDir, UseShellExecute = true });
        });
        openFolderBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(openFolderBtn, 3);

        grid.Children.Add(backBtn);
        grid.Children.Add(titleText);
        grid.Children.Add(strip);
        grid.Children.Add(openFolderBtn);
        return grid;
    }

    private static HeaderStatusSlot CreateHeaderStatusSlot()
    {
        var titleText = new TextBlock
        {
            Text = "",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        };

        var percentText = new TextBlock
        {
            Text = "0%",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentKit.ResourceBrush("EssentialAccentBrush") ?? new SolidColorBrush(Color.FromArgb(255, 96, 205, 255)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(percentText, FontNumeralAlignment.Tabular);

        var speedText = new TextBlock
        {
            Text = "--",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(speedText, FontNumeralAlignment.Tabular);

        var topLine = new Grid { ColumnSpacing = 8 };
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(titleText, 0);
        Grid.SetColumn(percentText, 1);
        Grid.SetColumn(speedText, 2);
        topLine.Children.Add(titleText);
        topLine.Children.Add(percentText);
        topLine.Children.Add(speedText);

        var gaugeBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 4,
            CornerRadius = new CornerRadius(2)
        };

        var stack = new StackPanel
        {
            Spacing = 5,
            Children = { topLine, gaugeBar }
        };
        var container = FluentKit.CreateCard(stack, new Thickness(10, 6, 10, 6), 6, secondary: true);
        container.MinWidth = 185;
        container.MaxWidth = 240;
        container.Visibility = Visibility.Collapsed;

        return new HeaderStatusSlot
        {
            Container = container,
            TitleText = titleText,
            PercentText = percentText,
            SpeedText = speedText,
            GaugeBar = gaugeBar
        };
    }

    private Grid CreateUrlInputRow(TextBox urlBox, string pasteTooltip)
    {
        urlBox.Padding = new Thickness(12, 6, 36, 6);
        urlBox.HorizontalAlignment = HorizontalAlignment.Stretch;
        urlBox.Loaded += (_, _) => CollapseBuiltInDeleteButton(urlBox);

        // URL 欄内の右端に常時表示する×クリアボタン
        var clearBtn = new Button
        {
            Width = 26,
            Height = 26,
            MinWidth = 26,
            MinHeight = 26,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = FluentKit.ResourceStyle("EssentialSubtleActionButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            Visibility = Visibility.Visible,
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 11,
                Foreground = FluentKit.ResourceBrush("EssentialMutedTextBrush") ?? new SolidColorBrush(Colors.Gray)
            }
        };
        ToolTipService.SetToolTip(clearBtn, "この欄の URL をクリア");
        ProgressiveMotion.AttachPressSpring(clearBtn, 0.92f);
        clearBtn.Click += (_, _) =>
        {
            urlBox.Text = "";
            urlBox.Focus(FocusState.Programmatic);
        };

        var inputContainer = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        inputContainer.Children.Add(urlBox);
        inputContainer.Children.Add(clearBtn);

        var pasteBtn = new Button
        {
            Width = 34,
            Height = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = FluentKit.ResourceStyle("EssentialSecondaryActionButtonStyle"),
            Content = new FontIcon { Glyph = "\uE77F", FontSize = 14 },
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(pasteBtn, pasteTooltip);
        ProgressiveMotion.AttachPressSpring(pasteBtn, 0.96f);
        pasteBtn.Click += async (_, _) => await PasteUrlFromClipboardAsync(urlBox);

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(inputContainer, 0);
        Grid.SetColumn(pasteBtn, 1);
        row.Children.Add(inputContainer);
        row.Children.Add(pasteBtn);
        return row;
    }

    private static void CollapseBuiltInDeleteButton(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button btn && btn.Name == "DeleteButton")
            {
                btn.Visibility = Visibility.Collapsed;
                btn.IsHitTestVisible = false;
                return;
            }
            CollapseBuiltInDeleteButton(child);
        }
    }

    private async Task PasteUrlFromClipboardAsync(TextBox targetBox)
    {
        try
        {
            var dp = Clipboard.GetContent();
            if (dp.Contains(StandardDataFormats.Text))
            {
                string text = (await dp.GetTextAsync()).Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    targetBox.Text = text;
                }
            }
        }
        catch { }
    }

    private void ResetImageDiscoveryState()
    {
        _previewLoadCts?.Cancel();
        _hasDiscoveredImages = false;
        _imageTiles.Clear();
        _imageStripPanel.Children.Clear();
        _imageStripPanel.Children.Add(new Border
        {
            Width = 420,
            Height = 212,
            CornerRadius = new CornerRadius(8),
            BorderBrush = FluentKit.ResourceBrush("EssentialCardStrokeBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20),
            Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uEB9F", FontSize = 26, Foreground = FluentKit.ResourceBrush("EssentialMutedTextBrush") },
                    new TextBlock
                    {
                        Text = "種類で「Image」を選び「公開画像を検索」を実行すると、検出画像が横に並びます。",
                        Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center
                    }
                }
            }
        });
        UpdateDownloadButtonState();
    }

    private void UpdateQualityAndFormatOptions()
    {
        var type = SelectedMediaType;
        _discoverBtn.IsEnabled = type == DownloadMediaType.Image;

        if (type == DownloadMediaType.Video)
        {
            _qualityBox.IsEnabled = true;
            _formatBox.IsEnabled = true;
            _qualityBox.ItemsSource = new ChoiceItem<VideoResolution>[]
            {
                new("480p", VideoResolution.P480),
                new("720p", VideoResolution.P720),
                new("1080p", VideoResolution.P1080),
                new("4K", VideoResolution.P4K),
                new("8K", VideoResolution.P8K)
            };
            _qualityBox.SelectedIndex = 2; // 1080p
            _formatBox.ItemsSource = new ChoiceItem<VideoFormat>[]
            {
                new("mp4", VideoFormat.Mp4),
                new("avi", VideoFormat.Avi),
                new("mov", VideoFormat.Mov),
                new("mkv", VideoFormat.Mkv),
                new("webm", VideoFormat.Webm)
            };
            _formatBox.SelectedIndex = 0; // mp4
            _fixedSpecNote.Text = "コーデック: H.264 固定 · フレームレート: 60fps 固定";
        }
        else if (type == DownloadMediaType.Audio)
        {
            _qualityBox.IsEnabled = true;
            _formatBox.IsEnabled = true;
            _qualityBox.ItemsSource = new ChoiceItem<AudioQuality>[]
            {
                new("64 kbps", AudioQuality.Low),
                new("128 kbps", AudioQuality.Standard),
                new("192 kbps", AudioQuality.High),
                new("256 kbps", AudioQuality.VeryHigh),
                new("320 kbps", AudioQuality.Maximum)
            };
            _qualityBox.SelectedIndex = 2; // 192 kbps
            _formatBox.ItemsSource = new ChoiceItem<AudioFormat>[]
            {
                new("mp3", AudioFormat.Mp3),
                new("aac", AudioFormat.Aac),
                new("flac", AudioFormat.Flac),
                new("wav", AudioFormat.Wav),
                new("ogg", AudioFormat.Ogg)
            };
            _formatBox.SelectedIndex = 0; // mp3
            _fixedSpecNote.Text = "";
        }
        else if (type == DownloadMediaType.Image)
        {
            _qualityBox.IsEnabled = true;
            _formatBox.IsEnabled = true;
            _qualityBox.ItemsSource = new ChoiceItem<ImageQuality>[]
            {
                new("FHD", ImageQuality.Fhd),
                new("WQHD", ImageQuality.Wqhd),
                new("4K", ImageQuality.P4K),
                new("8K", ImageQuality.P8K)
            };
            _qualityBox.SelectedIndex = 2; // 4K
            _formatBox.ItemsSource = new ChoiceItem<ImageFormat>[]
            {
                new("jpeg", ImageFormat.Jpeg),
                new("png", ImageFormat.Png),
                new("webm", ImageFormat.Webm)
            };
            _formatBox.SelectedIndex = 1; // png
            _fixedSpecNote.Text = "公開画像を検索し、写真の左上チェックで保存対象を選択できます（長押しで大画面プレビュー）";
        }
        else
        {
            _qualityBox.ItemsSource = new[] { "最高 (固定)" };
            _qualityBox.SelectedIndex = 0;
            _qualityBox.IsEnabled = false;
            _formatBox.ItemsSource = new[] { "GIF (固定)" };
            _formatBox.SelectedIndex = 0;
            _formatBox.IsEnabled = false;
            _fixedSpecNote.Text = "画質: 最高固定 · 形式: GIF 固定";
        }
        UpdateDownloadButtonState();
    }

    private void UpdateDownloadButtonState()
    {
        int selectedCount = _imageTiles.Count(t => t.IsSelected);
        _selectedCountText.Text = _imageTiles.Count > 0 ? $"{selectedCount} / {_imageTiles.Count} 件選択" : "";

        if (SelectedMediaType == DownloadMediaType.Image)
        {
            _startBtn.IsEnabled = _hasDiscoveredImages && selectedCount > 0;
        }
        else
        {
            _startBtn.IsEnabled = true;
        }
    }

    private void SetTileSelection(DiscoveredImageTileState tile, bool selected)
    {
        tile.IsSelected = selected;
        if (selected)
        {
            tile.CheckSquare.Background = FluentKit.ResourceBrush("EssentialAccentBrush") ?? new SolidColorBrush(Color.FromArgb(255, 0, 120, 212));
            tile.CheckSquare.BorderBrush = new SolidColorBrush(Colors.White);
            tile.CheckGlyph.Visibility = Visibility.Visible;
            tile.CardBorder.BorderBrush = FluentKit.ResourceBrush("EssentialAccentBrush") ?? new SolidColorBrush(Color.FromArgb(255, 0, 120, 212));
            tile.CardBorder.BorderThickness = new Thickness(2);
        }
        else
        {
            tile.CheckSquare.Background = new SolidColorBrush(Color.FromArgb(170, 20, 22, 26));
            tile.CheckSquare.BorderBrush = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
            tile.CheckGlyph.Visibility = Visibility.Collapsed;
            tile.CardBorder.BorderBrush = FluentKit.ResourceBrush("EssentialCardStrokeBrush") ?? new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
            tile.CardBorder.BorderThickness = new Thickness(1.5);
        }
    }

    private List<string> CollectEnteredUrls()
    {
        var list = new List<string>(2);
        string u1 = _urlBox1.Text.Trim();
        string u2 = _urlBox2.Text.Trim();
        if (!string.IsNullOrWhiteSpace(u1)) list.Add(u1);
        if (!string.IsNullOrWhiteSpace(u2) && !list.Contains(u2, StringComparer.Ordinal)) list.Add(u2);
        return list;
    }

    private async Task DiscoverImagesAsync()
    {
        if (SelectedMediaType != DownloadMediaType.Image) return;

        var urls = CollectEnteredUrls();
        if (urls.Count == 0)
        {
            FluentKit.SetInfoBar(_statusBar, "公開画像を検索するには URL 1 または URL 2 を入力してください。", InfoBarSeverity.Warning);
            return;
        }

        _previewLoadCts?.Cancel();
        _previewLoadCts = new CancellationTokenSource();
        var loadCt = _previewLoadCts.Token;

        _imageStripPanel.Children.Clear();
        _imageTiles.Clear();
        _hasDiscoveredImages = false;
        UpdateDownloadButtonState();
        FluentKit.SetInfoBar(_statusBar, $"{urls.Count} 件の URL から公開画像を検索しています...", InfoBarSeverity.Informational);

        try
        {
            var perUrlTasks = urls.Select(async (url, idx) =>
            {
                var items = await ImageDiscovery.DiscoverImagesAsync(url, ct: loadCt);
                if (urls.Count == 1) return items;
                return items.Select(c => c with { Label = $"[URL {idx + 1}] {c.Label}" }).ToList();
            }).ToList();

            var results = await Task.WhenAll(perUrlTasks);
            var combined = results.SelectMany(x => x).ToList();

            if (combined.Count == 0)
            {
                _imageStripPanel.Children.Add(new TextBlock
                {
                    Text = "公開画像が見つかりませんでした。",
                    Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                    Margin = new Thickness(8)
                });
                FluentKit.SetInfoBar(_statusBar, "公開画像が見つかりませんでした。", InfoBarSeverity.Warning);
                return;
            }

            foreach (var img in combined)
            {
                var tile = CreateImagePreviewTile(img, loadCt);
                _imageTiles.Add(tile);
                _imageStripPanel.Children.Add(tile.CardBorder);
            }

            _hasDiscoveredImages = true;
            UpdateDownloadButtonState();
            FluentKit.SetInfoBar(_statusBar, $"{combined.Count} 件の画像を検出しました。左上の四角にチェックで選択、長押しで大画面プレビューできます。", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error);
        }
    }

    private DiscoveredImageTileState CreateImagePreviewTile(ImageCandidate candidate, CancellationToken ct)
    {
        var imageControl = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var spinner = new ProgressRing { IsActive = true, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var fallbackIcon = new FontIcon { Glyph = "\uEB9F", FontSize = 24, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

        var checkGlyph = new FontIcon
        {
            Glyph = "\uE73E",
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Colors.White),
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var checkSquare = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8),
            Child = checkGlyph
        };

        var imageBox = new Border
        {
            Height = 160,
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)),
            Child = new Grid
            {
                Children = { imageControl, spinner, fallbackIcon, checkSquare }
            }
        };

        string hostLabel = Uri.TryCreate(candidate.Url, UriKind.Absolute, out var u) ? u.Host : "";
        var captionStack = new StackPanel
        {
            Padding = new Thickness(10, 8, 10, 8),
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = candidate.Label, Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"), FontSize = 12, MaxLines = 1 },
                new TextBlock { Text = hostLabel, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), FontSize = 11, MaxLines = 1 }
            }
        };

        var tileGrid = new Grid();
        tileGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(160) });
        tileGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(imageBox, 0);
        Grid.SetRow(captionStack, 1);
        tileGrid.Children.Add(imageBox);
        tileGrid.Children.Add(captionStack);

        var card = FluentKit.CreateCard(tileGrid, new Thickness(0), 8, secondary: true);
        card.Width = 188;
        card.Height = 216;
        ToolTipService.SetToolTip(card, "クリック/左上チェックで選択 · 長押しで大画面プレビュー");

        var state = new DiscoveredImageTileState
        {
            Candidate = candidate,
            CardBorder = card,
            CheckSquare = checkSquare,
            CheckGlyph = checkGlyph,
            IsSelected = false
        };
        SetTileSelection(state, false);

        // 左上チェック四角クリックで選択トグル
        checkSquare.Tapped += (_, e) =>
        {
            e.Handled = true;
            SetTileSelection(state, !state.IsSelected);
            UpdateDownloadButtonState();
        };

        // マウス・タッチ両対応の長押し（450ms）で大画面プレビュー、短押しで選択トグル
        DispatcherTimer? holdTimer = null;
        Point pressPoint = default;
        bool holdTriggered = false;

        void CancelHoldTimer()
        {
            if (holdTimer is not null)
            {
                holdTimer.Stop();
                holdTimer = null;
            }
        }

        imageBox.IsHoldingEnabled = true;
        imageBox.Holding += (_, e) =>
        {
            if (e.HoldingState == Microsoft.UI.Input.HoldingState.Started)
            {
                holdTriggered = true;
                CancelHoldTimer();
                _ = ShowLargeImagePreviewAsync(state);
                e.Handled = true;
            }
        };

        imageBox.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(imageBox).Properties.IsLeftButtonPressed && e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
                return;

            holdTriggered = false;
            pressPoint = e.GetCurrentPoint(imageBox).Position;
            CancelHoldTimer();
            holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            holdTimer.Tick += (_, _) =>
            {
                CancelHoldTimer();
                holdTriggered = true;
                _ = ShowLargeImagePreviewAsync(state);
            };
            holdTimer.Start();
        };

        imageBox.PointerMoved += (_, e) =>
        {
            if (holdTimer is null) return;
            var cur = e.GetCurrentPoint(imageBox).Position;
            if (Math.Abs(cur.X - pressPoint.X) > 10 || Math.Abs(cur.Y - pressPoint.Y) > 10)
            {
                CancelHoldTimer();
            }
        };

        imageBox.PointerReleased += (_, _) => CancelHoldTimer();
        imageBox.PointerCanceled += (_, _) => CancelHoldTimer();
        imageBox.PointerExited += (_, _) => CancelHoldTimer();

        card.Tapped += (_, _) =>
        {
            if (holdTriggered)
            {
                holdTriggered = false;
                return;
            }
            SetTileSelection(state, !state.IsSelected);
            UpdateDownloadButtonState();
        };

        // サムネイル非同期読み込み
        _ = LoadTileThumbnailAsync(state, imageControl, spinner, fallbackIcon, ct);
        return state;
    }

    private async Task LoadTileThumbnailAsync(
        DiscoveredImageTileState state,
        Image imageControl,
        ProgressRing spinner,
        FontIcon fallbackIcon,
        CancellationToken ct)
    {
        await PreviewFetchGate.WaitAsync(ct);
        try
        {
            byte[] bytes = await PublicUrlPolicy.FetchCandidateBytesAsync(state.Candidate, 24 * 1024 * 1024, ct: ct);
            // メモリ圧迫を防ぐため 2MB 以下の画像のみバイトキャッシュし、大型画像は大画面表示時に再取得する
            if (bytes.Length <= 2 * 1024 * 1024) state.ImageBytes = bytes;
            using var bmp = SKBitmap.Decode(bytes);
            if (bmp is null)
            {
                spinner.IsActive = false;
                spinner.Visibility = Visibility.Collapsed;
                fallbackIcon.Visibility = Visibility.Visible;
                return;
            }

            // サムネイル用に長辺 420px 以下へ縮小して高速描画
            SKBitmap displayBmp = bmp;
            int maxDim = Math.Max(bmp.Width, bmp.Height);
            if (maxDim > 420)
            {
                float ratio = 420f / maxDim;
                displayBmp = bmp.Resize(new SKImageInfo(Math.Max(1, (int)(bmp.Width * ratio)), Math.Max(1, (int)(bmp.Height * ratio))), SKFilterQuality.Medium);
            }
            try
            {
                var wb = Win32PlatformHelper.ToWriteableBitmap(displayBmp);
                imageControl.Source = wb;
            }
            finally
            {
                if (!ReferenceEquals(displayBmp, bmp)) displayBmp.Dispose();
            }
            spinner.IsActive = false;
            spinner.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            spinner.IsActive = false;
            spinner.Visibility = Visibility.Collapsed;
            fallbackIcon.Visibility = Visibility.Visible;
        }
        finally
        {
            PreviewFetchGate.Release();
        }
    }

    private async Task ShowLargeImagePreviewAsync(DiscoveredImageTileState state)
    {
        if (XamlRoot is null) return;

        var previewImg = new Image
        {
            Stretch = Stretch.Uniform,
            MaxWidth = 860,
            MaxHeight = 560,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (state.ImageBytes is { Length: > 0 } cached)
        {
            using var bmp = SKBitmap.Decode(cached);
            if (bmp is not null) previewImg.Source = Win32PlatformHelper.ToWriteableBitmap(bmp);
        }
        else
        {
            try
            {
                byte[] fresh = await PublicUrlPolicy.FetchCandidateBytesAsync(state.Candidate, 32 * 1024 * 1024);
                using var bmp = SKBitmap.Decode(fresh);
                if (bmp is not null) previewImg.Source = Win32PlatformHelper.ToWriteableBitmap(bmp);
            }
            catch { }
        }

        var contentStack = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromArgb(30, 128, 128, 128)),
                    Padding = new Thickness(8),
                    Child = previewImg
                },
                new TextBlock
                {
                    Text = state.Candidate.Url,
                    Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            }
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = state.Candidate.Label,
            Content = contentStack,
            PrimaryButtonText = state.IsSelected ? "選択を解除" : "この画像を選択",
            CloseButtonText = "閉じる",
            DefaultButton = ContentDialogButton.Close
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            SetTileSelection(state, !state.IsSelected);
            UpdateDownloadButtonState();
        }
    }

    private async Task StartDownloadAsync()
    {
        var type = SelectedMediaType;
        var selectedImgs = _imageTiles
            .Where(t => t.IsSelected)
            .Select(t => t.Candidate)
            .ToList();

        if (type == DownloadMediaType.Image && (!_hasDiscoveredImages || selectedImgs.Count == 0))
        {
            FluentKit.SetInfoBar(_statusBar, "先に「公開画像を検索」を実行して画像を選択してください。", InfoBarSeverity.Warning);
            return;
        }

        var vr = _qualityBox.SelectedItem is ChoiceItem<VideoResolution> vrItem ? vrItem.Value : VideoResolution.P1080;
        var vf = _formatBox.SelectedItem is ChoiceItem<VideoFormat> vfItem ? vfItem.Value : VideoFormat.Mp4;
        var aq = _qualityBox.SelectedItem is ChoiceItem<AudioQuality> aqItem ? aqItem.Value : AudioQuality.High;
        var af = _formatBox.SelectedItem is ChoiceItem<AudioFormat> afItem ? afItem.Value : AudioFormat.Mp3;
        var iq = _qualityBox.SelectedItem is ChoiceItem<ImageQuality> iqItem ? iqItem.Value : ImageQuality.P4K;
        var imf = _formatBox.SelectedItem is ChoiceItem<ImageFormat> imfItem ? imfItem.Value : ImageFormat.Png;

        var urls = CollectEnteredUrls();
        var selections = new List<DownloaderSelection>();
        if (type == DownloadMediaType.Image)
        {
            string primaryUrl = urls.Count > 0 ? urls[0] : selectedImgs[0].Url;
            selections.Add(new DownloaderSelection(
                Url: primaryUrl,
                MediaType: type,
                VideoResolution: vr,
                VideoFormat: vf,
                AudioQuality: aq,
                AudioFormat: af,
                ImageQuality: iq,
                ImageFormat: imf,
                SelectedImages: selectedImgs));
        }
        else
        {
            if (urls.Count == 0)
            {
                FluentKit.SetInfoBar(_statusBar, "URL 1 または URL 2 に対象 URL を入力してください。", InfoBarSeverity.Warning);
                return;
            }
            foreach (var targetUrl in urls)
            {
                selections.Add(new DownloaderSelection(
                    Url: targetUrl,
                    MediaType: type,
                    VideoResolution: vr,
                    VideoFormat: vf,
                    AudioQuality: aq,
                    AudioFormat: af,
                    ImageQuality: iq,
                    ImageFormat: imf));
            }
        }

        if (!_concurrencyLimiter.TryAcquire(selections.Count))
        {
            int active = _concurrencyLimiter.ActiveCount;
            int remaining = _concurrencyLimiter.RemainingSlots;
            string limitMsg = remaining == 0
                ? $"同時ダウンロードの上限（最大 {YtDlpDownloadEngine.MaxConcurrentDownloads} 件）に達しています。完了または中止後に再度お試しください。"
                : $"同時ダウンロード上限（最大 {YtDlpDownloadEngine.MaxConcurrentDownloads} 件）を超えます。現在 {active} 件実行中のため、残り {remaining} 件まで追加できます。";
            FluentKit.SetInfoBar(_statusBar, limitMsg, InfoBarSeverity.Warning);
            return;
        }

        string destSnapshot = _outputDir;
        var runningTasks = new List<Task>(selections.Count);
        foreach (var selection in selections)
        {
            var jobRow = CreateDownloadJobRow(selection);
            InsertJobRow(jobRow);
            runningTasks.Add(RunDownloadJobAsync(selection, destSnapshot, jobRow));
        }

        UpdateConcurrentJobsHeader();
        FluentKit.SetInfoBar(
            _statusBar,
            $"{selections.Count} 件のダウンロードを開始しました（同時実行 {_concurrencyLimiter.ActiveCount} / {YtDlpDownloadEngine.MaxConcurrentDownloads} 件）。",
            InfoBarSeverity.Informational);

        await Task.WhenAll(runningTasks);
    }

    private DownloadJobRowState CreateDownloadJobRow(DownloaderSelection selection)
    {
        var cts = new CancellationTokenSource();
        long seq = Interlocked.Increment(ref _jobSequence);
        string hostShort = Uri.TryCreate(selection.Url, UriKind.Absolute, out var u) ? u.Host : selection.Url;
        string typeBadge = selection.MediaType switch
        {
            DownloadMediaType.Video => $"Video · {(int)selection.VideoResolution}p {selection.VideoFormat.ToString().ToLowerInvariant()}",
            DownloadMediaType.Audio => $"Audio · {selection.AudioFormat.ToString().ToLowerInvariant()}",
            DownloadMediaType.Image => $"Image · {selection.SelectedImages?.Count ?? 0} 枚 ({selection.ImageFormat.ToString().ToLowerInvariant()})",
            DownloadMediaType.Gif => "GIF · 最高画質",
            _ => "Download"
        };
        string shortTitle = $"{selection.MediaType} · {hostShort}";

        var badgeBorder = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Background = new SolidColorBrush(Color.FromArgb(40, 0, 120, 212)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = typeBadge,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = FluentKit.ResourceBrush("EssentialAccentBrush") ?? new SolidColorBrush(Color.FromArgb(255, 96, 205, 255))
            }
        };

        var urlTitle = new TextBlock
        {
            Text = selection.Url,
            Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center
        };

        var metricsText = new TextBlock
        {
            Text = "0% · --",
            Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(metricsText, FontNumeralAlignment.Tabular);

        var statusText = new TextBlock
        {
            Text = "ダウンロードを準備中...",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            FontSize = 11,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            IsIndeterminate = true,
            Height = 4,
            CornerRadius = new CornerRadius(2)
        };

        var actionBtn = FluentKit.CreateSubtleButton("中止");
        actionBtn.Padding = new Thickness(10, 3, 10, 3);
        actionBtn.MinHeight = 26;
        actionBtn.FontSize = 11;

        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(badgeBorder, 0);
        Grid.SetColumn(urlTitle, 1);
        Grid.SetColumn(metricsText, 2);
        Grid.SetColumn(actionBtn, 3);
        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(urlTitle);
        topRow.Children.Add(metricsText);
        topRow.Children.Add(actionBtn);

        var stack = new StackPanel
        {
            Spacing = 6,
            Children = { topRow, progressBar, statusText }
        };
        var rowCard = FluentKit.CreateCard(stack, new Thickness(12, 10, 12, 10), 6, secondary: true);
        ProgressiveMotion.AnimateEntrance(rowCard, 0);

        var state = new DownloadJobRowState
        {
            Id = Guid.NewGuid().ToString("N"),
            SequenceOrder = seq,
            ShortTitle = shortTitle,
            ElapsedWatch = Stopwatch.StartNew(),
            Cts = cts,
            RowCard = rowCard,
            MetricsText = metricsText,
            StatusText = statusText,
            Bar = progressBar,
            ActionButton = actionBtn
        };

        actionBtn.Click += (_, _) =>
        {
            if (state.IsRunning)
            {
                state.ActionButton.IsEnabled = false;
                state.StatusText.Text = "中止しています...";
                state.Cts.Cancel();
            }
            else
            {
                RemoveJobRow(state);
            }
        };

        return state;
    }

    private void InsertJobRow(DownloadJobRowState row)
    {
        if (_jobsPanel.Children.Contains(_jobsEmptyText))
        {
            _jobsPanel.Children.Remove(_jobsEmptyText);
        }
        _jobRows.Insert(0, row);
        _jobsPanel.Children.Insert(0, row.RowCard);
        RefreshHeaderStatusSlots(force: true);
    }

    private void RemoveJobRow(DownloadJobRowState row)
    {
        _jobRows.Remove(row);
        _jobsPanel.Children.Remove(row.RowCard);
        if (_jobRows.Count == 0 && !_jobsPanel.Children.Contains(_jobsEmptyText))
        {
            _jobsPanel.Children.Add(_jobsEmptyText);
        }
        UpdateConcurrentJobsHeader();
        RefreshHeaderStatusSlots(force: true);
    }

    private void ClearFinishedJobRows()
    {
        foreach (var doneRow in _jobRows.Where(r => !r.IsRunning).ToList())
        {
            _jobRows.Remove(doneRow);
            _jobsPanel.Children.Remove(doneRow.RowCard);
        }
        if (_jobRows.Count == 0 && !_jobsPanel.Children.Contains(_jobsEmptyText))
        {
            _jobsPanel.Children.Add(_jobsEmptyText);
        }
        UpdateConcurrentJobsHeader();
        RefreshHeaderStatusSlots(force: true);
    }

    private void CancelAllRunningJobs()
    {
        foreach (var row in _jobRows.Where(r => r.IsRunning))
        {
            row.ActionButton.IsEnabled = false;
            row.StatusText.Text = "中止しています...";
            row.Cts.Cancel();
        }
    }

    private void UpdateConcurrentJobsHeader()
    {
        int active = _concurrencyLimiter.ActiveCount;
        _concurrentBadgeText.Text = $"実行中 {active} / {YtDlpDownloadEngine.MaxConcurrentDownloads}";
        _cancelAllBtn.IsEnabled = active > 0;
        _clearFinishedBtn.IsEnabled = _jobRows.Any(r => !r.IsRunning);
    }

    private void RefreshHeaderStatusSlots(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now - _lastHeaderRefreshMs < 120) return;
        _lastHeaderRefreshMs = now;

        var snapshots = _jobRows.Select(r => new DownloadHeaderSnapshot(
            r.Id,
            r.ShortTitle,
            r.Percent,
            r.SpeedText,
            r.IsRunning,
            r.IsCompletedSuccessfully,
            r.EtaSeconds,
            r.ElapsedWatch.Elapsed.TotalSeconds,
            r.SpeedBytesPerSec,
            r.SequenceOrder));

        var topTwo = YtDlpDownloadEngine.SelectTopFastestHeaderJobs(snapshots, _headerSlots.Length);
        for (int i = 0; i < _headerSlots.Length; i++)
        {
            var slot = _headerSlots[i];
            if (i < topTwo.Count)
            {
                var item = topTwo[i];
                slot.Container.Visibility = Visibility.Visible;
                slot.TitleText.Text = item.Title;
                slot.PercentText.Text = $"{Math.Round(item.Percent):F0}%";
                slot.SpeedText.Text = item.IsCompletedSuccessfully ? "完了" : item.SpeedText;
                slot.GaugeBar.IsIndeterminate = item.IsRunning && item.Percent <= 0.1;
                slot.GaugeBar.Value = Math.Clamp(item.Percent, 0.0, 100.0);
                ToolTipService.SetToolTip(slot.Container, $"{item.Title} · {Math.Round(item.Percent):F0}% · {item.SpeedText}");
            }
            else
            {
                slot.Container.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task RunDownloadJobAsync(DownloaderSelection selection, string destDir, DownloadJobRowState row)
    {
        var engine = new YtDlpDownloadEngine();
        var progress = new Progress<DownloadProgressInfo>(info =>
        {
            if (info.Progress is { } p)
            {
                row.Percent = Math.Clamp(p * 100.0, 0.0, 100.0);
            }
            if (info.SpeedBytesPerSec is { } bps)
            {
                row.SpeedBytesPerSec = bps;
                row.SpeedText = info.SpeedText ?? YtDlpDownloadEngine.FormatSpeed(bps);
            }
            if (info.EtaSeconds is { } eta)
            {
                row.EtaSeconds = eta;
            }

            long now = Environment.TickCount64;
            bool important = info.Progress is >= 0.99f || info.Message != row.LastMessage;
            if (!important && now - row.LastUiTickMs < 80) return;
            row.LastUiTickMs = now;
            row.LastMessage = info.Message;

            if (row.Percent > 0.1 || info.Progress is not null)
            {
                row.Bar.IsIndeterminate = false;
                row.Bar.Value = row.Percent;
            }
            else
            {
                row.Bar.IsIndeterminate = true;
            }
            row.MetricsText.Text = $"{Math.Round(row.Percent):F0}% · {row.SpeedText}";
            row.StatusText.Text = info.Message;
            RefreshHeaderStatusSlots();
        });

        try
        {
            var saved = await engine.DownloadAsync(selection, progress, destDir, row.Cts.Token);
            row.IsCompletedSuccessfully = true;
            row.Percent = 100;
            row.ElapsedWatch.Stop();
            row.Bar.IsIndeterminate = false;
            row.Bar.Value = 100;
            row.MetricsText.Text = row.SpeedBytesPerSec > 0 ? $"100% · {row.SpeedText}" : "100% · 完了";
            row.StatusText.Text = $"保存完了: {string.Join(", ", saved.Select(Path.GetFileName))}";
            FluentKit.SetInfoBar(_statusBar, $"保存完了: {string.Join(", ", saved.Select(Path.GetFileName))}", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            row.ElapsedWatch.Stop();
            row.Bar.IsIndeterminate = false;
            row.MetricsText.Text = "中止";
            row.StatusText.Text = "ダウンロードを中止しました。";
        }
        catch (Exception ex)
        {
            row.ElapsedWatch.Stop();
            row.Bar.IsIndeterminate = false;
            row.MetricsText.Text = "失敗";
            row.StatusText.Text = $"失敗: {ex.Message}";
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            row.IsRunning = false;
            row.ActionButton.IsEnabled = true;
            row.ActionButton.Content = "削除";
            _concurrencyLimiter.Release(1);
            UpdateConcurrentJobsHeader();
            RefreshHeaderStatusSlots(force: true);
        }
    }
}
