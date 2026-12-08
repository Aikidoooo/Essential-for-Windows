using Essential.Core.Features.Subscriptions;
using Essential.Core.Storage;

namespace Essential.App.Navigation;

/// <summary>
/// Essential 全11機能のルート識別子。
/// </summary>
public enum FeatureRoute
{
    Downloader,
    Scanner,
    Schedule,
    Files,
    MiniGame,
    Routine,
    Mannaka,
    Subscriptions,
    Tuning,
    QrCreate,
    LovePdf,
    Gzip
}

public sealed record FeatureMetadata(
    FeatureRoute Route,
    string RequestId,
    string Title,
    string Subtitle,
    string Glyph,
    uint AccentArgb);

/// <summary>
/// 全11機能のメタデータ・アクセントカラー・ホーム画面並び替え設定を管理する。
/// </summary>
public static class FeatureCatalog
{
    private static readonly FeatureMetadata[] BaseItems =
    [
        new(FeatureRoute.Downloader, "downloader", "ダウンローダー", "動画(60fps)・音声・画像・GIFを保存", "\uE896", 0xFFFF7A2Fu),
        new(FeatureRoute.Scanner, "scanner", "スキャナー", "QR・文字読み取りと翻訳", "\uED14", 0xFF8CD938u),
        new(FeatureRoute.Files, "files", "ファイル参照", "変換・6ステム分離・超解像", "\uE8B7", 0xFFFF5A5Fu),
        new(FeatureRoute.MiniGame, "mini_game", "ミニゲーム", "どすこい・マインスイーパーとXP", "\uE7FC", 0xFF9C6BFFu),
        new(FeatureRoute.LovePdf, "love_pdf", "L❤VE PDF", "PDF結合・変換・Scan Pro", "\uEA90", 0xFFE53935u),
        new(FeatureRoute.QrCreate, "qr_create", "QR Create", "QRコード作成とPNG出力", "\uED14", 0xFF8CD938u),
        new(FeatureRoute.Tuning, "tuning", "チューニング", "楽器音程 YIN 解析", "\uEC4F", 0xFFB09AF5u),
        new(FeatureRoute.Mannaka, "mannaka", "まんなか！", "集合駅候補と周辺スポット計画", "\uE707", 0xFFFF90B5u),
        new(FeatureRoute.Routine, "routine", "日課", "タスク・繰り返しとXP", "\uE73E", 0xFF27B99Au),
        new(FeatureRoute.Subscriptions, "subscriptions", "サブスク管理", "月額と決済日を管理", "\uE787", 0xFF69C9B0u),
        new(FeatureRoute.Schedule, "schedule", "行程表", "PDF・文章・PNGへ出力", "\uE8FD", 0xFFFFC107u),
        new(FeatureRoute.Gzip, "gzip", "オリジナル Gzip", "GPU協調・超高速圧縮と展開", "\uE7B8", 0xFF0099BCu),
    ];

    private static string? _cachedOrderRaw;
    private static IReadOnlyList<FeatureMetadata>? _cachedDefaultOrdered;

    public static IReadOnlyList<FeatureMetadata> BuildOrdered(string? subscriptionSummary = null)
    {
        var orderRaw = EssentialPreferenceStore.Open("appearance").GetString("home_widget_order", "") ?? "";
        if (subscriptionSummary is null &&
            _cachedDefaultOrdered is not null &&
            string.Equals(_cachedOrderRaw, orderRaw, StringComparison.Ordinal))
        {
            return _cachedDefaultOrdered;
        }

        var items = BaseItems
            .Select(item => item.Route == FeatureRoute.Subscriptions && subscriptionSummary is not null
                ? item with { Subtitle = subscriptionSummary }
                : item)
            .ToList();

        var order = orderRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        IReadOnlyList<FeatureMetadata> ordered = order.Count == 0
            ? items
            : items.OrderBy(i =>
            {
                int idx = order.IndexOf(i.RequestId);
                return idx >= 0 ? idx : int.MaxValue;
            }).ToList();

        if (subscriptionSummary is null)
        {
            _cachedOrderRaw = orderRaw;
            _cachedDefaultOrdered = ordered;
        }
        return ordered;
    }

    public static void SaveOrder(IEnumerable<FeatureRoute> orderedRoutes)
    {
        var ids = orderedRoutes.Select(r => BaseItems.First(x => x.Route == r).RequestId);
        var joined = string.Join(",", ids);
        _cachedOrderRaw = null;
        _cachedDefaultOrdered = null;
        EssentialPreferenceStore.Open("appearance").SetString("home_widget_order", joined);
    }

    public static string BuildSubscriptionSummary()
    {
        var subs = new SubscriptionStore().Load();
        if (subs.Count == 0) return "月額と決済日をカレンダーで確認";
        var now = DateTime.Now;
        long total = subs.Where(s => s.PaymentInMonth(now.Year, now.Month) is not null).Sum(s => s.Yen);
        return $"{Subscription.FormatYen(total)}／月 · {subs.Count}件";
    }
}
