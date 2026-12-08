using Essential.App.UI.Platform;
using Essential.Core.Design;
using Essential.Core.Features.Gzip;
using Essential.Core.Features.Routine;
using Essential.Core.Features.Subscriptions;
using Essential.Core.Profile;
using Essential.Core.Storage;
using Essential.Core.Update;
using Essential.Shared;
using Microsoft.UI.Xaml;

namespace Essential.App;

/// <summary>
/// Essential for Windows アプリケーションのエントリーポイント。
/// </summary>
public partial class App : Application
{
    private Window? _mainWindow;

    public static IReadOnlyList<string>? StartupGzipInputPaths { get; private set; }

    /// <summary>
    /// アプリケーション初期化と並行して各機能ストア・設定ファイルをバックグラウンドで先読みし、
    /// MainWindow および初期ホーム画面生成時の UI スレッド上のディスク待機を排除する。
    /// </summary>
    public App()
    {
        _ = Task.Run(() =>
        {
            try
            {
                _ = EssentialPreferenceStore.Open("appearance");
                _ = EssentialPreferenceStore.Open("app_progress");
                _ = EssentialPreferenceStore.Open("routine");
                _ = EssentialPreferenceStore.Open("subscriptions");
                _ = EssentialPreferenceStore.Open("profile");
                _ = EssentialPreferenceStore.Open("design_access");
                _ = Navigation.FeatureCatalog.BuildOrdered();
            }
            catch { }
        });
        InitializeComponent();
    }

    /// <summary>
    /// アプリ起動時にコマンドライン引数（右クリックメニューからの進捗ジョブ起動等）を確認してウィンドウを表示する。
    /// </summary>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (TryBuildGzipJobFromArgs(out var jobRequest, out var openPaths))
        {
            if (jobRequest is not null)
            {
                _mainWindow = new GzipProgressWindow(jobRequest);
                _mainWindow.Activate();
                return;
            }
            StartupGzipInputPaths = openPaths;
        }

        _mainWindow = new MainWindow();
        _mainWindow.Activate();

        // 単一ファイルから導入済みの場合は、GitHub 自動更新後のバージョン表記やショートカットをバックグラウンドで同期する
        _ = Task.Run(() =>
        {
            if (WindowsInstallMetadata.IsManagedAppDirectory(AppContext.BaseDirectory) &&
                WindowsShellIntegration.HasExistingInstallRegistration())
            {
                string appRoot = WindowsInstallMetadata.GetDefaultAppDirectory();
                string exePath = Path.Combine(appRoot, "Essential.exe");
                WindowsShellIntegration.EnsureInstalledIntegration(appRoot, exePath, UpdatePolicy.CurrentAppVersion);
            }
        });
    }

    private static bool TryBuildGzipJobFromArgs(out GzipJobRequest? jobRequest, out IReadOnlyList<string>? openPaths)
    {
        jobRequest = null;
        openPaths = null;
        var cmdArgs = Environment.GetCommandLineArgs();
        for (int i = 1; i + 1 < cmdArgs.Length; i++)
        {
            if (string.Equals(cmdArgs[i], "--gzip-job", StringComparison.OrdinalIgnoreCase))
            {
                string jobPath = cmdArgs[i + 1];
                string tempRoot = Path.GetFullPath(Path.GetTempPath())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string fullJobPath = Path.GetFullPath(jobPath);
                string jobFileName = Path.GetFileName(fullJobPath);
                // %TEMP%\essential_gzip_job_*.txt のみを受理し、任意ファイル読取・削除を防止する
                if (!fullJobPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) ||
                    !jobFileName.StartsWith("essential_gzip_job_", StringComparison.OrdinalIgnoreCase) ||
                    !jobFileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(fullJobPath))
                {
                    return false;
                }
                try
                {
                    var lines = File.ReadAllLines(fullJobPath);
                    try { File.Delete(fullJobPath); } catch { }
                    if (lines.Length < 4) return false;

                    string action = lines[0].Trim();
                    string backendRaw = lines[1].Trim();
                    string outputPath = lines[2].Trim();
                    var inputs = lines.Skip(3).Select(l => l.Trim()).Where(l => !string.IsNullOrEmpty(l)).ToList();
                    if (inputs.Count == 0) return false;

                    if (string.Equals(action, "open", StringComparison.OrdinalIgnoreCase))
                    {
                        openPaths = inputs;
                        return true;
                    }

                    bool gpuOn = EssentialPreferenceStore.Open("appearance").GetBool("original_gzip_enabled", true);
                    var backend = backendRaw.ToLowerInvariant() switch
                    {
                        "cpu" => GzipBackendMode.Cpu,
                        "gpu" => GzipBackendMode.Gpu,
                        _ => GzipBackendMode.Auto
                    };
                    jobRequest = new GzipJobRequest(action, backend, outputPath, inputs, gpuOn);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }
        return false;
    }
}
