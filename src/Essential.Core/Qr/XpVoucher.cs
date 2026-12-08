using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Essential.Core.Qr;

/// <summary>
/// オフライン配布用 RSA-3072 署名付き XP バウチャーの検証を行う。
/// QR 文字列内の公開鍵やアルゴリズムは一切信用せず、同梱公開鍵のみで検証する。
/// </summary>
public static partial class XpVoucher
{
    public const string Prefix = "essential-xp:";

    /// <summary>
    /// 検証済み XP 付与情報。
    /// </summary>
    public sealed record Grant(string Id, int Points, long IssuedAt, long ExpiresAt);

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex Base64UrlPattern();

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$")]
    private static partial Regex UuidV4Pattern();

    [GeneratedRegex("^[1-9][0-9]{0,11}$")]
    private static partial Regex PositiveNumberPattern();

    /// <summary>
    /// Base64URL エンコード文字列を厳格にデコードし、正規エンコード一致も検査する。
    /// </summary>
    internal static byte[] DecodeStrictBase64Url(string part, string errorMessage)
    {
        if (string.IsNullOrEmpty(part) || !Base64UrlPattern().IsMatch(part))
        {
            throw new ArgumentException(errorMessage);
        }
        var padded = part.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
            case 1: throw new ArgumentException(errorMessage);
        }
        var bytes = Convert.FromBase64String(padded);
        var reEncoded = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        if (!string.Equals(reEncoded, part, StringComparison.Ordinal))
        {
            throw new ArgumentException(errorMessage);
        }
        return bytes;
    }

    /// <summary>
    /// モジュラス（Base64）と Exponent 65537 から RSA 公開鍵を構築する。
    /// </summary>
    internal static RSA CreatePublicRsaFromModulus(string modulusBase64)
    {
        var raw = Convert.FromBase64String(modulusBase64.Trim());
        // BigInteger 互換の符号付き先頭 0x00 を除き、384バイト (3072bit) に正規化する
        var unsigned = raw.Length > 384 && raw[0] == 0x00 ? raw[1..] : raw;
        var parameters = new RSAParameters
        {
            Modulus = unsigned,
            Exponent = new byte[] { 0x01, 0x00, 0x01 } // 65537
        };
        var rsa = RSA.Create();
        rsa.ImportParameters(parameters);
        return rsa;
    }

    /// <summary>
    /// XP 配布 QR 文字列の署名と有効範囲・期限を検証して付与内容を返す。
    /// </summary>
    public static Grant Verify(string value, string modulusBase64, long? nowSeconds = null)
    {
        var now = nowSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (string.IsNullOrEmpty(value) || value.Length > 2048 || !value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("XP配布QRの形式が違います");
        }

        var parts = value[Prefix.Length..].Split('.');
        if (parts.Length != 2)
        {
            throw new ArgumentException("XP配布QRの形式が違います");
        }

        var payload = DecodeStrictBase64Url(parts[0], "XP配布QRの形式が違います");
        var signature = DecodeStrictBase64Url(parts[1], "XP配布QRの形式が違います");

        using var rsa = CreatePublicRsaFromModulus(modulusBase64);
        if (signature.Length != 384 || !rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            throw new ArgumentException("署名が無効です。正規の配布QRではありません");
        }

        foreach (var b in payload)
        {
            if (b < 32 || b > 126)
            {
                throw new ArgumentException("XP配布QRの内容が不正です");
            }
        }

        var fields = Encoding.ASCII.GetString(payload).Split('|');
        if (fields.Length != 6 || fields[0] != "1" || fields[1] != "jp.essential.app")
        {
            throw new ArgumentException("Essential用の配布QRではありません");
        }
        if (!UuidV4Pattern().IsMatch(fields[2]))
        {
            throw new ArgumentException("配布IDが不正です");
        }
        if (!fields.Skip(3).All(f => PositiveNumberPattern().IsMatch(f)))
        {
            throw new ArgumentException("配布値が不正です");
        }

        if (!int.TryParse(fields[3], out var points))
        {
            throw new ArgumentException("XPが不正です");
        }
        var issued = long.Parse(fields[4]);
        var expires = long.Parse(fields[5]);

        if (points < 1 || points > 1_000_000 || issued >= expires || expires - issued > 366L * 86400)
        {
            throw new ArgumentException("配布範囲が不正です");
        }
        if (now < issued - 300 || now >= expires)
        {
            throw new ArgumentException("有効期限切れ、または端末の日時が正しくありません");
        }

        return new Grant(fields[2], points, issued, expires);
    }
}
