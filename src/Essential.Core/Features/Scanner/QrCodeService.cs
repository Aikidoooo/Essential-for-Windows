using SkiaSharp;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.SkiaSharp;

namespace Essential.Core.Features.Scanner;

/// <summary>
/// QR コードの生成・画像デコードおよび Google 翻訳チャンク処理を提供する。
/// </summary>
public static class QrCodeService
{
    /// <summary>
    /// 文字列から QR コードの SKBitmap を生成する。
    /// </summary>
    public static SKBitmap GenerateQrBitmap(string content, int size = 512, uint foregroundArgb = 0xFF121620u, uint backgroundArgb = 0xFFFFFFFFu)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new ArgumentException("QRコードの内容を入力してください");
        }
        var writer = new BarcodeWriter
        {
            Format = BarcodeFormat.QR_CODE,
            Options = new QrCodeEncodingOptions
            {
                Width = size,
                Height = size,
                Margin = 2,
                CharacterSet = "UTF-8",
            }
        };
        var matrix = writer.Encode(content);
        int w = matrix.Width;
        int h = matrix.Height;
        var bitmap = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        unsafe
        {
            uint* ptr = (uint*)bitmap.GetPixels();
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    ptr[row + x] = matrix[x, y] ? foregroundArgb : backgroundArgb;
                }
            }
        }
        return bitmap;
    }

    /// <summary>
    /// SKBitmap から QR コード文字列を読み取る。
    /// </summary>
    public static string? DecodeQrFromBitmap(SKBitmap bitmap)
    {
        var reader = new BarcodeReader
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                TryHarder = true,
                PossibleFormats = [BarcodeFormat.QR_CODE]
            }
        };
        var result = reader.Decode(bitmap);
        return result?.Text;
    }

    /// <summary>
    /// 画像ファイルから QR コードを読み取る。
    /// </summary>
    public static string? DecodeQrFromFile(string filePath)
    {
        if (!File.Exists(filePath)) return null;
        using var bitmap = SKBitmap.Decode(filePath);
        return bitmap is null ? null : DecodeQrFromBitmap(bitmap);
    }
}

/// <summary>
/// 文字スキャン翻訳用の長文分割・Google 翻訳 URL 生成ヘルパー。
/// </summary>
public static class ScanTranslationHelper
{
    public static IReadOnlyList<string> SplitTranslationChunks(string text, int maxLength = 1500)
    {
        if (maxLength < 2) throw new ArgumentOutOfRangeException(nameof(maxLength));
        if (string.IsNullOrEmpty(text)) return [];

        var chunks = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int end = Math.Min(start + maxLength, text.Length);
            if (end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
            {
                end--;
            }
            if (end < text.Length)
            {
                int line = text.LastIndexOf('\n', end - 1);
                if (line >= start + maxLength / 2) end = line + 1;
            }
            chunks.Add(text[start..end]);
            start = end;
        }
        return chunks;
    }

    public static string BuildGoogleTranslateUrl(string text)
    {
        var encoded = Uri.EscapeDataString(text ?? "");
        return $"https://translate.google.com/?sl=auto&tl=ja&hl=ja&text={encoded}&op=translate";
    }
}
