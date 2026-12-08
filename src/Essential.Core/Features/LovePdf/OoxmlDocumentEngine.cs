using System.IO.Compression;
using System.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.Content;
using PdfSharpCore.Pdf.Content.Objects;
using PdfSharpCore.Pdf.IO;

namespace Essential.Core.Features.LovePdf;

/// <summary>
/// 外部商用 SDK を使わずに PDF ⇔ Word (.docx) / PowerPoint (.pptx) / Excel (.xlsx) を相互変換する OOXML エンジン。
/// </summary>
public static class OoxmlDocumentEngine
{
    public static IReadOnlyList<string> ExtractPdfPageTexts(string pdfPath)
    {
        using var doc = PdfReader.Open(pdfPath, PdfDocumentOpenMode.Import);
        var pages = new List<string>(doc.PageCount);
        for (int i = 0; i < doc.PageCount; i++)
        {
            var sb = new StringBuilder();
            var content = ContentReader.ReadContent(doc.Pages[i]);
            ExtractTextRecursive(content, sb);
            pages.Add(sb.ToString().Trim());
        }
        return pages;
    }

    private static void ExtractTextRecursive(CObject obj, StringBuilder sb)
    {
        switch (obj)
        {
            case COperator op:
                if (op.OpCode.Name is "Tj" or "TJ")
                {
                    foreach (var operand in op.Operands) ExtractTextRecursive(operand, sb);
                    sb.Append(' ');
                }
                else if (op.OpCode.Name is "T*" or "Td" or "TD" or "ET")
                {
                    sb.AppendLine();
                }
                break;
            case CSequence seq:
                foreach (var item in seq) ExtractTextRecursive(item, sb);
                break;
            case CString str:
                sb.Append(str.Value);
                break;
        }
    }

    public static void ConvertPdfToDocx(string pdfPath, string outputDocxPath)
    {
        var pages = ExtractPdfPageTexts(pdfPath);
        WriteDocx(pages, outputDocxPath);
    }

    public static void ConvertPdfToPptx(string pdfPath, string outputPptxPath)
    {
        var pages = ExtractPdfPageTexts(pdfPath);
        WritePptx(pages, outputPptxPath);
    }

    public static void ConvertPdfToXlsx(string pdfPath, string outputXlsxPath)
    {
        var pages = ExtractPdfPageTexts(pdfPath);
        WriteXlsx(pages, outputXlsxPath);
    }

    public static void ConvertOoxmlToPdf(string inputPath, string outputPdfPath)
    {
        string ext = Path.GetExtension(inputPath).ToLowerInvariant();
        var texts = ext switch
        {
            ".docx" => ReadDocxParagraphs(inputPath),
            ".pptx" => ReadPptxSlides(inputPath),
            ".xlsx" => ReadXlsxRows(inputPath),
            _ => throw new NotSupportedException($"未対応の形式です: {ext}")
        };
        RenderTextsToPdf(texts, outputPdfPath);
    }

    public static void WriteDocx(IReadOnlyList<string> pageTexts, string outputPath)
    {
        using var stream = File.Create(outputPath);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);

        WriteZipEntry(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
            </Types>
            """);

        WriteZipEntry(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
            </Relationships>
            """);

        var body = new StringBuilder();
        for (int p = 0; p < pageTexts.Count; p++)
        {
            foreach (var line in (pageTexts[p] ?? "").Split('\n'))
            {
                string escaped = SecurityElement.Escape(line.TrimEnd('\r')) ?? "";
                body.Append($"<w:p><w:r><w:t xml:space=\"preserve\">{escaped}</w:t></w:r></w:p>");
            }
            if (p + 1 < pageTexts.Count)
            {
                body.Append("<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>");
            }
        }

        WriteZipEntry(zip, "word/document.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body>{body}<w:sectPr/></w:body>
            </w:document>
            """);
    }

    public static void WritePptx(IReadOnlyList<string> pageTexts, string outputPath)
    {
        if (pageTexts.Count == 0) pageTexts = [""];
        using var stream = File.Create(outputPath);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);

        var slideOverrides = new StringBuilder();
        var sldIdLst = new StringBuilder();
        var presRels = new StringBuilder();

        for (int i = 0; i < pageTexts.Count; i++)
        {
            int num = i + 1;
            slideOverrides.Append($"<Override PartName=\"/ppt/slides/slide{num}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>");
            sldIdLst.Append($"<p:sldId id=\"{256 + i}\" r:id=\"rId{num}\"/>");
            presRels.Append($"<Relationship Id=\"rId{num}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide{num}.xml\"/>");

            string textEsc = SecurityElement.Escape(pageTexts[i] ?? "") ?? "";
            WriteZipEntry(zip, $"ppt/slides/slide{num}.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <p:sld xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
                  <p:cSld><p:spTree>
                    <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                    <p:grpSpPr/>
                    <p:sp>
                      <p:nvSpPr><p:cNvPr id="2" name="TextBox"/><p:cNvSpPr txBox="1"/><p:nvPr/></p:nvSpPr>
                      <p:spPr><a:xfrm><a:off x="457200" y="457200"/><a:ext cx="8229600" cy="5943600"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                      <p:txBody><a:bodyPr wrap="square"/><a:lstStyle/><a:p><a:r><a:rPr lang="ja-JP" sz="1400"/><a:t>{textEsc}</a:t></a:r></a:p></p:txBody>
                    </p:sp>
                  </p:spTree></p:cSld>
                </p:sld>
                """);
        }

        WriteZipEntry(zip, "[Content_Types].xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>
              {slideOverrides}
            </Types>
            """);

        WriteZipEntry(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/presentation" Target="ppt/presentation.xml"/>
            </Relationships>
            """);

        WriteZipEntry(zip, "ppt/_rels/presentation.xml.rels", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{presRels}</Relationships>
            """);

        WriteZipEntry(zip, "ppt/presentation.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:presentation xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
              <p:sldIdLst>{sldIdLst}</p:sldIdLst>
              <p:sldSz cx="9144000" cy="6858000"/>
              <p:notesSz cx="6858000" cy="9144000"/>
            </p:presentation>
            """);
    }

    public static void WriteXlsx(IReadOnlyList<string> pageTexts, string outputPath)
    {
        using var stream = File.Create(outputPath);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);

        WriteZipEntry(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            </Types>
            """);

        WriteZipEntry(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """);

        WriteZipEntry(zip, "xl/_rels/workbook.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """);

        WriteZipEntry(zip, "xl/workbook.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets><sheet name="Extracted" sheetId="1" r:id="rId1"/></sheets>
            </workbook>
            """);

        var rows = new StringBuilder();
        int rowNum = 1;
        foreach (var page in pageTexts)
        {
            foreach (var line in (page ?? "").Split('\n'))
            {
                var cols = line.TrimEnd('\r').Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length == 0) continue;
                rows.Append($"<row r=\"{rowNum}\">");
                for (int c = 0; c < Math.Min(cols.Length, 20); c++)
                {
                    string colRef = $"{(char)('A' + c)}{rowNum}";
                    string val = SecurityElement.Escape(cols[c]) ?? "";
                    rows.Append($"<c r=\"{colRef}\" t=\"inlineStr\"><is><t>{val}</t></is></c>");
                }
                rows.Append("</row>");
                rowNum++;
            }
        }

        WriteZipEntry(zip, "xl/worksheets/sheet1.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>{rows}</sheetData>
            </worksheet>
            """);
    }

    private const long MaxXmlEntryBytes = 16L * 1024 * 1024;
    private const long MaxTotalArchiveXmlBytes = 64L * 1024 * 1024;

    private static XDocument LoadXmlSafe(ZipArchiveEntry entry, ref long cumulativeBytes)
    {
        if (entry.Length > MaxXmlEntryBytes)
        {
            throw new InvalidDataException($"XML エントリが大きすぎます: {entry.FullName}");
        }
        cumulativeBytes += Math.Max(0, entry.Length);
        if (cumulativeBytes > MaxTotalArchiveXmlBytes)
        {
            throw new InvalidDataException("展開後の XML サイズ上限を超過しました。");
        }

        using var stream = entry.Open();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = 16_000_000
        };
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader);
    }

    private static IReadOnlyList<string> ReadDocxParagraphs(string docxPath)
    {
        using var zip = ZipFile.OpenRead(docxPath);
        var entry = zip.GetEntry("word/document.xml") ?? throw new InvalidOperationException("document.xml が見つかりません");
        long total = 0;
        var doc = LoadXmlSafe(entry, ref total);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        return doc.Descendants(w + "p").Select(p => string.Concat(p.Descendants(w + "t").Select(t => t.Value))).ToList();
    }

    private static IReadOnlyList<string> ReadPptxSlides(string pptxPath)
    {
        using var zip = ZipFile.OpenRead(pptxPath);
        var slideEntries = zip.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.Ordinal);
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var lines = new List<string>();
        long total = 0;
        foreach (var entry in slideEntries)
        {
            var doc = LoadXmlSafe(entry, ref total);
            lines.Add(string.Join("\n", doc.Descendants(a + "p").Select(p => string.Concat(p.Descendants(a + "t").Select(t => t.Value)))));
        }
        return lines;
    }

    private static IReadOnlyList<string> ReadXlsxRows(string xlsxPath)
    {
        using var zip = ZipFile.OpenRead(xlsxPath);
        var sheet = zip.GetEntry("xl/worksheets/sheet1.xml") ?? throw new InvalidOperationException("sheet1.xml が見つかりません");
        long total = 0;
        var doc = LoadXmlSafe(sheet, ref total);
        XNamespace x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        return doc.Descendants(x + "row")
            .Select(r => string.Join(" | ", r.Descendants(x + "t").Select(t => t.Value)))
            .ToList();
    }

    private static void RenderTextsToPdf(IReadOnlyList<string> lines, string outputPdfPath)
    {
        using var doc = new PdfDocument();
        const int linesPerPage = 42;
        var chunks = lines.Count == 0 ? [Array.Empty<string>()] : lines.Chunk(linesPerPage).ToArray();
        foreach (var chunk in chunks)
        {
            var page = doc.AddPage();
            using var bmp = new SkiaSharp.SKBitmap(1240, 1754, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
            using var canvas = new SkiaSharp.SKCanvas(bmp);
            canvas.Clear(SkiaSharp.SKColors.White);
            using var tf = SkiaSharp.SKTypeface.FromFamilyName("Yu Gothic UI") ?? SkiaSharp.SKTypeface.Default;
            using var paint = new SkiaSharp.SKPaint { Typeface = tf, TextSize = 24, Color = new SkiaSharp.SKColor(0xFF121620), IsAntialias = true };

            float y = 96;
            foreach (var line in chunk)
            {
                canvas.DrawText(line ?? "", 72, y, paint);
                y += 36;
            }
            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            using var png = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            using var gfx = XGraphics.FromPdfPage(page);
            using var xImg = XImage.FromStream(() => new MemoryStream(png.ToArray()));
            gfx.DrawImage(xImg, 0, 0, page.Width, page.Height);
        }
        doc.Save(outputPdfPath);
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content.TrimStart());
    }
}
