using System.Text.Json;
using Essential.Core.Appearance;
using Essential.Core.Design;
using Essential.Core.Qr;
using Essential.Core.Storage;
using SkiaSharp;

namespace Essential.Core.Profile;

/// <summary>
/// アプリ全体で共有するレベル情報。
/// </summary>
public sealed record AppLevel(int Level, int PointsInLevel, int PointsForNextLevel, float Progress);

/// <summary>
/// アプリレベル達成時に解放される報酬定義。
/// </summary>
public sealed record AppReward(int Level, string Title, string Description);

/// <summary>
/// 条件達成時のお知らせと既読状態。
/// </summary>
public sealed record RewardNotice(AppReward Reward, bool Read);

/// <summary>
/// 報酬と XP 配布の共通お知らせデータ。
/// </summary>
public sealed record AppNotice(
    string Id,
    string Title,
    string Detail,
    bool Read,
    int? RewardLevel = null,
    int? Xp = null,
    long CreatedAt = 0
);

/// <summary>
/// レベル計算・XP 付与・報酬管理を担うコア進捗ロジック。
/// </summary>
public static class AppLevelCalculator
{
    public const int MaxAppLevel = 60;

    public static IReadOnlyList<AppReward> Rewards { get; } =
    [
        new(16, "Anemo Essential", "アネモカラーの背景"),
        new(20, "Geo Essential", "ジオカラーの背景"),
        new(25, "Electro Essential", "エレクトロカラーの背景"),
        new(30, "Dendro Essential", "デンドロカラーの背景"),
        new(35, "Hydro Essential", "ハイドロカラーの背景"),
        new(40, "Pyro Essential", "パイロカラーの背景"),
        new(50, "Lunar Essential", "月夜と青空の背景"),
        new(55, "Cryo Essential", "クライオカラーの背景"),
        new(60, "Ruler of Death", "死の執政の背景"),
    ];

    /// <summary>
    /// マインスイーパーのクリア盤面に応じたアプリ XP を返す。
    /// </summary>
    public static int MinesweeperXp(int columns, int rows) => (columns, rows) switch
    {
        (8, 8) => 35,
        (9, 9) => 42,
        (12, 12) => 50,
        (12, 24) or (24, 12) => 100,
        _ => 0,
    };

    /// <summary>
    /// 指定レベルから次レベルへ進むための必要 XP を算出する。最大レベルでは 0 を返す。
    /// </summary>
    public static int RequiredAppXp(int level)
    {
        if (level < 1 || level >= MaxAppLevel) return 0;
        double raw;
        if (level < 16) raw = 375 + 118 * (level - 1);
        else if (level < 40) raw = 2375 + 290 * (level - 16);
        else if (level < 50) raw = 10550 + 960 * (level - 40);
        else if (level < 55) raw = 26400 + 2400 * (level - 50);
        else
        {
            int offset = level - 55;
            raw = 232350 + 26490 * offset + 110 * offset * offset;
        }
        return (int)Math.Round(raw / 15.0, MidpointRounding.AwayFromZero) * 2;
    }

    public static int MaxAppLevelMinXp { get; } = Enumerable.Range(1, MaxAppLevel - 1).Sum(RequiredAppXp);

    /// <summary>
    /// 累計 XP から現在レベルおよび進捗率を算出する。
    /// </summary>
    public static AppLevel CalculateAppLevel(int totalXp)
    {
        int level = 1;
        int remaining = Math.Max(0, totalXp);
        while (level < MaxAppLevel)
        {
            int required = RequiredAppXp(level);
            if (remaining < required)
            {
                return new AppLevel(level, remaining, required, Math.Clamp((float)remaining / required, 0f, 1f));
            }
            remaining -= required;
            level++;
        }
        return new AppLevel(MaxAppLevel, remaining, 0, 1f);
    }
}

/// <summary>
/// アプリ全体 XP・報酬受取・通知既読状態を保存するストア。
/// </summary>
public sealed class AppProgressStore
{
    private const string KeyXpNotices = "xp_notices_v1";
    private const string KeyXpNoticeRead = "xp_notice_read_v1";
    private const string KeyNoticeSeen = "reward_notice_seen_v1";
    private const string KeyNoticeLevels = "reward_notice_levels_v1";
    private const string KeyNoticeRead = "reward_notice_read_v1";
    private const string KeyUpdateVersion = "update_reward_version";
    private const string KeyUpdateSemver = "update_reward_semver_v1";
    public const int UpdateRewardXp = 1200;
    private const string KeyTotalXp = "total_xp";
    private const string KeyClaimedRewards = "claimed_rewards";
    private const string KeyRoutineMigrated = "routine_progress_migrated_v1";

    private static readonly object UpdateRewardLock = new();
    private readonly EssentialPreferenceStore _preferences;
    private readonly EssentialPreferenceStore _routinePreferences;
    private readonly AppDesignAccessStore _designAccessStore;

    public event Action? Changed;

    public AppProgressStore(string? dataRoot = null)
    {
        _preferences = EssentialPreferenceStore.Open("app_progress", dataRoot);
        _routinePreferences = EssentialPreferenceStore.Open("routine", dataRoot);
        _designAccessStore = new AppDesignAccessStore(dataRoot);
        _preferences.Changed += _ => Changed?.Invoke();
        Initialize();
    }

    public AppProgressStore(
        EssentialPreferenceStore progressPrefs,
        EssentialPreferenceStore routinePrefs,
        AppDesignAccessStore designAccessStore)
    {
        _preferences = progressPrefs;
        _routinePreferences = routinePrefs;
        _designAccessStore = designAccessStore;
        _preferences.Changed += _ => Changed?.Invoke();
        Initialize();
    }

    private void Initialize()
    {
        MigrateRoutineProgress();
        lock (UpdateRewardLock)
        {
            int currentXp = LoadXp();
            _preferences.Edit(editor => RecordRewardNotices(editor, currentXp));
        }
    }

    public int LoadXp() => Math.Max(0, _preferences.GetInt(KeyTotalXp, 0));

    public AppLevel LoadLevel() => AppLevelCalculator.CalculateAppLevel(LoadXp());

    /// <summary>
    /// 日課タスク完了の occurrenceId 単位で重複付与を防ぎながら XP を加算する。
    /// </summary>
    public bool AwardTaskXp(string occurrenceId, int points)
    {
        if (points < 1 || points > 300) throw new ArgumentOutOfRangeException(nameof(points));
        lock (UpdateRewardLock)
        {
            var awarded = _preferences.GetStringSet("task_xp_awarded_v1");
            if (awarded.Contains(occurrenceId)) return false;
            int next = (int)Math.Min((long)LoadXp() + points, int.MaxValue);
            awarded.Add(occurrenceId);
            _preferences.Edit(editor =>
            {
                editor.PutInt(KeyTotalXp, next).PutStringSet("task_xp_awarded_v1", awarded);
                RecordRewardNotices(editor, next);
            });
            return true;
        }
    }

    public int AddXp(int points)
    {
        lock (UpdateRewardLock)
        {
            if (points <= 0) return LoadXp();
            int next = (int)Math.Min((long)LoadXp() + points, int.MaxValue);
            _preferences.Edit(editor =>
            {
                editor.PutInt(KeyTotalXp, next);
                RecordRewardNotices(editor, next);
            });
            return next;
        }
    }

    public void SetXp(int points)
    {
        lock (UpdateRewardLock)
        {
            int next = Math.Max(0, points);
            _preferences.Edit(editor =>
            {
                editor.PutInt(KeyTotalXp, next);
                RecordRewardNotices(editor, next);
            });
        }
    }

    public bool AwardAppUpdate(int currentVersion, bool updatedInstallation = false, long? nowSeconds = null)
    {
        lock (UpdateRewardLock)
        {
            int previous = _preferences.GetInt(KeyUpdateVersion, -1);
            bool reward = previous < 0 ? updatedInstallation : currentVersion > previous;
            int nextVersion = Math.Max(previous, currentVersion);
            if (!reward && nextVersion == previous) return false;

            _preferences.Edit(editor =>
            {
                editor.PutInt(KeyUpdateVersion, nextVersion);
                if (reward && currentVersion >= 30 && previous < 30 && !_preferences.Contains("design_update_trial_start_v30"))
                {
                    long start = _designAccessStore.EffectiveNow(nowSeconds);
                    editor.PutLong("design_update_trial_start_v30", start)
                        .PutLong("design_update_trial_end_v30", start + 7L * 24 * 60 * 60);
                }
                if (reward)
                {
                    int current = LoadXp();
                    int next = (int)Math.Min((long)current + UpdateRewardXp, int.MaxValue);
                    editor.PutInt(KeyTotalXp, next);
                    RecordRewardNotices(editor, next);
                    RecordXpNotice(editor, $"update:{currentVersion}", "update", next - current);
                }
            });
            return reward;
        }
    }

    /// <summary>
    /// セマンティックバージョン（例: 0.1.0 -> 0.2.0）または明示的アップデート完了マーカーを検出し、1,200 XP を重複なく配布する。
    /// </summary>
    public bool AwardSemanticAppUpdate(string currentVersion, bool updatedInstallation = false)
    {
        if (string.IsNullOrWhiteSpace(currentVersion)) return false;
        string normalizedCurrent = currentVersion.Trim().TrimStart('v');

        lock (UpdateRewardLock)
        {
            string? previous = _preferences.GetString(KeyUpdateSemver, null);
            bool reward = false;
            if (string.IsNullOrWhiteSpace(previous))
            {
                reward = updatedInstallation;
            }
            else
            {
                try
                {
                    reward = Essential.Core.Update.UpdatePolicy.IsNewer(normalizedCurrent, previous)
                        || (updatedInstallation && !string.Equals(normalizedCurrent, previous, StringComparison.OrdinalIgnoreCase));
                }
                catch
                {
                    reward = updatedInstallation && !string.Equals(normalizedCurrent, previous, StringComparison.OrdinalIgnoreCase);
                }
            }

            if (!reward && string.Equals(previous, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _preferences.Edit(editor =>
            {
                editor.PutString(KeyUpdateSemver, normalizedCurrent);
                if (reward)
                {
                    int current = LoadXp();
                    int next = (int)Math.Min((long)current + UpdateRewardXp, int.MaxValue);
                    editor.PutInt(KeyTotalXp, next);
                    RecordRewardNotices(editor, next);
                    RecordXpNotice(editor, $"update:{normalizedCurrent}", "update", next - current);
                }
            });
            return reward;
        }
    }

    public bool RedeemQrXp(string value, string xpPublicKeyModulus, long? nowSeconds = null)
    {
        lock (UpdateRewardLock)
        {
            long monotonicNow = _designAccessStore.EffectiveNow(nowSeconds);
            var grant = XpVoucher.Verify(value, xpPublicKeyModulus, monotonicNow);
            var claimed = _preferences.GetStringSet("xp_qr_claimed_v1");
            if (claimed.Contains(grant.Id)) return false;
            if (claimed.Count >= 100_000) throw new InvalidOperationException("受取履歴の上限に達しました");

            int current = LoadXp();
            int next = (int)Math.Min((long)current + grant.Points, int.MaxValue);
            claimed.Add(grant.Id);

            _preferences.Edit(editor =>
            {
                editor.PutInt(KeyTotalXp, next).PutStringSet("xp_qr_claimed_v1", claimed);
                RecordRewardNotices(editor, next);
                RecordXpNotice(editor, $"qr:{grant.Id}", "qr", next - current);
            });
            return true;
        }
    }

    public IReadOnlyList<RewardNotice> LoadRewardNotices()
    {
        var levels = _preferences.GetStringSet(KeyNoticeLevels);
        var read = _preferences.GetStringSet(KeyNoticeRead);
        return AppLevelCalculator.Rewards
            .Where(r => levels.Contains(r.Level.ToString()))
            .Reverse()
            .Select(r => new RewardNotice(r, read.Contains(r.Level.ToString())))
            .ToList();
    }

    public IReadOnlyList<AppNotice> LoadNotices()
    {
        var rewards = LoadRewardNotices().Select(r => new AppNotice(
            $"reward:{r.Reward.Level}",
            $"{r.Reward.Title}を獲得しました",
            $"LV {r.Reward.Level} 達成\n{r.Reward.Description}",
            r.Read,
            RewardLevel: r.Reward.Level));

        var read = _preferences.GetStringSet(KeyXpNoticeRead);
        var xpNotices = new List<AppNotice>();
        try
        {
            using var doc = JsonDocument.Parse(_preferences.GetString(KeyXpNotices, "[]") ?? "[]");
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                string kind = elem.GetProperty("kind").GetString() ?? "";
                string id = elem.GetProperty("id").GetString() ?? "";
                int points = elem.GetProperty("points").GetInt32();
                long time = elem.GetProperty("time").GetInt64();
                bool qr = kind == "qr";
                xpNotices.Add(new AppNotice(
                    id,
                    qr ? "QRコードのXPを獲得しました" : "アップデートのXPを獲得しました",
                    qr ? "QRコードからのXP受取" : "アップデートによるXP配布",
                    read.Contains(id),
                    Xp: points,
                    CreatedAt: time));
            }
        }
        catch
        {
            // 不正なJSONは無視
        }

        xpNotices.Reverse();
        return xpNotices.Concat(rewards).OrderByDescending(n => n.CreatedAt).ToList();
    }

    public void MarkNoticesRead(IEnumerable<string> ids)
    {
        lock (UpdateRewardLock)
        {
            var existing = LoadNotices().Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            var selected = ids.Where(existing.Contains).ToHashSet(StringComparer.Ordinal);
            var rewardLevels = selected
                .Where(id => id.StartsWith("reward:", StringComparison.Ordinal))
                .Select(id => int.TryParse(id["reward:".Length..], out var lv) ? lv : -1)
                .Where(lv => lv > 0)
                .ToHashSet();

            MarkRewardNoticesRead(rewardLevels);

            var read = _preferences.GetStringSet(KeyXpNoticeRead);
            bool changed = false;
            foreach (var id in selected.Where(id => id.StartsWith("qr:", StringComparison.Ordinal) || id.StartsWith("update:", StringComparison.Ordinal)))
            {
                if (read.Add(id)) changed = true;
            }
            if (changed) _preferences.SetStringSet(KeyXpNoticeRead, read);
        }
    }

    public void MarkRewardNoticesRead(IEnumerable<int> levels)
    {
        lock (UpdateRewardLock)
        {
            var existing = _preferences.GetStringSet(KeyNoticeLevels);
            var read = _preferences.GetStringSet(KeyNoticeRead);
            bool changed = false;
            foreach (var lv in levels)
            {
                var key = lv.ToString();
                if (existing.Contains(key) && read.Add(key)) changed = true;
            }
            if (changed) _preferences.SetStringSet(KeyNoticeRead, read);
        }
    }

    public HashSet<int> LoadClaimedRewards() =>
        _preferences.GetStringSet(KeyClaimedRewards)
            .Select(s => int.TryParse(s, out var v) ? v : -1)
            .Where(v => v > 0)
            .ToHashSet();

    public bool IsThemePermanentlyAvailable(AppThemeOption option) =>
        option.UnlockLevel == 0 || LoadLevel().Level >= option.UnlockLevel;

    public bool IsThemeAvailable(AppThemeOption option, long? nowSeconds = null) =>
        IsThemePermanentlyAvailable(option) || _designAccessStore.ActiveUntil(option.Id, nowSeconds) is not null;

    private void RecordRewardNotices(EssentialPreferenceStore.PreferenceEditor editor, int xp)
    {
        var claimed = LoadClaimedRewards().Select(v => v.ToString()).ToHashSet(StringComparer.Ordinal);
        bool initialize = !_preferences.Contains(KeyNoticeSeen);
        var seen = _preferences.Contains(KeyNoticeSeen)
            ? _preferences.GetStringSet(KeyNoticeSeen)
            : new HashSet<string>(claimed, StringComparer.Ordinal);

        int level = AppLevelCalculator.CalculateAppLevel(xp).Level;
        var unlocked = AppLevelCalculator.Rewards
            .Where(r => r.Level <= level)
            .Select(r => r.Level.ToString())
            .ToHashSet(StringComparer.Ordinal);

        var added = unlocked.Where(u => !seen.Contains(u)).ToHashSet(StringComparer.Ordinal);
        if (added.Count > 0 || initialize)
        {
            foreach (var u in unlocked) seen.Add(u);
            var noticeLevels = _preferences.GetStringSet(KeyNoticeLevels);
            foreach (var a in added) noticeLevels.Add(a);
            foreach (var u in unlocked) claimed.Add(u);

            editor.PutStringSet(KeyNoticeSeen, seen)
                .PutStringSet(KeyNoticeLevels, noticeLevels)
                .PutStringSet(KeyClaimedRewards, claimed);
        }
    }

    private void RecordXpNotice(EssentialPreferenceStore.PreferenceEditor editor, string id, string kind, int points)
    {
        var list = new List<Dictionary<string, JsonElement>>();
        try
        {
            using var doc = JsonDocument.Parse(_preferences.GetString(KeyXpNotices, "[]") ?? "[]");
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.TryGetProperty("id", out var prop) && prop.GetString() == id) return;
                var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(elem.GetRawText());
                if (dict is not null) list.Add(dict);
            }
        }
        catch
        {
            // 新規作成
        }

        list.Add(new Dictionary<string, JsonElement>
        {
            ["id"] = JsonSerializer.SerializeToElement(id),
            ["kind"] = JsonSerializer.SerializeToElement(kind),
            ["points"] = JsonSerializer.SerializeToElement(points),
            ["time"] = JsonSerializer.SerializeToElement(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        });
        editor.PutString(KeyXpNotices, JsonSerializer.Serialize(list));
    }

    private void MigrateRoutineProgress()
    {
        if (_preferences.GetBool(KeyRoutineMigrated, false)) return;
        int legacyXp = Math.Max(0, _routinePreferences.GetInt("total_points", 0));
        int currentXp = Math.Max(0, _preferences.GetInt(KeyTotalXp, 0));
        var legacyRewards = _routinePreferences.GetStringSet("claimed_rewards");
        var existingRewards = _preferences.GetStringSet(KeyClaimedRewards);
        foreach (var r in legacyRewards) existingRewards.Add(r);

        _preferences.Edit(e => e
            .PutInt(KeyTotalXp, Math.Max(currentXp, legacyXp))
            .PutStringSet(KeyClaimedRewards, existingRewards)
            .PutBool(KeyRoutineMigrated, true));
    }
}

/// <summary>
/// プロフィール名・アイコン・アバター画像・バナー画像・ホーム背景画像を保存する。
/// </summary>
public sealed class ProfileStore
{
    private const int MaxNameLength = 15;
    private const string DefaultIcon = "🌱";

    private readonly EssentialPreferenceStore _preferences;
    private readonly string _profileDirectory;

    public ProfileStore(string? dataRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(dataRoot) ? EssentialPreferenceStore.DefaultDataRoot : dataRoot;
        _preferences = EssentialPreferenceStore.Open("profile", root);
        _profileDirectory = Path.Combine(root, "profile");
        Directory.CreateDirectory(_profileDirectory);
    }

    public string LoadName() => _preferences.GetString("profile_name", "") ?? "";

    public void SaveName(string name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length > MaxNameLength) trimmed = trimmed[..MaxNameLength];
        _preferences.SetString("profile_name", trimmed);
    }

    public string LoadIcon() => _preferences.GetString("profile_icon", DefaultIcon) ?? DefaultIcon;

    public void SaveIcon(string icon) => _preferences.SetString("profile_icon", icon);

    public string? LoadImagePath() => ExistingFileOrNull(_preferences.GetString("profile_image_path"));

    public string? LoadHomeBackgroundPath() => ExistingFileOrNull(_preferences.GetString("home_background_path"));

    public bool LoadHomeBackgroundEnabled() => _preferences.GetBool("home_background_enabled", true);

    public void SaveHomeBackgroundEnabled(bool enabled) => _preferences.SetBool("home_background_enabled", enabled);

    public string? LoadBannerPath() => ExistingFileOrNull(_preferences.GetString("profile_banner_path"));

    public string? SaveCroppedImage(SKBitmap bitmap, bool banner, bool homeBackground = false)
    {
        Directory.CreateDirectory(_profileDirectory);
        var destination = Path.Combine(_profileDirectory, $"profile_{Guid.NewGuid()}.png");
        var temporary = destination + ".part";
        try
        {
            using (var image = SKImage.FromBitmap(bitmap))
            using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
            using (var stream = File.OpenWrite(temporary))
            {
                data.SaveTo(stream);
            }
            File.Move(temporary, destination, overwrite: true);

            string? previous = homeBackground ? LoadHomeBackgroundPath() : banner ? LoadBannerPath() : LoadImagePath();
            string key = homeBackground ? "home_background_path" : banner ? "profile_banner_path" : "profile_image_path";
            _preferences.SetString(key, destination);
            if (!string.IsNullOrEmpty(previous) && File.Exists(previous))
            {
                File.Delete(previous);
            }
            return destination;
        }
        catch
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            if (File.Exists(destination)) File.Delete(destination);
            return null;
        }
    }

    public void ClearImage()
    {
        var path = LoadImagePath();
        if (path is not null) File.Delete(path);
        _preferences.Remove("profile_image_path");
    }

    public void ClearBanner()
    {
        var path = LoadBannerPath();
        if (path is not null) File.Delete(path);
        _preferences.Remove("profile_banner_path");
    }

    public void ClearHomeBackground()
    {
        var path = LoadHomeBackgroundPath();
        if (path is not null) File.Delete(path);
        _preferences.Remove("home_background_path");
    }

    private static string? ExistingFileOrNull(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
}
