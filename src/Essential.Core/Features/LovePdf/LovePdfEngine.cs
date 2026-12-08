using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using SkiaSharp;

namespace Essential.Core.Features.LovePdf;

public enum LovePdfTool
{
    Merge,
    ImagesToPdf,
    Compress,
    Rotate,
    HtmlToPdf,
    ScanPro,
    Convert
}

public enum PdfCompressionQuality { Lossless, Balanced, High }
public enum PdfRotationAngle { Rotate90 = 90, Rotate180 = 180, Rotate270 = 270 }
public enum ImageToPdfPageSize { A4Auto, A4Portrait, FitImage }
public enum ImageToPdfMargin { None = 0, Standard = 28 }
public enum PdfConvertDirection { PdfToOther, OtherToPdf }
public enum PdfConvertFormat { Word, PowerPoint, Excel, Jpeg }

public sealed record PdfOperationResult(string OutputPath, int PageCount, long SizeBytes, long? OriginalSizeBytes = null);

/// <summary>
/// L❤VE PDF エンジン：PDF結合・画像からPDF・圧縮最適化・ページ回転・JPEG変換。
/// </summary>
public static class LovePdfEngine
{
    public static PdfOperationResult MergePdfs(IReadOnlyList<string> inputPaths, string outputPath)
    {
        if (inputPaths.Count < 2) throw new ArgumentException("結合には2つ以上のPDFファイルが必要です");
        using var outputDoc = new PdfDocument();
        foreach (var path in inputPaths)
        {
            using var inputDoc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            for (int i = 0; i < inputDoc.PageCount; i++)
            {
                outputDoc.AddPage(inputDoc.Pages[i]);
            }
        }
        outputDoc.Save(outputPath);
        var info = new FileInfo(outputPath);
        return new PdfOperationResult(outputPath, outputDoc.PageCount, info.Length);
    }

    public static PdfOperationResult ImagesToPdf(
        IReadOnlyList<string> imagePaths,
        string outputPath,
        ImageToPdfPageSize pageSize = ImageToPdfPageSize.A4Auto,
        ImageToPdfMargin margin = ImageToPdfMargin.Standard)
    {
        if (imagePaths.Count == 0) throw new ArgumentException("少なくとも1枚の画像を選択してください");
        using var doc = new PdfDocument();
        float marginPt = (float)margin;

        foreach (var imgPath in imagePaths)
        {
            using var bmp = SKBitmap.Decode(imgPath) ?? throw new InvalidOperationException($"画像を読み込めませんでした: {Path.GetFileName(imgPath)}");
            using var img = SKImage.FromBitmap(bmp);
            using var jpgData = img.Encode(SKEncodedImageFormat.Jpeg, 92);

            var page = doc.AddPage();
            double wPt, hPt;
            if (pageSize == ImageToPdfPageSize.FitImage)
            {
                wPt = bmp.Width * 72.0 / 96.0;
                hPt = bmp.Height * 72.0 / 96.0;
            }
            else if (pageSize == ImageToPdfPageSize.A4Auto && bmp.Width > bmp.Height)
            {
                wPt = 841.89;
                hPt = 595.28;
            }
            else
            {
                wPt = 595.28;
                hPt = 841.89;
            }
            page.Width = XUnit.FromPoint(wPt);
            page.Height = XUnit.FromPoint(hPt);

            double availW = Math.Max(10, wPt - marginPt * 2);
            double availH = Math.Max(10, hPt - marginPt * 2);
            double scale = Math.Min(availW / bmp.Width, availH / bmp.Height);
            double drawW = bmp.Width * scale;
            double drawH = bmp.Height * scale;
            double drawX = marginPt + (availW - drawW) / 2.0;
            double drawY = marginPt + (availH - drawH) / 2.0;

            using var gfx = XGraphics.FromPdfPage(page);
            using var xImg = XImage.FromStream(() => new MemoryStream(jpgData.ToArray()));
            gfx.DrawImage(xImg, drawX, drawY, drawW, drawH);
        }

        doc.Save(outputPath);
        var fi = new FileInfo(outputPath);
        return new PdfOperationResult(outputPath, doc.PageCount, fi.Length);
    }

    public static PdfOperationResult RotatePdf(string inputPath, string outputPath, PdfRotationAngle angle, int? singlePageZeroBased = null)
    {
        using var doc = PdfReader.Open(inputPath, PdfDocumentOpenMode.Modify);
        int delta = (int)angle;
        for (int i = 0; i < doc.PageCount; i++)
        {
            if (singlePageZeroBased is not null && singlePageZeroBased.Value != i) continue;
            var page = doc.Pages[i];
            page.Rotate = (page.Rotate + delta) % 360;
        }
        doc.Save(outputPath);
        return new PdfOperationResult(outputPath, doc.PageCount, new FileInfo(outputPath).Length);
    }

    public static PdfOperationResult CompressPdf(string inputPath, string outputPath, PdfCompressionQuality quality)
    {
        long origSize = new FileInfo(inputPath).Length;
        using var doc = PdfReader.Open(inputPath, PdfDocumentOpenMode.Modify);
        doc.Options.FlateEncodeMode = quality == PdfCompressionQuality.High ? PdfFlateEncodeMode.BestCompression : PdfFlateEncodeMode.Default;
        doc.Options.UseFlateDecoderForJpegImages = PdfUseFlateDecoderForJpegImages.Automatic;
        doc.Options.CompressContentStreams = true;
        doc.Options.NoCompression = false;
        doc.Save(outputPath);
        long outSize = new FileInfo(outputPath).Length;
        return new PdfOperationResult(outputPath, doc.PageCount, outSize, origSize);
    }
}
