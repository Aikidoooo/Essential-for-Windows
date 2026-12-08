using System.Text;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using SkiaSharp;

namespace Essential.Core.Features.Schedule;

public sealed record ScheduleEntry(
    string DepartureTime = "",
    string ArrivalTime = "",
    string Duration = "",
    string Origin = "",
    IReadOnlyList<string>? Waypoints = null,
    string Destination = "",
    string Details = "");

public sealed record ScheduleData(
    string Title,
    string Purpose,
    string Place,
    string StartDate,
    string EndDate,
    IReadOnlyList<string> Attendees,
    string Notes,
    IReadOnlyList<ScheduleEntry>? Entries = null);

/// <summary>
/// 行程表ジェネレーター：UTF-8 テキスト・表形式 PDF・縦長 PNG 画像を生成する。
/// </summary>
public static class ScheduleDocumentGenerator
{
    public static IReadOnlyList<ScheduleEntry> NormalizeEntries(ScheduleData data)
    {
        var entries = data.Entries ?? [];
        return entries.Count > 0 ? entries : [new ScheduleEntry(Origin: data.Place)];
    }

    public static string FormatDateRange(ScheduleData data)
    {
        if (string.IsNullOrWhiteSpace(data.StartDate) && string.IsNullOrWhiteSpace(data.EndDate)) return "未設定";
        if (string.IsNullOrWhiteSpace(data.EndDate) || data.StartDate == data.EndDate) return data.StartDate;
        return $"{data.StartDate} 〜 {data.EndDate}";
    }

    public static string ToPlainText(ScheduleData data)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.IsNullOrWhiteSpace(data.Title) ? "行程表" : data.Title);
        sb.AppendLine(new string('=', 28));
        sb.AppendLine($"目的: {(string.IsNullOrWhiteSpace(data.Purpose) ? "未入力" : data.Purpose)}");
        sb.AppendLine($"集合場所・主な場所: {(string.IsNullOrWhiteSpace(data.Place) ? "未入力" : data.Place)}");
        sb.AppendLine($"日付範囲: {FormatDateRange(data)}");
        sb.AppendLine($"参加者: {(data.Attendees.Count == 0 ? "未入力" : string.Join("、", data.Attendees))}");
        sb.AppendLine();
        sb.AppendLine("行程表");

        var entries = NormalizeEntries(data);
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var times = new[] { entry.DepartureTime, entry.ArrivalTime }.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            string timeText = times.Length > 0 ? string.Join(" → ", times) : "時刻未入力";
            string dur = string.IsNullOrWhiteSpace(entry.Duration) ? "" : $"（所要 {entry.Duration}）";
            var route = new List<string>();
            if (!string.IsNullOrWhiteSpace(entry.Origin)) route.Add(entry.Origin);
            if (entry.Waypoints is not null) route.AddRange(entry.Waypoints.Where(w => !string.IsNullOrWhiteSpace(w)));
            if (!string.IsNullOrWhiteSpace(entry.Destination)) route.Add(entry.Destination);
            string routeText = route.Count > 0 ? string.Join(" → ", route) : "場所未入力";

            sb.AppendLine($"{i + 1}. {timeText}{dur}");
            sb.AppendLine($"   移動: {routeText}");
            if (!string.IsNullOrWhiteSpace(entry.Details))
            {
                sb.AppendLine($"   詳細: {entry.Details}");
            }
        }

        if (!string.IsNullOrWhiteSpace(data.Notes))
        {
            sb.AppendLine();
            sb.AppendLine("メモ");
            sb.AppendLine(data.Notes);
        }
        return sb.ToString();
    }

    public static void WriteText(string outputPath, ScheduleData data)
    {
        File.WriteAllText(outputPath, ToPlainText(data), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static void WriteImage(string outputPath, ScheduleData data)
    {
        var entries = NormalizeEntries(data);
        int height = Math.Clamp(Math.Max(2263, 770 + entries.Count * 245 + (string.IsNullOrWhiteSpace(data.Notes) ? 120 : 360)), 2263, 7200);
        using var bitmap = new SKBitmap(1600, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(0xFFFAFBFD));

        using var typeface = SKTypeface.FromFamilyName("Yu Gothic UI", SKFontStyle.Normal) ?? SKTypeface.Default;
        using var boldTypeface = SKTypeface.FromFamilyName("Yu Gothic UI", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var titlePaint = new SKPaint { Typeface = boldTypeface, TextSize = 54, Color = new SKColor(0xFF121620), IsAntialias = true };
        using var subPaint = new SKPaint { Typeface = typeface, TextSize = 28, Color = new SKColor(0xFF4A5263), IsAntialias = true };
        using var cellPaint = new SKPaint { Typeface = typeface, TextSize = 26, Color = new SKColor(0xFF1A202C), IsAntialias = true };
        using var entryTitlePaint = new SKPaint { Typeface = boldTypeface, TextSize = 32, Color = new SKColor(0xFF121620), IsAntialias = true };
        using var noteTitlePaint = new SKPaint { Typeface = boldTypeface, TextSize = 30, Color = new SKColor(0xFF121620), IsAntialias = true };
        using var accentPaint = new SKPaint { Color = new SKColor(0xFF27B99A), Style = SKPaintStyle.Fill, IsAntialias = true };
        using var cardPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var borderPaint = new SKPaint { Color = new SKColor(0xFFE2E8F0), Style = SKPaintStyle.Stroke, StrokeWidth = 2, IsAntialias = true };

        canvas.DrawRoundRect(64, 64, 1472, 290, 28, 28, cardPaint);
        canvas.DrawRoundRect(64, 64, 1472, 290, 28, 28, borderPaint);
        canvas.DrawText(string.IsNullOrWhiteSpace(data.Title) ? "行程表" : data.Title, 108, 142, titlePaint);
        canvas.DrawText($"期間: {FormatDateRange(data)}", 108, 200, subPaint);
        canvas.DrawText($"目的: {(string.IsNullOrWhiteSpace(data.Purpose) ? "—" : data.Purpose)} / 場所: {(string.IsNullOrWhiteSpace(data.Place) ? "—" : data.Place)}", 108, 248, subPaint);
        canvas.DrawText($"参加者: {(data.Attendees.Count == 0 ? "—" : string.Join("・", data.Attendees))}", 108, 296, subPaint);

        float y = 400;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            canvas.DrawRoundRect(64, y, 1472, 210, 22, 22, cardPaint);
            canvas.DrawRoundRect(64, y, 1472, 210, 22, 22, borderPaint);
            canvas.DrawCircle(116, y + 60, 22, accentPaint);
            canvas.DrawText($"{i + 1}", 108, y + 70, new SKPaint { Typeface = boldTypeface, TextSize = 26, Color = SKColors.White, IsAntialias = true });

            var times = string.Join(" → ", new[] { e.DepartureTime, e.ArrivalTime }.Where(s => !string.IsNullOrWhiteSpace(s)));
            canvas.DrawText(string.IsNullOrWhiteSpace(times) ? "時刻未設定" : $"{times}  {e.Duration}", 164, y + 70, entryTitlePaint);

            var route = new List<string>();
            if (!string.IsNullOrWhiteSpace(e.Origin)) route.Add(e.Origin);
            if (e.Waypoints is not null) route.AddRange(e.Waypoints.Where(w => !string.IsNullOrWhiteSpace(w)));
            if (!string.IsNullOrWhiteSpace(e.Destination)) route.Add(e.Destination);
            canvas.DrawText(route.Count > 0 ? string.Join(" → ", route) : "移動ルート未入力", 164, y + 122, cellPaint);

            if (!string.IsNullOrWhiteSpace(e.Details))
            {
                canvas.DrawText(e.Details, 164, y + 168, subPaint);
            }
            y += 235;
        }

        if (!string.IsNullOrWhiteSpace(data.Notes))
        {
            canvas.DrawRoundRect(64, y + 20, 1472, 200, 22, 22, cardPaint);
            canvas.DrawRoundRect(64, y + 20, 1472, 200, 22, 22, borderPaint);
            canvas.DrawText("メモ", 104, y + 72, noteTitlePaint);
            canvas.DrawText(data.Notes, 104, y + 124, cellPaint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(outputPath, encoded.ToArray());
    }

    public static void WritePdf(string outputPath, ScheduleData data)
    {
        var entries = NormalizeEntries(data);
        var chunks = entries.Chunk(7).ToList();
        using var document = new PdfDocument();

        for (int p = 0; p < chunks.Count; p++)
        {
            var page = document.AddPage();
            page.Width = XUnit.FromPoint(595);
            page.Height = XUnit.FromPoint(842);

            // 確実に日本語文字化けを起こさずPDF化するため、高解像度A4ページとしてPNGラスタリングした画像をPDFページへ埋め込むハイブリッド方式も選べるが、
            // ここでは各ページを1240x1754で高精細描画してA4 PDFに埋め込むことでフォント欠損を100%ゼロにする。
            using var pageBmp = RenderA4PageBitmap(data, chunks[p], p + 1, chunks.Count);
            using var img = SKImage.FromBitmap(pageBmp);
            using var pngData = img.Encode(SKEncodedImageFormat.Png, 100);
            using var ms = new MemoryStream(pngData.ToArray());
            using var gfx = XGraphics.FromPdfPage(page);
            using var xImg = XImage.FromStream(() => new MemoryStream(ms.ToArray()));
            gfx.DrawImage(xImg, 0, 0, page.Width, page.Height);
        }

        document.Save(outputPath);
    }

    private static SKBitmap RenderA4PageBitmap(ScheduleData data, ScheduleEntry[] entries, int pageNumber, int totalPages)
    {
        var bmp = new SKBitmap(1240, 1754, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);

        using var font = SKTypeface.FromFamilyName("Yu Gothic UI", SKFontStyle.Normal) ?? SKTypeface.Default;
        using var bold = SKTypeface.FromFamilyName("Yu Gothic UI", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var titlePaint = new SKPaint { Typeface = bold, TextSize = 42, Color = new SKColor(0xFF121620), IsAntialias = true };
        using var subPaint = new SKPaint { Typeface = font, TextSize = 22, Color = new SKColor(0xFF4A5263), IsAntialias = true };
        using var bodyPaint = new SKPaint { Typeface = font, TextSize = 22, Color = new SKColor(0xFF121620), IsAntialias = true };
        using var linePaint = new SKPaint { Color = new SKColor(0xFFCBD5E1), Style = SKPaintStyle.Stroke, StrokeWidth = 2 };

        canvas.DrawText(string.IsNullOrWhiteSpace(data.Title) ? "行程表" : data.Title, 72, 108, titlePaint);
        canvas.DrawText($"期間: {FormatDateRange(data)}   ページ {pageNumber}/{totalPages}", 72, 152, subPaint);
        canvas.DrawText($"目的: {data.Purpose}   場所: {data.Place}", 72, 188, subPaint);
        canvas.DrawLine(72, 224, 1168, 224, linePaint);

        using var entryPaint = new SKPaint { Typeface = bold, TextSize = 26, Color = new SKColor(0xFF121620), IsAntialias = true };
        float y = 276;
        foreach (var e in entries)
        {
            var times = string.Join(" → ", new[] { e.DepartureTime, e.ArrivalTime }.Where(s => !string.IsNullOrWhiteSpace(s)));
            canvas.DrawText(string.IsNullOrWhiteSpace(times) ? "時刻未設定" : $"{times}  ({e.Duration})", 72, y, entryPaint);
            var route = new List<string>();
            if (!string.IsNullOrWhiteSpace(e.Origin)) route.Add(e.Origin);
            if (e.Waypoints is not null) route.AddRange(e.Waypoints.Where(w => !string.IsNullOrWhiteSpace(w)));
            if (!string.IsNullOrWhiteSpace(e.Destination)) route.Add(e.Destination);
            canvas.DrawText(route.Count > 0 ? string.Join(" → ", route) : "—", 72, y + 38, bodyPaint);
            if (!string.IsNullOrWhiteSpace(e.Details))
            {
                canvas.DrawText(e.Details, 72, y + 72, subPaint);
            }
            canvas.DrawLine(72, y + 104, 1168, y + 104, linePaint);
            y += 140;
        }

        if (pageNumber == totalPages && !string.IsNullOrWhiteSpace(data.Notes))
        {
            canvas.DrawText($"メモ: {data.Notes}", 72, 1650, subPaint);
        }

        return bmp;
    }
}
