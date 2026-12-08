using System.Text.Json;
using Essential.Core.Storage;

namespace Essential.Core.Features.Subscriptions;

/// <summary>
/// サブスクリプション契約データ（実契約の変更は行わず端末内記録と月額集計を行う）。
/// </summary>
public sealed record Subscription(string Id, string Name, long Yen, int BillingDay, DateOnly StartDate)
{
    /// <summary>
    /// 31日などが存在しない月は月末を決済日として返す。開始日前は null。
    /// </summary>
    public DateOnly? PaymentInMonth(int year, int month)
    {
        int days = DateTime.DaysInMonth(year, month);
        var date = new DateOnly(year, month, Math.Clamp(BillingDay, 1, days));
        return date < StartDate ? null : date;
    }

    public static string FormatYen(long yen) => $"¥{yen:N0}";
}

/// <summary>
/// サブスクリプション一覧の永続化ストア。
/// </summary>
public sealed class SubscriptionStore
{
    private readonly EssentialPreferenceStore _preferences;

    public SubscriptionStore(string? dataRoot = null)
    {
        _preferences = EssentialPreferenceStore.Open("subscriptions", dataRoot);
    }

    public List<Subscription> Load()
    {
        var raw = _preferences.GetString("entries", "[]") ?? "[]";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var list = new List<Subscription>();
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                list.Add(new Subscription(
                    elem.GetProperty("id").GetString() ?? Guid.NewGuid().ToString(),
                    elem.GetProperty("name").GetString() ?? "",
                    elem.GetProperty("yen").GetInt64(),
                    elem.GetProperty("day").GetInt32(),
                    DateOnly.Parse(elem.GetProperty("start").GetString()!)));
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    public void Save(IEnumerable<Subscription> entries)
    {
        var payload = entries.Select(e => new
        {
            id = e.Id,
            name = e.Name,
            yen = e.Yen,
            day = e.BillingDay,
            start = e.StartDate.ToString("yyyy-MM-dd")
        });
        _preferences.SetString("entries", JsonSerializer.Serialize(payload));
    }

    public long CalculateMonthTotalYen(int year, int month) =>
        Load().Where(s => s.PaymentInMonth(year, month) is not null).Sum(s => s.Yen);
}
