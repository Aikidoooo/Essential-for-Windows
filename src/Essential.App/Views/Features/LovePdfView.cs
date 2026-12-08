using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.Core.Features.LovePdf;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using Windows.Data.Pdf;
using Windows.Storage;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 L❤VE PDF 統合ワークスペース：
/// 均等 5列ツールセレクター（PDF結合 / PDF圧縮 / PDF回転 / Scan Pro / 作成・変換[画像→PDF・HTML→PDF・Office/JPG変換統合]）。
/// </summary>
public sealed class LovePdfView : UserControl
{
    private enum UnifiedConvertMode { ImagesToPdf, HtmlToPdf, OfficeAndJpg }

    private readonly Grid _toolTabsGrid = new() { ColumnSpacing = 8 };
    private readonly Grid _workspaceHost = new();
    private readonly InfoBar _statusBar = FluentKit.CreateStatusInfoBar();
    private LovePdfTool _activeTool = LovePdfTool.Merge;
    private UnifiedConvertMode _unifiedMode = UnifiedConvertMode.ImagesToPdf;

    public LovePdfView(Action onBack)
    {
        var root = new StackPanel { Spacing = 20 };
        root.Children.Add(FluentKit.CreateFeatureHeader("L❤VE PDF", onBack));
        root.Children.Add(_toolTabsGrid);
        root.Children.Add(_workspaceHost);
        root.Children.Add(_statusBar);

        Content = FluentKit.WrapCenteredPage(root, 1140);
        SwitchTool(LovePdfTool.Merge);
    }

    private void SwitchTool(LovePdfTool tool)
    {
        _activeTool = tool;
        FluentKit.SetInfoBar(_statusBar, "");
        _toolTabsGrid.Children.Clear();
        _toolTabsGrid.ColumnDefinitions.Clear();

        var names = new (LovePdfTool Tool, string Label)[]
        {
            (LovePdfTool.Merge, "PDF結合"),
            (LovePdfTool.Compress, "PDF圧縮"),
            (LovePdfTool.Rotate, "PDF回転"),
            (LovePdfTool.ScanPro, "Scan Pro"),
            (LovePdfTool.Convert, "画像 / HTML / Office・JPG変換")
        };

        for (int i = 0; i < names.Length; i++)
        {
            _toolTabsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var item = names[i];
            var btn = item.Tool == _activeTool
                ? FluentKit.CreatePrimaryButton(item.Label, (_, _) => SwitchTool(item.Tool))
                : FluentKit.CreateSecondaryButton(item.Label, (_, _) => SwitchTool(item.Tool));
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(btn, i);
            _toolTabsGrid.Children.Add(btn);
        }

        _workspaceHost.Children.Clear();
        UIElement view = _activeTool switch
        {
            LovePdfTool.Merge => BuildMergeUi(),
            LovePdfTool.Compress => BuildCompressUi(),
            LovePdfTool.Rotate => BuildRotateUi(),
            LovePdfTool.ScanPro => BuildScanProUi(),
            _ => BuildUnifiedConvertUi()
        };
        ProgressiveMotion.AnimateEntrance(view, 0);
        _workspaceHost.Children.Add(view);
    }

    private UIElement BuildMergeUi()
    {
        var files = new List<string>();
        var listPanel = new StackPanel { Spacing = 6 };
        listPanel.Children.Add(new TextBlock { Text = "まだPDFが選択されていません。", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") });

        void RefreshList()
        {
            listPanel.Children.Clear();
            for (int i = 0; i < files.Count; i++)
            {
                int idx = i;
                listPanel.Children.Add(FluentKit.CreateCard(new Grid
                {
                    ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }, new ColumnDefinition { Width = GridLength.Auto } },
                    Children =
                    {
                        new TextBlock { Text = $"{idx + 1}. {Path.GetFileName(files[idx])}", VerticalAlignment = VerticalAlignment.Center },
                    }
                }, new Thickness(10), 6, secondary: true));
            }
            if (files.Count == 0) listPanel.Children.Add(new TextBlock { Text = "PDFを2つ以上追加してください。", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") });
        }

        var addBtn = FluentKit.CreateSecondaryButton("PDFを追加選択", async (_, _) =>
        {
            var picked = await Win32PlatformHelper.PickMultipleFilesAsync(".pdf");
            files.AddRange(picked);
            RefreshList();
        });
        addBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var clearBtn = FluentKit.CreateSecondaryButton("リストをクリア", (_, _) => { files.Clear(); RefreshList(); });
        clearBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var execBtn = FluentKit.CreatePrimaryButton("結合して保存", async (_, _) =>
        {
            if (files.Count < 2) { FluentKit.SetInfoBar(_statusBar, "2つ以上選択してください。", InfoBarSeverity.Warning); return; }
            var outPath = await Win32PlatformHelper.PickSaveFileAsync("Merged_Essential", "PDF", ".pdf");
            if (outPath is null) return;
            var res = LovePdfEngine.MergePdfs(files, outPath);
            FluentKit.SetInfoBar(_statusBar, $"結合完了: {res.PageCount}ページ ({res.SizeBytes / 1024.0:F1} KB)", InfoBarSeverity.Success);
        });
        execBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var left = FluentKit.CreateWidgetCard("結合操作", "\uEA90", 0xFFD83B01u, new StackPanel { Spacing = 10, Children = { addBtn, clearBtn, execBtn } });
        var right = FluentKit.CreateWidgetCard("結合順キュー", "\uE8FD", 0xFF0078D4u, new ScrollViewer { MaxHeight = 320, Content = listPanel });
        return FluentKit.CreateTwoColumnGrid(left, right, 16);
    }

    private UIElement BuildCompressUi()
    {
        string? picked = null;
        var qualityBox = new ComboBox { Header = "圧縮プリセット", ItemsSource = Enum.GetValues<PdfCompressionQuality>(), SelectedItem = PdfCompressionQuality.Balanced, HorizontalAlignment = HorizontalAlignment.Stretch };
        var info = new TextBlock { Text = "PDFファイルが未選択です。", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };

        var pickBtn = FluentKit.CreateSecondaryButton("PDFを選択", async (_, _) =>
        {
            picked = await Win32PlatformHelper.PickSingleFileAsync(".pdf");
            if (picked is not null) info.Text = $"{Path.GetFileName(picked)} ({new FileInfo(picked).Length / 1024.0:F1} KB)";
        });
        pickBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var goBtn = FluentKit.CreatePrimaryButton("最適化して保存", async (_, _) =>
        {
            if (picked is null) { FluentKit.SetInfoBar(_statusBar, "先にPDFを選択してください。", InfoBarSeverity.Warning); return; }
            var outPath = await Win32PlatformHelper.PickSaveFileAsync(Path.GetFileNameWithoutExtension(picked) + "_compressed", "PDF", ".pdf");
            if (outPath is null) return;
            var res = LovePdfEngine.CompressPdf(picked, outPath, (PdfCompressionQuality)qualityBox.SelectedItem);
            FluentKit.SetInfoBar(_statusBar, $"圧縮完了: {res.OriginalSizeBytes / 1024.0:F1} KB → {res.SizeBytes / 1024.0:F1} KB", InfoBarSeverity.Success);
        });
        goBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        return FluentKit.CreateTwoColumnGrid(
            FluentKit.CreateWidgetCard("圧縮設定", "\uE74E", 0xFF0078D4u, new StackPanel { Spacing = 12, Children = { qualityBox, pickBtn, goBtn } }),
            FluentKit.CreateWidgetCard("対象ファイル", "\uEA90", 0xFF8764B8u, info),
            16);
    }

    private UIElement BuildRotateUi()
    {
        string? picked = null;
        var angleBox = new ComboBox { Header = "回転角度", ItemsSource = Enum.GetValues<PdfRotationAngle>(), SelectedItem = PdfRotationAngle.Rotate90, HorizontalAlignment = HorizontalAlignment.Stretch };
        var info = new TextBlock { Text = "PDFファイルが未選択です。", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };

        var pickBtn = FluentKit.CreateSecondaryButton("PDFを選択", async (_, _) =>
        {
            picked = await Win32PlatformHelper.PickSingleFileAsync(".pdf");
            if (picked is not null) info.Text = Path.GetFileName(picked);
        });
        pickBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var goBtn = FluentKit.CreatePrimaryButton("回転して保存", async (_, _) =>
        {
            if (picked is null) { FluentKit.SetInfoBar(_statusBar, "先にPDFを選択してください。", InfoBarSeverity.Warning); return; }
            var outPath = await Win32PlatformHelper.PickSaveFileAsync(Path.GetFileNameWithoutExtension(picked) + "_rotated", "PDF", ".pdf");
            if (outPath is null) return;
            var res = LovePdfEngine.RotatePdf(picked, outPath, (PdfRotationAngle)angleBox.SelectedItem);
            FluentKit.SetInfoBar(_statusBar, $"回転完了 ({res.PageCount}ページ): {outPath}", InfoBarSeverity.Success);
        });
        goBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        return FluentKit.CreateTwoColumnGrid(
            FluentKit.CreateWidgetCard("回転設定", "\uE7AD", 0xFF0078D4u, new StackPanel { Spacing = 12, Children = { angleBox, pickBtn, goBtn } }),
            FluentKit.CreateWidgetCard("対象ファイル", "\uEA90", 0xFF8764B8u, info),
            16);
    }

    private UIElement BuildScanProUi()
    {
        SKBitmap? sourceBmp = null;
        SKBitmap? normalizedBmp = null;
        var previewImg = new Image { MaxHeight = 380, Stretch = Stretch.Uniform };

        var pickBtn = FluentKit.CreateSecondaryButton("書類写真を選択", async (_, _) =>
        {
            var path = await Win32PlatformHelper.PickSingleFileAsync(".png", ".jpg", ".jpeg", ".webp");
            if (path is null) return;
            sourceBmp?.Dispose();
            normalizedBmp?.Dispose();
            sourceBmp = SKBitmap.Decode(path);
            if (sourceBmp is null) return;
            var quad = PdfScanProEngine.DetectDocumentQuad(sourceBmp);
            using var warped = PdfScanProEngine.WarpPerspective(sourceBmp, quad);
            normalizedBmp = PdfScanProEngine.NormalizeDocumentLighting(warped);
            previewImg.Source = Win32PlatformHelper.ToWriteableBitmap(normalizedBmp);
            FluentKit.SetInfoBar(_statusBar, "四角形検出・射影補正・照明均一化が完了しました。", InfoBarSeverity.Success);
        });
        pickBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var exportBtn = FluentKit.CreatePrimaryButton("検索可能 PDF として保存", async (_, _) =>
        {
            if (normalizedBmp is null) { FluentKit.SetInfoBar(_statusBar, "先に書類写真を読み込んでください。", InfoBarSeverity.Warning); return; }
            var outPath = await Win32PlatformHelper.PickSaveFileAsync($"ScanPro_{DateTime.Now:yyyyMMdd_HHmm}", "PDF", ".pdf");
            if (outPath is null) return;

            string tmpImg = Path.Combine(Path.GetTempPath(), $"scan_ocr_{Guid.NewGuid():N}.png");
            try
            {
                using var img = SKImage.FromBitmap(normalizedBmp);
                using var png = img.Encode(SKEncodedImageFormat.Png, 100);
                await File.WriteAllBytesAsync(tmpImg, png.ToArray());
                string ocrText = await ScannerView.RecognizeTextWithWindowsOcrAsync(tmpImg);
                var blocks = ocrText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select((line, idx) => new ScanTextBlock(line, new SKRect(40, 40 + idx * 36, normalizedBmp.Width - 40, 72 + idx * 36), false))
                    .ToList();
                var res = PdfScanProEngine.ExportScanToPdf(normalizedBmp, blocks, outPath);
                FluentKit.SetInfoBar(_statusBar, $"PDF Scan Pro 出力完了（OCR {blocks.Count}行埋め込み, {res.SizeBytes / 1024.0:F1} KB）", InfoBarSeverity.Success);
            }
            finally
            {
                if (File.Exists(tmpImg)) File.Delete(tmpImg);
            }
        });
        exportBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        return FluentKit.CreateTwoColumnGrid(
            FluentKit.CreateWidgetCard("PDF Scan Pro", "\uE722", 0xFF038387u, new StackPanel { Spacing = 12, Children = { pickBtn, exportBtn } }),
            FluentKit.CreateWidgetCard("補正後プレビュー", "\uEB9F", 0xFF0078D4u, previewImg),
            16);
    }

    /// <summary>
    /// 画像→PDF / HTML→PDF / Office・JPG変換 を同じ欄にまとめた統合変換ワークスペース。
    /// </summary>
    private UIElement BuildUnifiedConvertUi()
    {
        var outerStack = new StackPanel { Spacing = 16 };
        var subTabGrid = new Grid { ColumnSpacing = 8 };
        var subWorkspaceHost = new Grid();

        void RenderSubMode()
        {
            subTabGrid.Children.Clear();
            subTabGrid.ColumnDefinitions.Clear();
            var modes = new (UnifiedConvertMode Mode, string Label)[]
            {
                (UnifiedConvertMode.ImagesToPdf, "画像 → PDF"),
                (UnifiedConvertMode.HtmlToPdf, "HTML → PDF"),
                (UnifiedConvertMode.OfficeAndJpg, "Office / JPG 相互変換")
            };
            for (int i = 0; i < modes.Length; i++)
            {
                subTabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var m = modes[i];
                var btn = m.Mode == _unifiedMode
                    ? FluentKit.CreatePrimaryButton(m.Label, (_, _) => { _unifiedMode = m.Mode; RenderSubMode(); })
                    : FluentKit.CreateSecondaryButton(m.Label, (_, _) => { _unifiedMode = m.Mode; RenderSubMode(); });
                btn.HorizontalAlignment = HorizontalAlignment.Stretch;
                Grid.SetColumn(btn, i);
                subTabGrid.Children.Add(btn);
            }

            subWorkspaceHost.Children.Clear();
            UIElement body = _unifiedMode switch
            {
                UnifiedConvertMode.ImagesToPdf => BuildImagesToPdfContent(),
                UnifiedConvertMode.HtmlToPdf => BuildHtmlToPdfContent(),
                _ => BuildOfficeAndJpgContent()
            };
            ProgressiveMotion.AnimateEntrance(body, 0);
            subWorkspaceHost.Children.Add(body);
        }

        outerStack.Children.Add(FluentKit.CreateCard(subTabGrid, new Thickness(6), 8, secondary: true));
        outerStack.Children.Add(subWorkspaceHost);
        RenderSubMode();
        return outerStack;
    }

    private UIElement BuildImagesToPdfContent()
    {
        var images = new List<string>();
        var listText = new TextBlock { Text = "画像を選択してください。", TextWrapping = TextWrapping.Wrap, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };
        var sizeBox = new ComboBox { Header = "ページサイズ", ItemsSource = Enum.GetValues<ImageToPdfPageSize>(), SelectedItem = ImageToPdfPageSize.A4Auto, HorizontalAlignment = HorizontalAlignment.Stretch };
        var marginBox = new ComboBox { Header = "余白", ItemsSource = Enum.GetValues<ImageToPdfMargin>(), SelectedItem = ImageToPdfMargin.Standard, HorizontalAlignment = HorizontalAlignment.Stretch };

        var pickBtn = FluentKit.CreateSecondaryButton("画像を選択（複数可）", async (_, _) =>
        {
            var picked = await Win32PlatformHelper.PickMultipleFilesAsync(".png", ".jpg", ".jpeg", ".webp");
            images.AddRange(picked);
            listText.Text = images.Count == 0
                ? "画像を選択してください。"
                : string.Join("\n", images.Select((x, i) => $"{i + 1}. {Path.GetFileName(x)}"));
        });
        pickBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var clearBtn = FluentKit.CreateSecondaryButton("一覧をクリア", (_, _) =>
        {
            images.Clear();
            listText.Text = "画像を選択してください。";
        });
        clearBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var createBtn = FluentKit.CreatePrimaryButton("PDFを作成", async (_, _) =>
        {
            if (images.Count == 0) { FluentKit.SetInfoBar(_statusBar, "画像を選択してください。", InfoBarSeverity.Warning); return; }
            var outPath = await Win32PlatformHelper.PickSaveFileAsync("Images_Essential", "PDF", ".pdf");
            if (outPath is null) return;
            var res = LovePdfEngine.ImagesToPdf(images, outPath, (ImageToPdfPageSize)sizeBox.SelectedItem, (ImageToPdfMargin)marginBox.SelectedItem);
            FluentKit.SetInfoBar(_statusBar, $"PDF作成完了: {res.PageCount}ページ ({res.SizeBytes / 1024.0:F1} KB)", InfoBarSeverity.Success);
        });
        createBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var left = FluentKit.CreateWidgetCard("画像 → PDF 設定", "\uEB9F", 0xFF0078D4u, new StackPanel
        {
            Spacing = 12,
            Children = { FluentKit.CreateTwoColumnGrid(sizeBox, marginBox, 12), FluentKit.CreateTwoColumnGrid(pickBtn, clearBtn, 8), createBtn }
        });
        var right = FluentKit.CreateWidgetCard("選択画像一覧", "\uE8A5", 0xFF107C10u, new ScrollViewer { MaxHeight = 320, Content = listText });
        return FluentKit.CreateTwoColumnGrid(left, right, 16);
    }

    private UIElement BuildHtmlToPdfContent()
    {
        var urlBox = new TextBox { Header = "Web URL", PlaceholderText = "https://example.com" };
        var web = new WebView2 { Height = 360 };
        bool webGuardAttached = false;

        var loadBtn = FluentKit.CreateSecondaryButton("プレビュー読込", async (_, _) =>
        {
            if (!Uri.TryCreate(urlBox.Text.Trim(), UriKind.Absolute, out var u) ||
                (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            {
                FluentKit.SetInfoBar(_statusBar, "http または https の公開 URL を入力してください。", InfoBarSeverity.Warning);
                return;
            }
            await web.EnsureCoreWebView2Async();
            if (!webGuardAttached)
            {
                webGuardAttached = true;
                web.NavigationStarting += (_, args) =>
                {
                    if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var nav) ||
                        (nav.Scheme != Uri.UriSchemeHttp && nav.Scheme != Uri.UriSchemeHttps))
                    {
                        args.Cancel = true;
                    }
                };
            }
            web.Source = u;
        });
        loadBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var saveBtn = FluentKit.CreatePrimaryButton("PDF保存", async (_, _) =>
        {
            var outPath = await Win32PlatformHelper.PickSaveFileAsync("WebPage_Essential", "PDF", ".pdf");
            if (outPath is null) return;
            await web.EnsureCoreWebView2Async();
            bool ok = await web.CoreWebView2.PrintToPdfAsync(outPath, null);
            FluentKit.SetInfoBar(_statusBar, ok ? $"PDF出力完了: {outPath}" : "PDF出力に失敗しました。", ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        });
        saveBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        return FluentKit.CreateTwoColumnGrid(
            FluentKit.CreateWidgetCard("HTML → PDF 設定", "\uE774", 0xFF0078D4u, new StackPanel { Spacing = 12, Children = { urlBox, FluentKit.CreateTwoColumnGrid(loadBtn, saveBtn, 8) } }),
            FluentKit.CreateWidgetCard("ページプレビュー", "\uE8A1", 0xFF107C10u, web),
            16);
    }

    private UIElement BuildOfficeAndJpgContent()
    {
        string? picked = null;
        var dirBox = new ComboBox { Header = "変換方向", ItemsSource = Enum.GetValues<PdfConvertDirection>(), SelectedItem = PdfConvertDirection.PdfToOther, HorizontalAlignment = HorizontalAlignment.Stretch };
        var fmtBox = new ComboBox { Header = "出力形式", ItemsSource = Enum.GetValues<PdfConvertFormat>(), SelectedItem = PdfConvertFormat.Word, HorizontalAlignment = HorizontalAlignment.Stretch };
        var info = new TextBlock { Text = "対象ファイルが未選択です。", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };

        var pickBtn = FluentKit.CreateSecondaryButton("ファイルを選択", async (_, _) =>
        {
            picked = await Win32PlatformHelper.PickSingleFileAsync(".pdf", ".docx", ".pptx", ".xlsx");
            if (picked is not null) info.Text = $"{Path.GetFileName(picked)} ({new FileInfo(picked).Length / 1024.0:F1} KB)";
        });
        pickBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var runBtn = FluentKit.CreatePrimaryButton("相互変換を実行", async (_, _) =>
        {
            if (picked is null) { FluentKit.SetInfoBar(_statusBar, "対象ファイルを選択してください。", InfoBarSeverity.Warning); return; }
            var dir = (PdfConvertDirection)dirBox.SelectedItem;
            var fmt = (PdfConvertFormat)fmtBox.SelectedItem;
            if (dir == PdfConvertDirection.OtherToPdf)
            {
                var outPath = await Win32PlatformHelper.PickSaveFileAsync(Path.GetFileNameWithoutExtension(picked), "PDF", ".pdf");
                if (outPath is null) return;
                OoxmlDocumentEngine.ConvertOoxmlToPdf(picked, outPath);
                FluentKit.SetInfoBar(_statusBar, $"PDF変換完了: {outPath}", InfoBarSeverity.Success);
            }
            else
            {
                if (fmt == PdfConvertFormat.Jpeg)
                {
                    var folder = await Win32PlatformHelper.PickFolderAsync();
                    if (folder is null) return;
                    var sFile = await StorageFile.GetFileFromPathAsync(picked);
                    var pdfDoc = await PdfDocument.LoadFromFileAsync(sFile);
                    for (uint p = 0; p < pdfDoc.PageCount; p++)
                    {
                        using var page = pdfDoc.GetPage(p);
                        string outJpg = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(picked)}_p{p + 1}.jpg");
                        var outStorage = await (await StorageFolder.GetFolderFromPathAsync(folder)).CreateFileAsync(Path.GetFileName(outJpg), CreationCollisionOption.ReplaceExisting);
                        using var stream = await outStorage.OpenAsync(FileAccessMode.ReadWrite);
                        await page.RenderToStreamAsync(stream);
                    }
                    FluentKit.SetInfoBar(_statusBar, $"全{pdfDoc.PageCount}ページを画像出力しました: {folder}", InfoBarSeverity.Success);
                }
                else
                {
                    string ext = fmt switch { PdfConvertFormat.Word => ".docx", PdfConvertFormat.PowerPoint => ".pptx", _ => ".xlsx" };
                    var outPath = await Win32PlatformHelper.PickSaveFileAsync(Path.GetFileNameWithoutExtension(picked), fmt.ToString(), ext);
                    if (outPath is null) return;
                    switch (fmt)
                    {
                        case PdfConvertFormat.Word: OoxmlDocumentEngine.ConvertPdfToDocx(picked, outPath); break;
                        case PdfConvertFormat.PowerPoint: OoxmlDocumentEngine.ConvertPdfToPptx(picked, outPath); break;
                        case PdfConvertFormat.Excel: OoxmlDocumentEngine.ConvertPdfToXlsx(picked, outPath); break;
                    }
                    FluentKit.SetInfoBar(_statusBar, $"変換完了: {outPath}", InfoBarSeverity.Success);
                }
            }
        });
        runBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        return FluentKit.CreateTwoColumnGrid(
            FluentKit.CreateWidgetCard("Office / JPG 相互変換", "\uE8AB", 0xFF0078D4u, new StackPanel
            {
                Spacing = 12,
                Children = { FluentKit.CreateTwoColumnGrid(dirBox, fmtBox, 12), pickBtn, runBtn }
            }),
            FluentKit.CreateWidgetCard("対象ファイル", "\uE8A5", 0xFF8764B8u, info),
            16);
    }
}
