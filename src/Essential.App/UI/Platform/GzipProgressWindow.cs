using System.Diagnostics;
using Essential.App.UI.Fluent;
using Essential.Core.Features.Gzip;
using Essential.Core.Storage;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Essential.App.UI.Platform;

public sealed record GzipJobRequest(
    string Action, // "pack-zip" | "pack-cga" | "unpack"
    GzipBackendMode Backend,
    string OutputPath,
    IReadOnlyList<string> InputPaths,
    bool GpuEnabledInProfile,
    uint ChunkLengthBytes = 4 * 1024 * 1024,
    string? Password = null);

/// <summary>
/// 圧縮・展開時の進捗ゲージと推定残り時間 (ETA) を表示し、完了後に自動で閉じる専用ウィンドウ。
/// </summary>
public sealed class GzipProgressWindow : Window
{
    private readonly GzipJobRequest _job;
    private readonly TaskCompletionSource<GzipProcessStats?> _tcs = new();
    private CancellationTokenSource _cts = new();
    private readonly Stopwatch _sw = new();
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };

    private readonly TextBlock _headlineBlock = new() { Style = FluentKit.ResourceStyle("EssentialSectionTitleStyle") };
    private readonly TextBlock _targetSummaryBlock = new() { Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progressBar = new() { Maximum = 100.0, Value = 0, Height = 8, CornerRadius = new CornerRadius(4), IsIndeterminate = true };
    private readonly TextBlock _percentBlock = new() { Text = "0.0 %", Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") };
    private readonly TextBlock _etaBlock = new() { Text = "残り時間: 計測中...", Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") };
    private readonly TextBlock _throughputBlock = new() { Text = "準備中...", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };
    private readonly InfoBar _errorBar = new() { IsClosable = false, Visibility = Visibility.Collapsed };
    private readonly PasswordBox _retryPasswordBox = new() { PlaceholderText = "AES-256 パスワードを入力" };
    private readonly Grid _passwordPromptGrid = new() { ColumnSpacing = 8, Visibility = Visibility.Collapsed };
    private readonly Button _actionBtn;
    private string? _activePassword;

    private double _latestRatio;
    private long _latestProcessedBytes;
    private long _latestTotalBytes;
    private double _smoothedBytesPerSec;
    private bool _finishedOrFailed;

    public Task<GzipProcessStats?> CompletionTask => _tcs.Task;

    public GzipProgressWindow(GzipJobRequest job)
    {
        _job = job;
        _activePassword = job.Password;
        Title = "Essential Gzip";
        ExtendsContentIntoTitleBar = true;
        TryConfigureMica();
        CenterAndResize(500, 296);

        _actionBtn = FluentKit.CreateSecondaryButton("中止", (_, _) => OnActionButtonClicked());
        var unlockBtn = FluentKit.CreatePrimaryButton("復号して展開", (_, _) => RetryWithEnteredPassword());
        _passwordPromptGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _passwordPromptGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_retryPasswordBox, 0);
        Grid.SetColumn(unlockBtn, 1);
        _passwordPromptGrid.Children.Add(_retryPasswordBox);
        _passwordPromptGrid.Children.Add(unlockBtn);
        _retryPasswordBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                RetryWithEnteredPassword();
            }
        };

        string actionTitle = job.Action switch
        {
            "pack-zip" => job.InputPaths.Count > 1 ? $"{job.InputPaths.Count} 件を 1 つの ZIP に圧縮" : "ZIP に圧縮",
            "pack-cga" => job.InputPaths.Count > 1 ? $"{job.InputPaths.Count} 件を超高速圧縮 (.cga)" : "超高速圧縮 (.cga)",
            _ => job.InputPaths.Count > 1 ? $"{job.InputPaths.Count} 件を 1 つのフォルダに展開" : "アーカイブを展開 / 復元"
        };
        _headlineBlock.Text = actionTitle;

        string firstName = job.InputPaths.Count > 0 ? Path.GetFileName(job.InputPaths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : "";
        string targetName = Path.GetFileName(job.OutputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        _targetSummaryBlock.Text = job.InputPaths.Count > 1
            ? $"{firstName} ほか ({job.InputPaths.Count} 件) → {targetName}"
            : $"{firstName} → {targetName}";

        var titleBar = new Grid
        {
            Height = 36,
            Padding = new Thickness(16, 0, 16, 0),
            Children =
            {
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE7B8", FontSize = 14 },
                        new TextBlock { Text = "Essential Gzip", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            }
        };
        SetTitleBar(titleBar);

        var pctEtaGrid = new Grid { ColumnSpacing = 12 };
        pctEtaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pctEtaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_etaBlock, 0);
        Grid.SetColumn(_percentBlock, 1);
        pctEtaGrid.Children.Add(_etaBlock);
        pctEtaGrid.Children.Add(_percentBlock);

        var footerGrid = new Grid { ColumnSpacing = 12 };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _throughputBlock.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_throughputBlock, 0);
        Grid.SetColumn(_actionBtn, 1);
        footerGrid.Children.Add(_throughputBlock);
        footerGrid.Children.Add(_actionBtn);

        var body = new StackPanel
        {
            Spacing = 12,
            Padding = new Thickness(20, 8, 20, 20),
            Children =
            {
                _headlineBlock,
                _targetSummaryBlock,
                _progressBar,
                pctEtaGrid,
                _errorBar,
                _passwordPromptGrid,
                footerGrid
            }
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        ApplyThemeToRoot(root);
        Grid.SetRow(titleBar, 0);
        Grid.SetRow(body, 1);
        root.Children.Add(titleBar);
        root.Children.Add(body);
        Content = root;

        Closed += (_, _) =>
        {
            _uiTimer.Stop();
            if (!_finishedOrFailed)
            {
                _cts.Cancel();
                _tcs.TrySetResult(null);
            }
        };

        _uiTimer.Tick += (_, _) => RefreshProgressDisplay();
        _sw.Start();
        _uiTimer.Start();

        _ = ExecuteAsync();
    }

    private static void ApplyThemeToRoot(FrameworkElement root)
    {
        bool isDark = EssentialPreferenceStore.Open("appearance").GetBool("dark_theme", true);
        root.RequestedTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;
    }

    private void TryConfigureMica()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }
        catch { }
    }

    private void CenterAndResize(int width, int height)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWin = AppWindow.GetFromWindowId(windowId);
            appWin.Resize(new Windows.Graphics.SizeInt32(width, height));

            var display = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
            int x = display.WorkArea.X + (display.WorkArea.Width - width) / 2;
            int y = display.WorkArea.Y + (display.WorkArea.Height - height) / 2;
            appWin.Move(new Windows.Graphics.PointInt32(x, y));

            string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "icons", "essential.ico");
            if (File.Exists(icon)) appWin.SetIcon(icon);
        }
        catch { }
    }

    private void OnActionButtonClicked()
    {
        if (_finishedOrFailed)
        {
            Close();
            return;
        }
        _actionBtn.IsEnabled = false;
        _actionBtn.Content = "中止中...";
        _etaBlock.Text = "処理を中止しています...";
        _cts.Cancel();
    }

    private void RefreshProgressDisplay()
    {
        double elapsedSec = Math.Max(0.05, _sw.Elapsed.TotalSeconds);
        double ratio = Math.Clamp(_latestRatio, 0.0, 1.0);

        if (_latestTotalBytes > 0 && ratio > 0.0)
        {
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = ratio * 100.0;
            _percentBlock.Text = $"{ratio * 100.0:F1} %";

            double instBps = _latestProcessedBytes / elapsedSec;
            _smoothedBytesPerSec = _smoothedBytesPerSec <= 0.0
                ? instBps
                : (_smoothedBytesPerSec * 0.7 + instBps * 0.3);

            double speedMiB = _smoothedBytesPerSec / (1024.0 * 1024.0);
            double doneMiB = _latestProcessedBytes / (1024.0 * 1024.0);
            double totalMiB = _latestTotalBytes / (1024.0 * 1024.0);
            _throughputBlock.Text = $"経過 {elapsedSec:F1} 秒 · {doneMiB:F1} / {totalMiB:F1} MiB ({speedMiB:F1} MiB/s)";

            if (ratio >= 0.995)
            {
                _etaBlock.Text = "まもなく完了...";
            }
            else if (ratio >= 0.015 && _smoothedBytesPerSec > 1024.0)
            {
                double remainBytes = Math.Max(0, _latestTotalBytes - _latestProcessedBytes);
                double etaSec = remainBytes / _smoothedBytesPerSec;
                _etaBlock.Text = FormatEta(etaSec);
            }
            else
            {
                _etaBlock.Text = "残り時間: 計算中...";
            }
        }
        else
        {
            _progressBar.IsIndeterminate = true;
            _throughputBlock.Text = $"経過 {elapsedSec:F1} 秒 · 準備・読み込み中";
        }
    }

    private static string FormatEta(double seconds)
    {
        if (seconds < 1.0) return "残り 1 秒未満";
        int s = (int)Math.Ceiling(seconds);
        if (s < 60) return $"残り 約 {s} 秒";
        int m = s / 60;
        int remS = s % 60;
        if (m < 60) return $"残り 約 {m} 分 {remS} 秒";
        int h = m / 60;
        int remM = m % 60;
        return $"残り 約 {h} 時間 {remM} 分";
    }

    private async Task ExecuteAsync()
    {
        var engine = new EssentialGzipEngine();
        var progress = new Progress<GzipProgressUpdate>(u =>
        {
            _latestRatio = u.Ratio;
            _latestProcessedBytes = u.ProcessedBytes;
            _latestTotalBytes = u.TotalBytes;
            RefreshProgressDisplay();
        });

        try
        {
            GzipProcessStats stats;
            if (_job.Action == "pack-zip")
            {
                stats = await engine.PackManyAsync(
                    _job.InputPaths,
                    _job.OutputPath,
                    GzipArchiveFormat.Zip,
                    _job.Backend,
                    _job.ChunkLengthBytes,
                    _job.GpuEnabledInProfile,
                    progress,
                    _cts.Token,
                    _activePassword);
            }
            else if (_job.Action == "pack-cga")
            {
                if (_job.InputPaths.Count == 1)
                {
                    stats = await engine.PackManyAsync(
                        _job.InputPaths,
                        _job.OutputPath,
                        GzipArchiveFormat.Cga,
                        _job.Backend,
                        _job.ChunkLengthBytes,
                        _job.GpuEnabledInProfile,
                        progress,
                        _cts.Token);
                }
                else
                {
                    // 複数ファイル CGA 指定時は合算進捗を出しながら各ファイルを順次 CGA 圧縮する
                    long sumBytes = _job.InputPaths.Where(File.Exists).Sum(p => new FileInfo(p).Length);
                    long doneBytes = 0;
                    GzipProcessStats? last = null;
                    foreach (var p in _job.InputPaths)
                    {
                        long fileLen = File.Exists(p) ? new FileInfo(p).Length : 0;
                        string outCga = MakeUniqueSiblingPath(p + ".cga");
                        var subProgress = new Progress<GzipProgressUpdate>(u =>
                        {
                            long curTotal = Math.Max(1, sumBytes);
                            long curDone = doneBytes + Math.Min(fileLen, u.ProcessedBytes);
                            _latestRatio = Math.Clamp((double)curDone / curTotal, 0.0, 1.0);
                            _latestProcessedBytes = curDone;
                            _latestTotalBytes = curTotal;
                            RefreshProgressDisplay();
                        });
                        last = await engine.PackManyAsync(
                            [p],
                            outCga,
                            GzipArchiveFormat.Cga,
                            _job.Backend,
                            _job.ChunkLengthBytes,
                            _job.GpuEnabledInProfile,
                            subProgress,
                            _cts.Token);
                        doneBytes += fileLen;
                    }
                    stats = last ?? throw new InvalidOperationException("圧縮対象ファイルが見つかりません。");
                }
            }
            else
            {
                stats = await engine.UnpackManyAsync(
                    _job.InputPaths,
                    _job.OutputPath,
                    _job.Backend,
                    _job.GpuEnabledInProfile,
                    progress,
                    _cts.Token,
                    _activePassword,
                    scanMalware: true,
                    inheritMotw: true);
            }

            _finishedOrFailed = true;
            _uiTimer.Stop();
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = 100.0;
            _percentBlock.Text = "100.0 %";
            _etaBlock.Text = "完了しました";
            _tcs.TrySetResult(stats);

            // 完了表示を一瞬見せてから専用ウィンドウを自動で閉じる
            await Task.Delay(200);
            Close();
        }
        catch (OperationCanceledException)
        {
            _finishedOrFailed = true;
            _uiTimer.Stop();
            _tcs.TrySetResult(null);
            Close();
        }
        catch (Exception ex)
        {
            _uiTimer.Stop();
            _progressBar.IsIndeterminate = false;
            bool needsPassword = _job.Action == "unpack" &&
                (ex.Message.Contains("パスワードが必要", StringComparison.Ordinal) ||
                 ex.Message.Contains("パスワード不一致", StringComparison.Ordinal) ||
                 ex.Message.Contains("パスワードが一致しません", StringComparison.Ordinal));

            if (needsPassword)
            {
                _etaBlock.Text = "パスワード入力が必要です";
                FluentKit.SetInfoBar(_errorBar, ex.Message, InfoBarSeverity.Warning);
                _errorBar.Visibility = Visibility.Visible;
                _passwordPromptGrid.Visibility = Visibility.Visible;
                _actionBtn.IsEnabled = true;
                _actionBtn.Content = "閉じる";
                _finishedOrFailed = true;
                _retryPasswordBox.Focus(FocusState.Programmatic);
                return;
            }

            _finishedOrFailed = true;
            _etaBlock.Text = ex.Message.Contains("マルウェア検知", StringComparison.Ordinal)
                ? "Windows Defender によりブロックされました"
                : "エラーが発生しました";
            FluentKit.SetInfoBar(_errorBar, ex.Message, InfoBarSeverity.Error);
            _errorBar.Visibility = Visibility.Visible;
            _passwordPromptGrid.Visibility = Visibility.Collapsed;
            _actionBtn.IsEnabled = true;
            _actionBtn.Content = "閉じる";
            _tcs.TrySetException(ex);
        }
    }

    private void RetryWithEnteredPassword()
    {
        string entered = _retryPasswordBox.Password;
        if (string.IsNullOrEmpty(entered)) return;
        _activePassword = entered;
        _finishedOrFailed = false;
        _errorBar.Visibility = Visibility.Collapsed;
        _passwordPromptGrid.Visibility = Visibility.Collapsed;
        _progressBar.IsIndeterminate = true;
        _progressBar.Value = 0;
        _latestRatio = 0;
        _latestProcessedBytes = 0;
        _latestTotalBytes = 0;
        _smoothedBytesPerSec = 0;
        _etaBlock.Text = "復号・展開を再開しています...";
        _actionBtn.Content = "中止";
        _actionBtn.IsEnabled = true;
        _cts.Dispose();
        _cts = new CancellationTokenSource();
        _sw.Restart();
        _uiTimer.Start();
        _ = ExecuteAsync();
    }

    private static string MakeUniqueSiblingPath(string basePath)
    {
        if (!File.Exists(basePath) && !Directory.Exists(basePath)) return basePath;
        string dir = Path.GetDirectoryName(basePath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(basePath);
        string ext = Path.GetExtension(basePath);
        for (int i = 1; i < 1000; i++)
        {
            string c = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(c) && !Directory.Exists(c)) return c;
        }
        return basePath;
    }
}
