using Essential.Core.Design;
using Essential.Core.Features.Gzip;
using Essential.Core.Features.Routine;
using Essential.Core.Features.Subscriptions;
using Essential.Core.Productivity;
using Essential.Core.Profile;
using Essential.Core.Storage;
using Essential.Core.Update;

namespace Essential.App.Navigation;

/// <summary>
/// アプリ全体の共有状態・テーマ(ダーク/ライト)・XP・オリジナルGzip設定・画面遷移を調停するコンテキスト。
/// </summary>
public sealed class AppShellContext
{
    public EssentialPreferenceStore AppearanceStore { get; } = EssentialPreferenceStore.Open("appearance");
    public AppProgressStore ProgressStore { get; } = new();
    public ProfileStore ProfileStore { get; } = new();
    public AppDesignAccessStore DesignAccessStore { get; } = new();

    public bool OriginalGzipEnabled
    {
        get => AppearanceStore.GetBool("original_gzip_enabled", true);
        set
        {
            AppearanceStore.SetBool("original_gzip_enabled", value);
            StateChanged?.Invoke();
        }
    }

    public GzipBackendMode OriginalGzipBackend
    {
        get => (AppearanceStore.GetString("original_gzip_backend", "auto") ?? "auto") switch
        {
            "cpu" => GzipBackendMode.Cpu,
            "gpu" => GzipBackendMode.Gpu,
            _ => GzipBackendMode.Auto
        };
        set
        {
            string raw = value switch
            {
                GzipBackendMode.Cpu => "cpu",
                GzipBackendMode.Gpu => "gpu",
                _ => "auto"
            };
            AppearanceStore.SetString("original_gzip_backend", raw);
            StateChanged?.Invoke();
        }
    }

    public bool IsDarkTheme
    {
        get => AppearanceStore.GetBool("dark_theme", true);
        set
        {
            AppearanceStore.SetBool("dark_theme", value);
            StateChanged?.Invoke();
        }
    }

    public bool ReduceMotion
    {
        get => AppearanceStore.GetBool("reduce_motion", false);
        set
        {
            AppearanceStore.SetBool("reduce_motion", value);
            Essential.App.UI.Motion.ProgressiveMotion.ReduceMotionOverride = value;
            StateChanged?.Invoke();
        }
    }

    public bool CheckUpdatesOnStartup
    {
        get => AppearanceStore.GetBool("check_updates_on_startup", true);
        set
        {
            AppearanceStore.SetBool("check_updates_on_startup", value);
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// 配布元 GitHub リポジトリは公式リポジトリ固定とし、ユーザー変更を許可しない。
    /// </summary>
    public string GitHubUpdateRepository => UpdatePolicy.DefaultRepository;

    public AppReleaseInfo? PendingAvailableRelease { get; set; }

    public FeatureRoute HomeShortcut
    {
        get
        {
            string raw = AppearanceStore.GetString("home_shortcut_feature", "downloader") ?? "downloader";
            return FeatureCatalog.BuildOrdered().FirstOrDefault(f => f.RequestId == raw)?.Route ?? FeatureRoute.Downloader;
        }
        set
        {
            var meta = FeatureCatalog.BuildOrdered().FirstOrDefault(f => f.Route == value);
            if (meta is not null)
            {
                AppearanceStore.SetString("home_shortcut_feature", meta.RequestId);
                AppearanceStore.SetBool("home_shortcut_configured", true);
                StateChanged?.Invoke();
            }
        }
    }

    public event Action? StateChanged;
    public event Action<FeatureRoute>? OpenFeatureRequested;
    public event Action? OpenProfileRequested;
    public event Action<string>? NotificationBannerRequested;

    public string? PendingGzipInputPath { get; set; }
    public IReadOnlyList<string>? PendingGzipInputPaths { get; set; }

    public AppShellContext()
    {
        Essential.App.UI.Motion.ProgressiveMotion.ReduceMotionOverride = ReduceMotion;
        ProgressStore.Changed += () => StateChanged?.Invoke();
    }

    public void OpenFeature(FeatureRoute route) => OpenFeatureRequested?.Invoke(route);
    public void OpenProfile() => OpenProfileRequested?.Invoke();
    public void Notify(string message) => NotificationBannerRequested?.Invoke(message);

    public EnergyFlowSnapshot ComputeEnergyFlowSnapshot()
    {
        var tasks = new TaskStore().Load();
        var today = DateOnly.FromDateTime(DateTime.Now);
        int totalToday = 0, completedToday = 0;
        foreach (var t in tasks)
        {
            var occs = TaskSchedule.OccurrencesOn(t, today);
            if (occs.Count > 0)
            {
                totalToday++;
                if (t.Completed.Contains(today.ToString("yyyy-MM-dd"))) completedToday++;
            }
        }

        var subs = new SubscriptionStore().Load();
        var now = DateTime.Now;
        double monthYen = subs.Where(s => s.PaymentInMonth(now.Year, now.Month) is not null).Sum(s => s.Yen);

        int xp = ProgressStore.LoadXp();
        var level = ProgressStore.LoadLevel();
        int recentCount = Directory.Exists(Essential.Core.Features.Downloader.YtDlpDownloadEngine.DefaultOutputDirectory)
            ? Math.Min(4, Directory.GetFiles(Essential.Core.Features.Downloader.YtDlpDownloadEngine.DefaultOutputDirectory).Length)
            : 0;

        return ProductivityFlowEngine.Compute(
            completedToday, totalToday, 0, xp, level.Level, level.Progress, monthYen, recentCount);
    }
}
