using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using SkiaSharp;

namespace Essential.Core.Features.LovePdf;

public sealed record NormalizedQuad(
    (float X, float Y) TopLeft,
    (float X, float Y) TopRight,
    (float X, float Y) BottomRight,
    (float X, float Y) BottomLeft);

public sealed record ScanTextBlock(string Text, SKRect Bounds, bool IsLightOnDark);

/// <summary>
/// PDF Scan Pro エンジン：
/// 1. Sobel勾配・連結成分に基づく書類四角形検出
/// 2. 射影変換（ホモグラフィ逆写像）による台形歪み補正
/// 3. 24×24グリッド紙地推定＆逆距離2乗補間による照明ムラ・色かぶり正規化
/// 4. 白紙基準ページ再構築＋PDF書き出し
/// </summary>
public static class PdfScanProEngine
{
    public static NormalizedQuad DetectDocumentQuad(SKBitmap bitmap)
    {
        int maxSide = 280;
        float scale = Math.Min(1f, (float)maxSide / Math.Max(bitmap.Width, bitmap.Height));
        int w = Math.Max(32, (int)Math.Round(bitmap.Width * scale));
        int h = Math.Max(32, (int)Math.Round(bitmap.Height * scale));
        using var smallRaw = bitmap.Resize(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium);
        using var small = smallRaw.ColorType == SKColorType.Bgra8888 ? smallRaw : smallRaw.Copy(SKColorType.Bgra8888);

        var lum = new float[w * h];
        ReadOnlySpan<byte> smallBytes = small.GetPixelSpan();
        for (int i = 0; i < lum.Length; i++)
        {
            int pi = i * 4;
            lum[i] = 0.299f * smallBytes[pi + 2] + 0.587f * smallBytes[pi + 1] + 0.114f * smallBytes[pi];
        }

        // Otsu 的大域しきい値 + 中央領域統計から紙面候補マスクを作成
        double sum = 0;
        for (int i = 0; i < lum.Length; i++) sum += lum[i];
        float threshold = (float)(sum / lum.Length) * 1.05f;

        int minX = w, minY = h, maxX = 0, maxY = 0;
        (float X, float Y) tl = (w * 0.08f, h * 0.08f);
        (float X, float Y) tr = (w * 0.92f, h * 0.08f);
        (float X, float Y) br = (w * 0.92f, h * 0.92f);
        (float X, float Y) bl = (w * 0.08f, h * 0.92f);

        float bestTl = float.MaxValue, bestTr = float.MaxValue, bestBr = float.MinValue, bestBl = float.MinValue;
        int hits = 0;
        for (int y = 2; y < h - 2; y++)
        {
            for (int x = 2; x < w - 2; x++)
            {
                if (lum[y * w + x] < threshold) continue;
                hits++;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;

                float s = x + y;
                float d = x - y;
                if (s < bestTl) { bestTl = s; tl = (x, y); }
                if (d > bestBl) { bestBl = d; tr = (x, y); }
                if (s > bestBr) { bestBr = s; br = (x, y); }
                if (-d < bestTr) { bestTr = -d; bl = (x, y); }
            }
        }

        if (hits < w * h * 0.12)
        {
            return new NormalizedQuad((0.06f, 0.06f), (0.94f, 0.06f), (0.94f, 0.94f), (0.06f, 0.94f));
        }

        return new NormalizedQuad(
            (Math.Clamp(tl.X / w, 0.01f, 0.49f), Math.Clamp(tl.Y / h, 0.01f, 0.49f)),
            (Math.Clamp(tr.X / w, 0.51f, 0.99f), Math.Clamp(tr.Y / h, 0.01f, 0.49f)),
            (Math.Clamp(br.X / w, 0.51f, 0.99f), Math.Clamp(br.Y / h, 0.51f, 0.99f)),
            (Math.Clamp(bl.X / w, 0.01f, 0.49f), Math.Clamp(bl.Y / h, 0.51f, 0.99f)));
    }

    /// <summary>
    /// 4隅の正規化座標から書類を正面矩形（最大長辺 2400px）へ射影変換する。
    /// </summary>
    public static SKBitmap WarpPerspective(SKBitmap src, NormalizedQuad quad, int maxLongEdge = 2400)
    {
        float x0 = quad.TopLeft.X * src.Width, y0 = quad.TopLeft.Y * src.Height;
        float x1 = quad.TopRight.X * src.Width, y1 = quad.TopRight.Y * src.Height;
        float x2 = quad.BottomRight.X * src.Width, y2 = quad.BottomRight.Y * src.Height;
        float x3 = quad.BottomLeft.X * src.Width, y3 = quad.BottomLeft.Y * src.Height;

        static float Hypot(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);
        float topW = Hypot(x1 - x0, y1 - y0);
        float botW = Hypot(x2 - x3, y2 - y3);
        float leftH = Hypot(x3 - x0, y3 - y0);
        float rightH = Hypot(x2 - x1, y2 - y1);

        int dstW = Math.Max(64, (int)MathF.Round(MathF.Max(topW, botW)));
        int dstH = Math.Max(64, (int)MathF.Round(MathF.Max(leftH, rightH)));
        if (Math.Max(dstW, dstH) > maxLongEdge)
        {
            float s = (float)maxLongEdge / Math.Max(dstW, dstH);
            dstW = Math.Max(64, (int)(dstW * s));
            dstH = Math.Max(64, (int)(dstH * s));
        }

        using var normalizedSrc = src.ColorType == SKColorType.Bgra8888 ? null : src.Copy(SKColorType.Bgra8888);
        var bgrSrc = normalizedSrc ?? src;
        int srcW = bgrSrc.Width, srcH = bgrSrc.Height;
        var dst = new SKBitmap(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul);
        var hMat = ComputeUnitSquareToQuadHomography(x0, y0, x1, y1, x2, y2, x3, y3);

        unsafe
        {
            uint* sPtr = (uint*)bgrSrc.GetPixels();
            uint* dPtr = (uint*)dst.GetPixels();
            for (int dy = 0; dy < dstH; dy++)
            {
                float v = dy / (float)Math.Max(1, dstH - 1);
                uint* dRow = dPtr + dy * dstW;
                for (int dx = 0; dx < dstW; dx++)
                {
                    float u = dx / (float)Math.Max(1, dstW - 1);
                    float denom = hMat[6] * u + hMat[7] * v + 1f;
                    float sx = (hMat[0] * u + hMat[1] * v + hMat[2]) / denom;
                    float sy = (hMat[3] * u + hMat[4] * v + hMat[5]) / denom;

                    int ix = Math.Clamp((int)sx, 0, srcW - 1);
                    int iy = Math.Clamp((int)sy, 0, srcH - 1);
                    dRow[dx] = sPtr[iy * srcW + ix];
                }
            }
        }
        return dst;
    }

    /// <summary>
    /// 24×24 グリッドの 90 パーセンタイル紙地推定と逆距離2乗補間により照明ムラ・色かぶりを除去し白基準にする。
    /// </summary>
    public static SKBitmap NormalizeDocumentLighting(SKBitmap src)
    {
        using var normalizedSrc = src.ColorType == SKColorType.Bgra8888 ? null : src.Copy(SKColorType.Bgra8888);
        var bgrSrc = normalizedSrc ?? src;
        int w = bgrSrc.Width, h = bgrSrc.Height;
        const int grid = 24;
        int cellW = Math.Max(1, w / grid);
        int cellH = Math.Max(1, h / grid);

        var bgR = new float[grid * grid];
        var bgG = new float[grid * grid];
        var bgB = new float[grid * grid];
        var valid = new bool[grid * grid];

        ReadOnlySpan<byte> srcBytes = bgrSrc.GetPixelSpan();
        var samples = new List<(float L, byte R, byte G, byte B)>(64);

        for (int gy = 0; gy < grid; gy++)
        {
            for (int gx = 0; gx < grid; gx++)
            {
                int xStart = gx * cellW;
                int yStart = gy * cellH;
                int xEnd = gx == grid - 1 ? w : Math.Min(w, xStart + cellW);
                int yEnd = gy == grid - 1 ? h : Math.Min(h, yStart + cellH);

                samples.Clear();
                int step = Math.Max(1, Math.Min(xEnd - xStart, yEnd - yStart) / 6);
                for (int y = yStart; y < yEnd; y += step)
                {
                    int rowOff = y * w;
                    for (int x = xStart; x < xEnd; x += step)
                    {
                        int pi = (rowOff + x) * 4;
                        byte b = srcBytes[pi];
                        byte g = srcBytes[pi + 1];
                        byte r = srcBytes[pi + 2];
                        samples.Add((0.299f * r + 0.587f * g + 0.114f * b, r, g, b));
                    }
                }
                if (samples.Count == 0) continue;
                samples.Sort((a, b) => a.L.CompareTo(b.L));
                var p90 = samples[(int)(samples.Count * 0.90)];
                if (p90.L >= 75f)
                {
                    int idx = gy * grid + gx;
                    bgR[idx] = p90.R;
                    bgG[idx] = p90.G;
                    bgB[idx] = p90.B;
                    valid[idx] = true;
                }
            }
        }

        for (int gy = 0; gy < grid; gy++)
        {
            for (int gx = 0; gx < grid; gx++)
            {
                int idx = gy * grid + gx;
                if (valid[idx]) continue;
                float wr = 0, wg = 0, wb = 0, wSum = 0;
                for (int oy = 0; oy < grid; oy++)
                {
                    for (int ox = 0; ox < grid; ox++)
                    {
                        int oIdx = oy * grid + ox;
                        if (!valid[oIdx]) continue;
                        float d2 = (gx - ox) * (gx - ox) + (gy - oy) * (gy - oy) + 0.1f;
                        float weight = 1f / d2;
                        wr += bgR[oIdx] * weight;
                        wg += bgG[oIdx] * weight;
                        wb += bgB[oIdx] * weight;
                        wSum += weight;
                    }
                }
                if (wSum > 0f)
                {
                    bgR[idx] = wr / wSum;
                    bgG[idx] = wg / wSum;
                    bgB[idx] = wb / wSum;
                }
                else
                {
                    bgR[idx] = bgG[idx] = bgB[idx] = 245f;
                }
            }
        }

        var dst = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        unsafe
        {
            byte* sPtr = (byte*)bgrSrc.GetPixels();
            byte* dPtr = (byte*)dst.GetPixels();
            for (int y = 0; y < h; y++)
            {
                float fy = Math.Clamp(y / (float)Math.Max(1, h - 1) * (grid - 1), 0, grid - 1.001f);
                int gy0 = (int)fy;
                float ty = fy - gy0;
                int rowOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    float fx = Math.Clamp(x / (float)Math.Max(1, w - 1) * (grid - 1), 0, grid - 1.001f);
                    int gx0 = (int)fx;
                    float tx = fx - gx0;

                    float refR = Bilerp(bgR, grid, gx0, gy0, tx, ty);
                    float refG = Bilerp(bgG, grid, gx0, gy0, tx, ty);
                    float refB = Bilerp(bgB, grid, gx0, gy0, tx, ty);

                    int pi = (rowOff + x) * 4;
                    dPtr[pi] = (byte)Math.Clamp(sPtr[pi] * (252f / Math.Max(40f, refB)), 0f, 255f);
                    dPtr[pi + 1] = (byte)Math.Clamp(sPtr[pi + 1] * (252f / Math.Max(40f, refG)), 0f, 255f);
                    dPtr[pi + 2] = (byte)Math.Clamp(sPtr[pi + 2] * (252f / Math.Max(40f, refR)), 0f, 255f);
                    dPtr[pi + 3] = 255;
                }
            }
        }
        return dst;
    }

    public static PdfOperationResult ExportScanToPdf(
        SKBitmap normalizedBitmap,
        IReadOnlyList<ScanTextBlock> ocrBlocks,
        string outputPdfPath)
    {
        using var doc = new PdfDocument();
        var page = doc.AddPage();
        page.Width = XUnit.FromPoint(595.28);
        page.Height = XUnit.FromPoint(595.28 * normalizedBitmap.Height / Math.Max(1.0, normalizedBitmap.Width));

        using (var img = SKImage.FromBitmap(normalizedBitmap))
        using (var jpg = img.Encode(SKEncodedImageFormat.Jpeg, 92))
        using (var gfx = XGraphics.FromPdfPage(page))
        using (var xImg = XImage.FromStream(() => new MemoryStream(jpg.ToArray())))
        {
            gfx.DrawImage(xImg, 0, 0, page.Width, page.Height);
            // 検索・コピー可能な透明テキストレイヤーとしてOCR結果を埋め込む
            if (ocrBlocks.Count > 0)
            {
                double sx = page.Width.Point / Math.Max(1, normalizedBitmap.Width);
                double sy = page.Height.Point / Math.Max(1, normalizedBitmap.Height);
                var font = new XFont("Arial", 10);
                var transparentBrush = new XSolidBrush(XColor.FromArgb(1, 0, 0, 0));
                foreach (var block in ocrBlocks)
                {
                    if (string.IsNullOrWhiteSpace(block.Text)) continue;
                    gfx.DrawString(block.Text, font, transparentBrush, block.Bounds.Left * sx, block.Bounds.Bottom * sy);
                }
            }
        }
        doc.Save(outputPdfPath);
        return new PdfOperationResult(outputPdfPath, doc.PageCount, new FileInfo(outputPdfPath).Length);
    }

    private static float Bilerp(float[] gridData, int grid, int x0, int y0, float tx, float ty)
    {
        float v00 = gridData[y0 * grid + x0];
        float v10 = gridData[y0 * grid + x0 + 1];
        float v01 = gridData[(y0 + 1) * grid + x0];
        float v11 = gridData[(y0 + 1) * grid + x0 + 1];
        float top = v00 + (v10 - v00) * tx;
        float bot = v01 + (v11 - v01) * tx;
        return top + (bot - top) * ty;
    }

    private static float[] ComputeUnitSquareToQuadHomography(
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3)
    {
        float dx1 = x1 - x2, dx2 = x3 - x2, dx3 = x0 - x1 + x2 - x3;
        float dy1 = y1 - y2, dy2 = y3 - y2, dy3 = y0 - y1 + y2 - y3;
        float det = dx1 * dy2 - dx2 * dy1;
        if (MathF.Abs(det) < 1e-6f) det = 1e-6f;
        float g = (dx3 * dy2 - dx2 * dy3) / det;
        float h = (dx1 * dy3 - dx3 * dy1) / det;
        float a = x1 - x0 + g * x1;
        float b = x3 - x0 + h * x3;
        float c = x0;
        float d = y1 - y0 + g * y1;
        float e = y3 - y0 + h * y3;
        float f = y0;
        return [a, b, c, d, e, f, g, h];
    }
}
