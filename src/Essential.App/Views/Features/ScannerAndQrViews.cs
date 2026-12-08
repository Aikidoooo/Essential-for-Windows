using System.Diagnostics;
using Essential.App.Navigation;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.Core.Features.Scanner;
using Essential.Core.Qr;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using Windows.ApplicationModel.DataTransfer;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.UI;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 統合スキャナー画面：
/// 明確なセグメント切替バー（QRコード / 文字スキャン OCR）＋左右対称 2列（操作・検証 / 解析結果・Google翻訳）。
/// </summary>
public sealed class ScannerView : UserControl
{
    private readonly AppShellContext _shell;
    private bool _textMode;
    private readonly TextBox _resultBox = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 200, PlaceholderText = "読み取り結果がここに表示されます" };
    private readonly InfoBar _statusBar = FluentKit.CreateStatusInfoBar();
    private readonly StackPanel _voucherPanel = new() { Spacing = 8 };
    private readonly WebView2 _translateWebView = new() { Height = 360, Visibility = Visibility.Collapsed };
    private readonly Button _qrSegmentBtn;
    private readonly Button _ocrSegmentBtn;
    private readonly Button _scanFileBtn;
    private readonly Button _translateBtn;
    private readonly TextBlock _modeSummaryText = new() { Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), TextWrapping = TextWrapping.Wrap };

    public ScannerView(AppShellContext shell, Action onBack)
    {
        _shell = shell;
        var root = new StackPanel { Spacing = 16 };
        root.Children.Add(FluentKit.CreateFeatureHeader("スキャナー", onBack));

        // 見やすく直感的なセグメント切替バー（QRコード / 文字スキャン）
        _qrSegmentBtn = CreateModeSegmentButton("\uED14", "QRコード スキャン", "QRやXP・デザイン配布コードを読み取る", () => SetMode(false));
        _ocrSegmentBtn = CreateModeSegmentButton("\uE8C1", "文字スキャン (OCR)", "画像内の日本語・英語テキストを文字認識", () => SetMode(true));

        var modeSegmentGrid = new Grid { ColumnSpacing = 8 };
        modeSegmentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeSegmentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_qrSegmentBtn, 0);
        Grid.SetColumn(_ocrSegmentBtn, 1);
        modeSegmentGrid.Children.Add(_qrSegmentBtn);
        modeSegmentGrid.Children.Add(_ocrSegmentBtn);

        var modeSwitchCard = FluentKit.CreateCard(modeSegmentGrid, new Thickness(6), 8, secondary: true);
        ProgressiveMotion.AnimateEntrance(modeSwitchCard, 0);
        root.Children.Add(modeSwitchCard);

        var actionGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        actionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _scanFileBtn = FluentKit.CreatePrimaryButton("QR画像を読み込む", async (_, _) => await ScanImageFileAsync());
        var camBtn = FluentKit.CreateSecondaryButton("カメラアプリを起動", async (_, _) => await CaptureWithCameraAsync());
        var verifyBtn = FluentKit.CreateSecondaryButton("テキストを再検証", (_, _) => InspectText(_resultBox.Text));
        _translateBtn = FluentKit.CreateSecondaryButton("Google翻訳を開く", async (_, _) => await OpenTranslationAsync());

        foreach (var b in new[] { _scanFileBtn, camBtn, verifyBtn, _translateBtn }) b.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetRow(_scanFileBtn, 0); Grid.SetColumn(_scanFileBtn, 0);
        Grid.SetRow(camBtn, 0); Grid.SetColumn(camBtn, 1);
        Grid.SetRow(verifyBtn, 1); Grid.SetColumn(verifyBtn, 0);
        Grid.SetRow(_translateBtn, 1); Grid.SetColumn(_translateBtn, 1);
        actionGrid.Children.Add(_scanFileBtn);
        actionGrid.Children.Add(camBtn);
        actionGrid.Children.Add(verifyBtn);
        actionGrid.Children.Add(_translateBtn);

        var leftCard = FluentKit.CreateWidgetCard("読み取り操作と検証", "\uED14", 0xFF107C10u, new StackPanel
        {
            Spacing = 12,
            Children = { _modeSummaryText, actionGrid, _statusBar, _voucherPanel }
        });

        var copyBtn = FluentKit.CreateSubtleButton("結果をコピー", (_, _) =>
        {
            if (string.IsNullOrEmpty(_resultBox.Text)) return;
            var dp = new DataPackage();
            dp.SetText(_resultBox.Text);
            Clipboard.SetContent(dp);
            _shell.Notify("結果をクリップボードにコピーしました");
        });

        var rightCard = FluentKit.CreateWidgetCard("解析テキスト & 翻訳", "\uE8C1", 0xFF0078D4u, new StackPanel
        {
            Spacing = 12,
            Children = { _resultBox, _translateWebView }
        }, copyBtn);

        var split = FluentKit.CreateTwoColumnGrid(leftCard, rightCard, 16);
        ProgressiveMotion.AnimateEntrance(split, 1);
        root.Children.Add(split);

        Content = FluentKit.WrapCenteredPage(root, 1140);
        SetMode(false);
    }

    private static Button CreateModeSegmentButton(string glyph, string title, string subtitle, Action onClick)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14 };
        var subBlock = new TextBlock { Text = subtitle, FontSize = 11, Opacity = 0.85, TextTrimming = TextTrimming.CharacterEllipsis };

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(icon, 0);
        var textStack = new StackPanel { Spacing = 2, Children = { titleBlock, subBlock } };
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(icon);
        grid.Children.Add(textStack);

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(6),
            Content = grid
        };
        btn.Click += (_, _) => onClick();
        ProgressiveMotion.AttachPressSpring(btn, 0.985f);
        return btn;
    }

    private void SetMode(bool textMode)
    {
        _textMode = textMode;
        _qrSegmentBtn.Style = FluentKit.ResourceStyle(textMode ? "EssentialSubtleActionButtonStyle" : "EssentialPrimaryActionButtonStyle");
        _ocrSegmentBtn.Style = FluentKit.ResourceStyle(textMode ? "EssentialPrimaryActionButtonStyle" : "EssentialSubtleActionButtonStyle");

        _scanFileBtn.Content = textMode ? "文字画像を読み込む" : "QR画像を読み込む";
        _translateBtn.IsEnabled = textMode || !string.IsNullOrWhiteSpace(_resultBox.Text);
        _modeSummaryText.Text = textMode
            ? "現在のモード: 文字スキャン (OCR) — 画像から日本語・英語のテキストを抽出して翻訳できます。"
            : "現在のモード: QRコード — URL や Essential 配布 QR コードを画像から読み取ります。";
        FluentKit.SetInfoBar(_statusBar,
            textMode ? "「文字画像を読み込む」からスキャンする画像を選択してください。" : "「QR画像を読み込む」から QR コード画像を選択してください。",
            InfoBarSeverity.Informational);
    }

    private async Task CaptureWithCameraAsync()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "microsoft.windows.camera:", UseShellExecute = true });
            FluentKit.SetInfoBar(_statusBar, "カメラを起動しました。撮影後、左の読込ボタンから画像を選択してください。", InfoBarSeverity.Informational);
        }
        catch
        {
            await ScanImageFileAsync();
        }
    }

    private async Task ScanImageFileAsync()
    {
        var path = await Win32PlatformHelper.PickSingleFileAsync(".png", ".jpg", ".jpeg", ".webp", ".bmp");
        if (path is null) return;

        if (!_textMode)
        {
            string? qr = QrCodeService.DecodeQrFromFile(path);
            if (string.IsNullOrWhiteSpace(qr))
            {
                FluentKit.SetInfoBar(_statusBar, "QRコードを検出できませんでした。明るい画像でお試しください。", InfoBarSeverity.Warning);
                return;
            }
            _resultBox.Text = qr;
            InspectText(qr);
        }
        else
        {
            FluentKit.SetInfoBar(_statusBar, "Windows OCR エンジンで文字を認識しています...", InfoBarSeverity.Informational);
            try
            {
                string recognized = await RecognizeTextWithWindowsOcrAsync(path);
                _resultBox.Text = recognized;
                _translateBtn.IsEnabled = !string.IsNullOrWhiteSpace(recognized);
                FluentKit.SetInfoBar(_statusBar,
                    string.IsNullOrWhiteSpace(recognized) ? "文字を検出できませんでした。" : "文字認識が完了しました。",
                    string.IsNullOrWhiteSpace(recognized) ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                FluentKit.SetInfoBar(_statusBar, $"OCRエラー: {ex.Message}", InfoBarSeverity.Error);
            }
        }
    }

    private void InspectText(string raw)
    {
        _voucherPanel.Children.Clear();
        if (string.IsNullOrWhiteSpace(raw)) return;

        if (raw.StartsWith(XpVoucher.Prefix, StringComparison.Ordinal))
        {
            try
            {
                string modPath = Path.Combine(AppContext.BaseDirectory, "Assets", "xp-issuer-public.txt");
                string modulus = File.ReadAllText(modPath);
                var grant = XpVoucher.Verify(raw, modulus);
                FluentKit.SetInfoBar(_statusBar, $"正規XP配布QRを検出しました (+{grant.Points:N0} XP)", InfoBarSeverity.Success);
                _voucherPanel.Children.Add(FluentKit.CreatePrimaryButton($"{grant.Points:N0} XP を受け取る", (_, _) =>
                {
                    bool ok = _shell.ProgressStore.RedeemQrXp(raw, modulus);
                    FluentKit.SetInfoBar(_statusBar, ok ? $"{grant.Points:N0} XP を受け取りました" : "このXPコードは既に受取済みです", ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                    _voucherPanel.Children.Clear();
                }));
            }
            catch (Exception ex) { FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error); }
        }
        else if (raw.StartsWith(DesignVoucher.Prefix, StringComparison.Ordinal))
        {
            try
            {
                string modPath = Path.Combine(AppContext.BaseDirectory, "Assets", "design-issuer-public.txt");
                string modulus = File.ReadAllText(modPath);
                var grant = DesignVoucher.Verify(raw, modulus, Essential.Core.Appearance.AppThemeCatalog.SupportedDesignIds);
                FluentKit.SetInfoBar(_statusBar, $"期間限定デザインQRを検出しました ({grant.DesignId})", InfoBarSeverity.Success);
                _voucherPanel.Children.Add(FluentKit.CreatePrimaryButton("デザインを受け取る", (_, _) =>
                {
                    bool ok = _shell.DesignAccessStore.Redeem(raw, modulus);
                    FluentKit.SetInfoBar(_statusBar, ok ? $"デザイン「{grant.DesignId}」を有効化しました" : "この配布QRは既に受取済みです", ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                    _voucherPanel.Children.Clear();
                }));
            }
            catch (Exception ex) { FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error); }
        }
        else if (Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
        {
            FluentKit.SetInfoBar(_statusBar, "Web URL を検出しました。", InfoBarSeverity.Informational);
            _voucherPanel.Children.Add(FluentKit.CreatePrimaryButton("ブラウザで開く", (_, _) =>
            {
                Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
            }));
        }
    }

    private async Task OpenTranslationAsync()
    {
        var chunks = ScanTranslationHelper.SplitTranslationChunks(_resultBox.Text);
        if (chunks.Count == 0)
        {
            FluentKit.SetInfoBar(_statusBar, "翻訳するテキストがありません。", InfoBarSeverity.Warning);
            return;
        }
        _translateWebView.Visibility = Visibility.Visible;
        await _translateWebView.EnsureCoreWebView2Async();
        _translateWebView.Source = new Uri(ScanTranslationHelper.BuildGoogleTranslateUrl(chunks[0]));
    }

    public static async Task<string> RecognizeTextWithWindowsOcrAsync(string filePath)
    {
        var file = await StorageFile.GetFileFromPathAsync(filePath);
        using var stream = await file.OpenAsync(FileAccessMode.Read);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

        var engine = OcrEngine.TryCreateFromLanguage(new Language("ja"))
                     ?? OcrEngine.TryCreateFromUserProfileLanguages()
                     ?? throw new InvalidOperationException("Windows OCR 言語パックが利用できません。");

        var result = await engine.RecognizeAsync(softwareBitmap);
        return string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
    }
}

/// <summary>
/// WinUI 3 QR Create 画面：左右対称 2列（左: テキスト入力・保存 / 右: 320×320 リアルタイムプレビュー）。
/// </summary>
public sealed class QrCreateView : UserControl
{
    private readonly TextBox _inputBox = new() { Header = "URL またはテキスト", PlaceholderText = "https://example.com", AcceptsReturn = true, MinHeight = 160 };
    private readonly Image _previewImage = new() { Width = 280, Height = 280 };
    private readonly InfoBar _statusBar = FluentKit.CreateStatusInfoBar();
    private SKBitmap? _currentQr;

    public QrCreateView(Action onBack)
    {
        var root = new StackPanel { Spacing = 20 };
        root.Children.Add(FluentKit.CreateFeatureHeader("QR Create", onBack));

        _inputBox.TextChanged += (_, _) => Regenerate();

        var saveBtn = FluentKit.CreatePrimaryButton("PNG画像を保存 (512×512)", async (_, _) => await SavePngAsync());
        saveBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        var clearBtn = FluentKit.CreateSecondaryButton("クリア", (_, _) => _inputBox.Text = "");
        clearBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var btnGrid = FluentKit.CreateTwoColumnGrid(saveBtn, clearBtn, 8);
        var leftCard = FluentKit.CreateWidgetCard("入力内容と出力", "\uE70F", 0xFF0078D4u, new StackPanel
        {
            Spacing = 14,
            Children = { _inputBox, btnGrid, _statusBar }
        });

        var qrBox = new Border
        {
            Width = 304,
            Height = 304,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = FluentKit.ResourceBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _previewImage
        };

        var rightCard = FluentKit.CreateWidgetCard("QRコード プレビュー", "\uED14", 0xFF107C10u, qrBox);

        var split = FluentKit.CreateTwoColumnGrid(leftCard, rightCard, 16);
        ProgressiveMotion.AnimateEntrance(split, 0);
        root.Children.Add(split);

        Content = FluentKit.WrapCenteredPage(root, 1140);
    }

    private void Regenerate()
    {
        _currentQr?.Dispose();
        _currentQr = null;
        if (string.IsNullOrWhiteSpace(_inputBox.Text))
        {
            _previewImage.Source = null;
            return;
        }
        try
        {
            _currentQr = QrCodeService.GenerateQrBitmap(_inputBox.Text, 512);
            _previewImage.Source = Win32PlatformHelper.ToWriteableBitmap(_currentQr);
            FluentKit.SetInfoBar(_statusBar, "");
        }
        catch (Exception ex)
        {
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error);
        }
    }

    private async Task SavePngAsync()
    {
        if (_currentQr is null)
        {
            FluentKit.SetInfoBar(_statusBar, "先にテキストを入力してください。", InfoBarSeverity.Warning);
            return;
        }
        var path = await Win32PlatformHelper.PickSaveFileAsync($"Essential_QR_{DateTime.Now:yyyyMMdd_HHmm}", "PNG画像", ".png");
        if (path is null) return;
        using var img = SKImage.FromBitmap(_currentQr);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        await File.WriteAllBytesAsync(path, data.ToArray());
        FluentKit.SetInfoBar(_statusBar, $"保存しました: {path}", InfoBarSeverity.Success);
    }
}
