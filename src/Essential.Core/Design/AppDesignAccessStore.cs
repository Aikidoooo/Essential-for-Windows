using System.Text.Json;
using Essential.Core.Appearance;
using Essential.Core.Qr;
using Essential.Core.Storage;

namespace Essential.Core.Design;

/// <summary>
/// RSA 署名付きデザイン利用権およびアップデート体験期間を永続管理する。
/// 端末時刻の巻き戻しによる延命を防ぐため、確認済みの最新時刻 (last_seen) を単調増加で保持する。
/// </summary>
public sealed class AppDesignAccessStore
{
    private static readonly object SyncLock = new();
    private readonly EssentialPreferenceStore _preferences;
    private readonly EssentialPreferenceStore _progressPreferences;
    private readonly string? _modulusOverride;

    public AppDesignAccessStore(string? dataRoot = null, string? modulusOverride = null)
    {
        _preferences = EssentialPreferenceStore.Open("app_design_access", dataRoot);
        _progressPreferences = EssentialPreferenceStore.Open("app_progress", dataRoot);
        _modulusOverride = modulusOverride;
    }

    public AppDesignAccessStore(EssentialPreferenceStore accessPrefs, EssentialPreferenceStore progressPrefs, string? modulusOverride = null)
    {
        _preferences = accessPrefs;
        _progressPreferences = progressPrefs;
        _modulusOverride = modulusOverride;
    }

    public long EffectiveNow(long? nowSeconds = null)
    {
        long current = nowSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Math.Max(current, _preferences.GetLong("last_seen", 0L));
    }

    public long? UpdateTrialUntil(long? nowSeconds = null)
    {
        long current = EffectiveNow(nowSeconds);
        long start = _progressPreferences.GetLong("design_update_trial_start_v30", 0L);
        long end = _progressPreferences.GetLong("design_update_trial_end_v30", 0L);
        return start > 0 && current >= start && current < end ? end : null;
    }

    public long? ActiveUntil(string designId, long? nowSeconds = null)
    {
        long current = EffectiveNow(nowSeconds);
        long? qrEnd = LoadGrants()
            .Where(g => g.DesignId == designId && current >= g.StartsAt && current < g.EndsAt)
            .Select(g => (long?)g.EndsAt)
            .Max();

        long? trialEnd = AppThemeCatalog.Options.Any(o => o.Id == designId)
            ? UpdateTrialUntil(nowSeconds)
            : null;

        if (qrEnd is null) return trialEnd;
        if (trialEnd is null) return qrEnd;
        return Math.Max(qrEnd.Value, trialEnd.Value);
    }

    public long? UpcomingStart(string designId, long? nowSeconds = null)
    {
        long current = EffectiveNow(nowSeconds);
        return LoadGrants()
            .Where(g => g.DesignId == designId && g.StartsAt > current)
            .Select(g => (long?)g.StartsAt)
            .Min();
    }

    public bool Redeem(string value, string? publicKeyModulus = null, long? nowSeconds = null)
    {
        lock (SyncLock)
        {
            long current = EffectiveNow(nowSeconds);
            string modulus = _modulusOverride ?? publicKeyModulus ?? throw new InvalidOperationException("デザイン公開鍵が指定されていません");
            var grant = DesignVoucher.Verify(value, modulus, AppThemeCatalog.SupportedDesignIds, current);
            var ids = _preferences.GetStringSet("received_ids");
            if (ids.Contains(grant.Id)) return false;
            if (ids.Count >= 100_000) throw new InvalidOperationException("利用権の保存上限に達しました");

            var retained = LoadGrants().Where(g => g.EndsAt > current).ToList();
            if (retained.Count >= 1000) throw new InvalidOperationException("同時に保存できる利用権の上限に達しました");

            retained.Add(grant);
            ids.Add(grant.Id);

            _preferences.Edit(e => e
                .PutString("grants", EncodeGrants(retained))
                .PutStringSet("received_ids", ids)
                .PutLong("last_seen", current));
            return true;
        }
    }

    public void Refresh(long? nowSeconds = null)
    {
        lock (SyncLock)
        {
            long current = EffectiveNow(nowSeconds);
            var retained = LoadGrants().Where(g => g.EndsAt > current).ToList();
            _preferences.Edit(e => e
                .PutString("grants", EncodeGrants(retained))
                .PutLong("last_seen", current));
        }
    }

    private List<DesignVoucher.Grant> LoadGrants()
    {
        var raw = _preferences.GetString("grants", "[]") ?? "[]";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var list = new List<DesignVoucher.Grant>();
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                list.Add(new DesignVoucher.Grant(
                    elem.GetProperty("id").GetString() ?? "",
                    elem.GetProperty("design").GetString() ?? "",
                    elem.GetProperty("issued").GetInt64(),
                    elem.GetProperty("start").GetInt64(),
                    elem.GetProperty("end").GetInt64()));
            }
            return list;
        }
        catch
        {
            return new List<DesignVoucher.Grant>();
        }
    }

    private static string EncodeGrants(IEnumerable<DesignVoucher.Grant> items)
    {
        var payload = items.Select(g => new
        {
            id = g.Id,
            design = g.DesignId,
            issued = g.IssuedAt,
            start = g.StartsAt,
            end = g.EndsAt
        });
        return JsonSerializer.Serialize(payload);
    }
}
