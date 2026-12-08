using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Essential.Core.Qr;

/// <summary>
/// 期間限定アプリデザイン配布専用の RSA-3072 署名バウチャー検証。
/// XP 配布とは別の公開鍵を使い、取り違えや改ざんを拒否する。
/// </summary>
public static partial class DesignVoucher
{
    public const string Prefix = "essential-design:";

    /// <summary>
    /// 検証済みデザイン利用権情報。
    /// </summary>
    public sealed record Grant(string Id, string DesignId, long IssuedAt, long StartsAt, long EndsAt);

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$")]
    private static partial Regex UuidV4Pattern();

    [GeneratedRegex("^[1-9][0-9]{0,11}$")]
    private static partial Regex PositiveNumberPattern();

    /// <summary>
    /// デザイン配布 QR 文字列の署名・対象デザインID・期間を検証する。
    /// </summary>
    public static Grant Verify(string value, string modulusBase64, IReadOnlySet<string> supportedDesignIds, long? nowSeconds = null)
    {
        var now = nowSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (string.IsNullOrEmpty(value) || value.Length > 2048 || !value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("アプリデザイン配布QRの形式が違います");
        }

        var parts = value[Prefix.Length..].Split('.');
        if (parts.Length != 2)
        {
            throw new ArgumentException("配布QRの形式が違います");
        }

        var payload = XpVoucher.DecodeStrictBase64Url(parts[0], "配布QRの形式が違います");
        var signature = XpVoucher.DecodeStrictBase64Url(parts[1], "配布QRの形式が違います");

        using var rsa = XpVoucher.CreatePublicRsaFromModulus(modulusBase64);
        if (signature.Length != 384 || !rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            throw new ArgumentException("署名が無効です。正規のデザイン配布QRではありません");
        }

        foreach (var b in payload)
        {
            if (b < 32 || b > 126)
            {
                throw new ArgumentException("配布QRの内容が不正です");
            }
        }

        var fields = Encoding.ASCII.GetString(payload).Split('|');
        if (fields.Length != 8 || fields[0] != "1" || fields[1] != "jp.essential.app" || fields[2] != "app-design")
        {
            throw new ArgumentException("Essentialのデザイン配布QRではありません");
        }
        if (!UuidV4Pattern().IsMatch(fields[3]))
        {
            throw new ArgumentException("配布IDが不正です");
        }
        if (!supportedDesignIds.Contains(fields[4]))
        {
            throw new ArgumentException("このアプリでは対応していないデザインです");
        }
        if (!fields.Skip(5).All(f => PositiveNumberPattern().IsMatch(f)))
        {
            throw new ArgumentException("有効期間が不正です");
        }

        var issued = long.Parse(fields[5]);
        var start = long.Parse(fields[6]);
        var end = long.Parse(fields[7]);

        if (start >= end || end - start > 366L * 86400 || issued >= end)
        {
            throw new ArgumentException("利用期間は366日以内で指定してください");
        }
        if (now < issued - 300 || now >= end)
        {
            throw new ArgumentException("期限切れ、または端末の日時が正しくありません");
        }

        return new Grant(fields[3], fields[4], issued, start, end);
    }
}
