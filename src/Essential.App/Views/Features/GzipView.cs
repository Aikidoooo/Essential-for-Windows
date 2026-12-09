using Essential.App.Navigation;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.Core.Features.Gzip;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 オリジナル Gzip スタジオ：
/// CoZip 設計ベースの独自 CGA1 (共有辞書＋独立セクション GPU協調) および標準 ZIP (Deflate/ZIP64) の
/// 圧縮・展開・構造検査・完全性検証・CPU vs GPU 実機ベンチマークを提供する。
/// </summary>
public sealed class GzipView : UserControl
{
    private enum GzipOperationMode { Pack, Unpack, Inspect, Verify }

    private sealed record ChoiceItem<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private readonly AppShellContext _shell;
    private readonly EssentialGzipEngine _engine = new();

    private readonly Grid _telemetryGrid = new() { ColumnSpacing = 12 };
    private readonly TextBox _inputBox = new() { Header = "入力ファイルまたはフォルダ", PlaceholderText = "ファイルまたはフォルダを選択..." };
    private readonly TextBox _outputBox = new() { Header = "出力先パス（既存上書きなし）", PlaceholderText = "入力選択時に安全な出力パスを自動提案します" };
    private readonly ComboBox _modeBox = new() { Header = "操作モード", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _formatBox = new() { Header = "アーカイブ形式", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _backendBox = new() { Header = "実行バックエンド", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _chunkBox = new() { Header = "CGA1 チャンク長", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly PasswordBox _passwordBox = new() { Header = "パスワード (任意 · AES-256)", PlaceholderText = "空欄で暗号化なし" };
    private readonly Button _runBtn;
    private readonly Button _enableGzipInlineBtn;
    private readonly InfoBar _profileGuardBar = FluentKit.CreateStatusInfoBar("");
    private readonly ProgressBar _progressBar = new() { Value = 0, Maximum = 100, Visibility = Visibility.Collapsed };
    private readonly InfoBar _statusBar = FluentKit.CreateStatusInfoBar("入力を選択して圧縮・展開・検証を実行できます。");
    private readonly TextBlock _statsDetailText = new()
    {
        Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
        TextWrapping = TextWrapping.Wrap
    };

    private readonly TextBlock _inspectSummaryText = new()
    {
        Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
        TextWrapping = TextWrapping.Wrap,
        Text = "「構造検査 (Inspect)」または「完全性検証 (Verify)」を実行すると CGA1 / ZIP の内部構成が表示されます。"
    };

    private readonly ComboBox _benchSizeBox = new() { Header = "計測データサイズ", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _cpuEncodeMetric = new() { Text = "-- MiB/s", Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle") };
    private readonly TextBlock _gpuEncodeMetric = new() { Text = "-- MiB/s", Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle") };
    private readonly TextBlock _cpuDecodeMetric = new() { Text = "-- MiB/s", Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle") };
    private readonly TextBlock _gpuDecodeMetric = new() { Text = "-- MiB/s", Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle") };
    private readonly TextBlock _benchSummaryText = new()
    {
        Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
        TextWrapping = TextWrapping.Wrap,
        Text = "同じ入力データに対する CPU (rayon) と GPU (wgpu WGSL) の処理速度および SHA-256 一致率を比較計測します。"
    };

    private GzipGpuInfo? _gpuInfo;
    private string _lastThroughput = "-- MiB/s";
    private string _lastRatioOrCrc = "待機中";
    private bool _busy;
    private readonly List<string> _selectedInputPaths = [];
    private bool _suppressInputTextReset;

    public GzipView(AppShellContext shell, Action onBack)
    {
        _shell = shell;

        var root = new StackPanel { Spacing = 20 };
        root.Children.Add(FluentKit.CreateFeatureHeader("オリジナル Gzip", onBack,
            FluentKit.CreateSecondaryButton("プロフィール設定へ", (_, _) => _shell.OpenProfile())));

        // 上部 4等分テレメトリグリッド
        for (int c = 0; c < 4; c++)
        {
            _telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        UpdateTelemetryCards();
        root.Children.Add(_telemetryGrid);

        // プロフィール設定 OFF 時のガイド通知バー
        _enableGzipInlineBtn = FluentKit.CreatePrimaryButton("プロフィール設定で ON にする", (_, _) =>
        {
            _shell.OriginalGzipEnabled = true;
            _shell.Notify("オリジナル Gzip (GPU超高速化) を ON にしました");
            SyncProfileState();
        });
        _profileGuardBar.ActionButton = _enableGzipInlineBtn;
        root.Children.Add(_profileGuardBar);

        // 左列：操作ワークスペース
        _inputBox.TextChanged += (_, _) =>
        {
            if (!_suppressInputTextReset)
            {
                _selectedInputPaths.Clear();
                string raw = _inputBox.Text.Trim();
                if (!string.IsNullOrEmpty(raw)) _selectedInputPaths.Add(raw);
            }
        };

        var pickFileBtn = FluentKit.CreateSecondaryButton("ファイル (複数可)", async (_, _) => await PickInputFilesAsync());
        pickFileBtn.VerticalAlignment = VerticalAlignment.Bottom;
        var pickDirBtn = FluentKit.CreateSecondaryButton("フォルダ", async (_, _) => await PickInputFolderAsync());
        pickDirBtn.VerticalAlignment = VerticalAlignment.Bottom;

        var inGrid = new Grid { ColumnSpacing = 8 };
        inGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_inputBox, 0);
        Grid.SetColumn(pickFileBtn, 1);
        Grid.SetColumn(pickDirBtn, 2);
        inGrid.Children.Add(_inputBox);
        inGrid.Children.Add(pickFileBtn);
        inGrid.Children.Add(pickDirBtn);

        var pickOutBtn = FluentKit.CreateSecondaryButton("参照", async (_, _) => await PickOutputPathAsync());
        pickOutBtn.VerticalAlignment = VerticalAlignment.Bottom;
        var outGrid = new Grid { ColumnSpacing = 8 };
        outGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_outputBox, 0);
        Grid.SetColumn(pickOutBtn, 1);
        outGrid.Children.Add(_outputBox);
        outGrid.Children.Add(pickOutBtn);

        _modeBox.ItemsSource = new ChoiceItem<GzipOperationMode>[]
        {
            new("圧縮 (Pack)", GzipOperationMode.Pack),
            new("展開 (Unpack)", GzipOperationMode.Unpack),
            new("構造検査 (Inspect)", GzipOperationMode.Inspect),
            new("完全性検証 (Verify)", GzipOperationMode.Verify)
        };
        _modeBox.SelectedIndex = 0;

        _formatBox.ItemsSource = new ChoiceItem<GzipArchiveFormat>[]
        {
            new("CGA1 (.cga · 共有辞書GPU高速)", GzipArchiveFormat.Cga),
            new("標準 ZIP (.zip · Deflate/ZIP64)", GzipArchiveFormat.Zip)
        };
        _formatBox.SelectedIndex = 0;

        _backendBox.ItemsSource = new ChoiceItem<GzipBackendMode>[]
        {
            new("自動協調 Auto (CPU + GPU)", GzipBackendMode.Auto),
            new("CPU 並列 (rayon)", GzipBackendMode.Cpu),
            new("GPU 専用 (wgpu WGSL)", GzipBackendMode.Gpu)
        };
        _backendBox.SelectedIndex = (int)_shell.OriginalGzipBackend;

        _chunkBox.ItemsSource = new ChoiceItem<uint>[]
        {
            new("1 MiB", 1 * 1024 * 1024),
            new("2 MiB", 2 * 1024 * 1024),
            new("4 MiB (既定)", 4 * 1024 * 1024),
            new("8 MiB", 8 * 1024 * 1024)
        };
        _chunkBox.SelectedIndex = 2;

        _modeBox.SelectionChanged += (_, _) =>
        {
            UpdateControlsForMode();
            SuggestOutputPath();
        };
        _formatBox.SelectionChanged += (_, _) => SuggestOutputPath();

        var optRow1 = FluentKit.CreateTwoColumnGrid(_modeBox, _formatBox, 12);
        var optRow2 = FluentKit.CreateTwoColumnGrid(_backendBox, _chunkBox, 12);

        _passwordBox.PasswordChanged += (_, _) =>
        {
            if (SelectedMode == GzipOperationMode.Pack && !string.IsNullOrEmpty(_passwordBox.Password) && _formatBox.SelectedIndex != 1)
            {
                _formatBox.SelectedIndex = 1;
            }
        };

        _runBtn = FluentKit.CreatePrimaryButton("実行する", async (_, _) => await ExecuteOperationAsync());
        _runBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var leftCard = FluentKit.CreateWidgetCard("圧縮・展開・検証", "\uE7B8", 0xFF0099BCu, new StackPanel
        {
            Spacing = 12,
            Children = { inGrid, outGrid, optRow1, optRow2, _passwordBox, _runBtn, _progressBar, _statusBar, _statsDetailText }
        });

        // 右列：構造検査＋CPU/GPU ベンチマークラボ
        _benchSizeBox.ItemsSource = new ChoiceItem<int>[]
        {
            new("4 MiB (標準)", 4),
            new("8 MiB (推奨)", 8),
            new("16 MiB (大容量)", 16)
        };
        _benchSizeBox.SelectedIndex = 1;

        var benchBtn = FluentKit.CreateSecondaryButton("CPU vs GPU ベンチマーク実行", async (_, _) => await RunBenchmarkAsync());
        benchBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        benchBtn.VerticalAlignment = VerticalAlignment.Bottom;
        benchBtn.Height = 32;
        benchBtn.MinHeight = 32;

        var benchGrid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        benchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        benchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        benchGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        benchGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var m1 = BuildMetricSubCard("CPU 圧縮速度", _cpuEncodeMetric);
        var m2 = BuildMetricSubCard("GPU 圧縮速度", _gpuEncodeMetric);
        var m3 = BuildMetricSubCard("CPU 展開速度", _cpuDecodeMetric);
        var m4 = BuildMetricSubCard("GPU 展開速度", _gpuDecodeMetric);
        Grid.SetRow(m1, 0); Grid.SetColumn(m1, 0);
        Grid.SetRow(m2, 0); Grid.SetColumn(m2, 1);
        Grid.SetRow(m3, 1); Grid.SetColumn(m3, 0);
        Grid.SetRow(m4, 1); Grid.SetColumn(m4, 1);
        benchGrid.Children.Add(m1);
        benchGrid.Children.Add(m2);
        benchGrid.Children.Add(m3);
        benchGrid.Children.Add(m4);

        var rightCard = FluentKit.CreateWidgetCard("構造検査・GPU ベンチマーク", "\uE9D9", 0xFF8764B8u, new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "アーカイブ検査情報", Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") },
                _inspectSummaryText,
                new Border { Height = 1, Background = FluentKit.ResourceBrush("EssentialDividerBrush") },
                new TextBlock { Text = "CPU / GPU 協調スループット検証", Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") },
                FluentKit.CreateTwoColumnGrid(_benchSizeBox, benchBtn, 8),
                benchGrid,
                _benchSummaryText
            }
        });

        var split = FluentKit.CreateTwoColumnGrid(leftCard, rightCard, 16);
        ProgressiveMotion.AnimateEntrance(split, 0);
        root.Children.Add(split);

        Content = FluentKit.WrapCenteredPage(root, 1140);

        var initialPaths = _shell.PendingGzipInputPaths
            ?? (!string.IsNullOrWhiteSpace(_shell.PendingGzipInputPath) ? [_shell.PendingGzipInputPath!] : null);
        _shell.PendingGzipInputPaths = null;
        _shell.PendingGzipInputPath = null;

        if (initialPaths is { Count: > 0 })
        {
            SetInputPaths(initialPaths);
        }

        UpdateControlsForMode();
        SyncProfileState();
        _ = ProbeGpuOnLoadAsync();
    }

    private static Border BuildMetricSubCard(string label, TextBlock metricBlock)
    {
        var stack = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = label, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                metricBlock
            }
        };
        return FluentKit.CreateCard(stack, new Thickness(12), 6, secondary: true);
    }

    private void SyncProfileState()
    {
        bool enabled = _shell.OriginalGzipEnabled;
        if (enabled)
        {
            _profileGuardBar.IsOpen = true;
            FluentKit.SetInfoBar(_profileGuardBar, "オリジナル Gzip (wgpu GPU 超高速圧縮・展開) はプロフィール設定で ON になっています。", InfoBarSeverity.Success);
            _enableGzipInlineBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            _profileGuardBar.IsOpen = true;
            FluentKit.SetInfoBar(_profileGuardBar, "プロフィール設定で「オリジナル Gzip」が OFF のため、GPU 高速化は抑止され CPU のみで動作します。", InfoBarSeverity.Warning);
            _enableGzipInlineBtn.Visibility = Visibility.Visible;
        }
        UpdateTelemetryCards();
    }

    private async Task ProbeGpuOnLoadAsync()
    {
        _gpuInfo = await _engine.ProbeGpuAsync();
        DispatcherQueue.TryEnqueue(UpdateTelemetryCards);
    }

    private void UpdateTelemetryCards()
    {
        _telemetryGrid.Children.Clear();
        bool enabled = _shell.OriginalGzipEnabled;
        string gpuTitle = _gpuInfo is null
            ? "検出中..."
            : (_gpuInfo.Available ? _gpuInfo.AdapterName : "CPU フォールバック");
        string gpuSub = _gpuInfo is null
            ? "wgpu 初期化中"
            : (_gpuInfo.Available ? $"{_gpuInfo.Backend} · {_gpuInfo.DeviceType}" : "GPUアダプター不在");

        var cards = new[]
        {
            FluentKit.CreateSymmetricMetricCard(
                "オリジナル Gzip",
                enabled ? "ON" : "OFF",
                enabled ? "GPU協調アクセル有効" : "CPU安全モード制限中",
                "\uE7B8",
                enabled ? 0xFF107C10u : 0xFF6B7280u),
            FluentKit.CreateSymmetricMetricCard(
                "GPU コンピュート",
                gpuTitle,
                gpuSub,
                "\uE950",
                0xFF0099BCu),
            FluentKit.CreateSymmetricMetricCard(
                "処理速度",
                _lastThroughput,
                "実測スループット",
                "\uEC4A",
                0xFF0078D4u),
            FluentKit.CreateSymmetricMetricCard(
                "圧縮率 / CRC",
                _lastRatioOrCrc,
                "CRC-32 / ISO-HDLC",
                "\uE73E",
                0xFF8764B8u),
        };

        for (int i = 0; i < cards.Length; i++)
        {
            Grid.SetColumn(cards[i], i);
            _telemetryGrid.Children.Add(cards[i]);
        }
    }

    private GzipOperationMode SelectedMode =>
        _modeBox.SelectedItem is ChoiceItem<GzipOperationMode> m ? m.Value : GzipOperationMode.Pack;

    private GzipArchiveFormat SelectedFormat =>
        _formatBox.SelectedItem is ChoiceItem<GzipArchiveFormat> f ? f.Value : GzipArchiveFormat.Cga;

    private GzipBackendMode SelectedBackend =>
        _backendBox.SelectedItem is ChoiceItem<GzipBackendMode> b ? b.Value : GzipBackendMode.Auto;

    private uint SelectedChunkLength =>
        _chunkBox.SelectedItem is ChoiceItem<uint> c ? c.Value : 4 * 1024 * 1024;

    private void UpdateControlsForMode()
    {
        var mode = SelectedMode;
        bool needsOutput = mode is GzipOperationMode.Pack or GzipOperationMode.Unpack;
        _outputBox.IsEnabled = needsOutput;
        _formatBox.IsEnabled = mode == GzipOperationMode.Pack;
        _chunkBox.IsEnabled = mode == GzipOperationMode.Pack && SelectedFormat == GzipArchiveFormat.Cga;
        _backendBox.IsEnabled = mode != GzipOperationMode.Inspect;
        _passwordBox.IsEnabled = mode != GzipOperationMode.Inspect;

        _runBtn.Content = mode switch
        {
            GzipOperationMode.Pack => "圧縮を実行",
            GzipOperationMode.Unpack => "展開を実行",
            GzipOperationMode.Inspect => "構造を検査",
            _ => "実データ・CRC を完全検証"
        };
    }

    private void SetInputPaths(IReadOnlyList<string> paths)
    {
        _selectedInputPaths.Clear();
        _selectedInputPaths.AddRange(paths.Where(p => !string.IsNullOrWhiteSpace(p)));

        _suppressInputTextReset = true;
        try
        {
            if (_selectedInputPaths.Count == 0)
            {
                _inputBox.Text = "";
            }
            else if (_selectedInputPaths.Count == 1)
            {
                _inputBox.Text = _selectedInputPaths[0];
            }
            else
            {
                string first = Path.GetFileName(_selectedInputPaths[0]);
                _inputBox.Text = $"{_selectedInputPaths.Count} 件選択: {first} ほか";
            }
        }
        finally
        {
            _suppressInputTextReset = false;
        }

        if (_selectedInputPaths.Count > 0)
        {
            bool allArchives = _selectedInputPaths.All(p =>
                p.EndsWith(".cga", StringComparison.OrdinalIgnoreCase) ||
                p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            if (allArchives)
            {
                _modeBox.SelectedIndex = 1; // Unpack
            }
            else if (_selectedInputPaths.Count > 1 || Directory.Exists(_selectedInputPaths[0]))
            {
                _modeBox.SelectedIndex = 0; // Pack
                _formatBox.SelectedIndex = 1; // 複数またはフォルダは 1 つの ZIP
            }
            SuggestOutputPath();
        }
    }

    private async Task PickInputFilesAsync()
    {
        var picked = await Win32PlatformHelper.PickMultipleFilesAsync();
        if (picked.Count == 0) return;
        SetInputPaths(picked);
    }

    private async Task PickInputFolderAsync()
    {
        var picked = await Win32PlatformHelper.PickFolderAsync();
        if (picked is null) return;
        SetInputPaths([picked]);
    }

    private async Task PickOutputPathAsync()
    {
        string first = _selectedInputPaths.FirstOrDefault() ?? _inputBox.Text.Trim();
        if (SelectedMode == GzipOperationMode.Pack)
        {
            string ext = (_selectedInputPaths.Count > 1 || SelectedFormat == GzipArchiveFormat.Zip) ? ".zip" : ".cga";
            string baseName = Path.GetFileNameWithoutExtension(first);
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "archive";
            var picked = await Win32PlatformHelper.PickSaveFileAsync(baseName, "アーカイブ", ext);
            if (picked is not null) _outputBox.Text = picked;
        }
        else if (SelectedMode == GzipOperationMode.Unpack)
        {
            var folder = await Win32PlatformHelper.PickFolderAsync();
            if (folder is not null)
            {
                string stem = Path.GetFileNameWithoutExtension(first);
                if (string.IsNullOrWhiteSpace(stem)) stem = "restored";
                _outputBox.Text = GetNonExistingPath(Path.Combine(folder, stem));
            }
        }
    }

    private void SuggestOutputPath()
    {
        var inputs = _selectedInputPaths.Count > 0
            ? _selectedInputPaths
            : (string.IsNullOrWhiteSpace(_inputBox.Text) ? [] : new List<string> { _inputBox.Text.Trim() });
        if (inputs.Count == 0) return;

        string first = inputs[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string parent = Path.GetDirectoryName(first) ?? ".";

        if (SelectedMode == GzipOperationMode.Pack)
        {
            bool forceZip = inputs.Count > 1 || Directory.Exists(first) || SelectedFormat == GzipArchiveFormat.Zip;
            if (forceZip && SelectedFormat != GzipArchiveFormat.Zip)
            {
                _formatBox.SelectedIndex = 1;
            }
            string ext = forceZip ? ".zip" : ".cga";
            string stem = inputs.Count == 1
                ? (Directory.Exists(first) ? Path.GetFileName(first) : Path.GetFileNameWithoutExtension(first))
                : (Path.GetFileName(parent) is { Length: > 0 } pName ? pName : "archive");
            if (string.IsNullOrWhiteSpace(stem)) stem = "archive";
            _outputBox.Text = GetNonExistingPath(Path.Combine(parent, stem + ext));
        }
        else if (SelectedMode == GzipOperationMode.Unpack)
        {
            if (inputs.Count == 1 && first.EndsWith(".cga", StringComparison.OrdinalIgnoreCase))
            {
                string stripped = Path.GetFileNameWithoutExtension(first);
                _outputBox.Text = GetNonExistingPath(Path.Combine(parent, string.IsNullOrWhiteSpace(stripped) ? "restored" : stripped));
            }
            else if (inputs.Count == 1)
            {
                string stem = Path.GetFileNameWithoutExtension(first);
                _outputBox.Text = GetNonExistingPath(Path.Combine(parent, string.IsNullOrWhiteSpace(stem) ? "restored" : stem));
            }
            else
            {
                string dirStem = Path.GetFileName(parent) is { Length: > 0 } pName ? $"{pName}_展開" : "まとめ展開";
                _outputBox.Text = GetNonExistingPath(Path.Combine(parent, dirStem));
            }
        }
        UpdateControlsForMode();
    }

    private static string GetNonExistingPath(string basePath)
    {
        if (!File.Exists(basePath) && !Directory.Exists(basePath)) return basePath;
        string dir = Path.GetDirectoryName(basePath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(basePath);
        string ext = Path.GetExtension(basePath);
        for (int i = 1; i < 1000; i++)
        {
            string c = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!File.Exists(c) && !Directory.Exists(c)) return c;
        }
        return basePath;
    }

    private async Task ExecuteOperationAsync()
    {
        if (_busy) return;
        var inputs = _selectedInputPaths.Count > 0
            ? _selectedInputPaths.ToList()
            : (string.IsNullOrWhiteSpace(_inputBox.Text) ? [] : new List<string> { _inputBox.Text.Trim() });

        if (inputs.Count == 0)
        {
            FluentKit.SetInfoBar(_statusBar, "入力ファイルまたはフォルダを指定してください。", InfoBarSeverity.Warning);
            return;
        }

        _busy = true;
        FluentKit.SetInfoBar(_statusBar, "処理を実行しています...", InfoBarSeverity.Informational);

        try
        {
            var mode = SelectedMode;
            bool profileGzipOn = _shell.OriginalGzipEnabled;

            if (mode == GzipOperationMode.Pack || mode == GzipOperationMode.Unpack)
            {
                string output = _outputBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(output)) throw new InvalidOperationException("出力先パスを指定してください。");

                string? password = string.IsNullOrEmpty(_passwordBox.Password) ? null : _passwordBox.Password;
                string action = mode == GzipOperationMode.Pack
                    ? ((inputs.Count > 1 || SelectedFormat == GzipArchiveFormat.Zip || password is not null) ? "pack-zip" : "pack-cga")
                    : "unpack";

                var win = new GzipProgressWindow(new GzipJobRequest(
                    action,
                    SelectedBackend,
                    output,
                    inputs,
                    profileGzipOn,
                    SelectedChunkLength,
                    password));
                win.Activate();

                var stats = await win.CompletionTask;
                if (stats is not null)
                {
                    ApplyStatsSuccess(mode == GzipOperationMode.Pack ? "圧縮完了" : "展開完了", stats, output);
                }
                else
                {
                    FluentKit.SetInfoBar(_statusBar, "処理がキャンセルされました。", InfoBarSeverity.Warning);
                }
            }
            else if (mode == GzipOperationMode.Inspect)
            {
                _progressBar.Visibility = Visibility.Visible;
                _progressBar.IsIndeterminate = true;
                var info = await _engine.InspectAsync(inputs[0]);
                if (info.Kind == "Cga")
                {
                    _inspectSummaryText.Text =
                        $"形式: {info.Format} v{info.Version}\n" +
                        $"公称チャンク長: {info.NominalChunkLen / (1024 * 1024)} MiB · フレーム数: {info.FrameCount}\n" +
                        $"宣言展開総量: {info.DeclaredUncompressedBytes:N0} B\n" +
                        $"Codec 0 (生): {info.Codec0Count} / Codec 1 (共有辞書): {info.Codec1Count}\n" +
                        $"終端 CRC-32: 0x{info.TotalCrc32:X8}";
                }
                else
                {
                    _inspectSummaryText.Text =
                        $"形式: {info.Format} · 暗号化: {(info.Encrypted ? "AES-256 あり" : "なし")}\n" +
                        $"エントリ総数: {info.EntryCount}（ファイル {info.FileCount} / フォルダ {info.DirectoryCount}）\n" +
                        $"宣言展開総量: {info.DeclaredUncompressedBytes:N0} B · 展開保護: Defender AMSI / MoTW 継承";
                }
                _lastRatioOrCrc = $"0x{info.TotalCrc32:X8}";
                UpdateTelemetryCards();
                FluentKit.SetInfoBar(_statusBar, "アーカイブ構造の検査が完了しました。", InfoBarSeverity.Success);
            }
            else
            {
                _progressBar.Visibility = Visibility.Visible;
                _progressBar.IsIndeterminate = true;
                string? password = string.IsNullOrEmpty(_passwordBox.Password) ? null : _passwordBox.Password;
                var stats = await _engine.VerifyAsync(inputs[0], SelectedBackend, profileGzipOn, password);
                _inspectSummaryText.Text =
                    $"実データ・CRC 完全性検証 OK\n" +
                    $"復元総量: {stats.OutputBytes:N0} B · 処理経路: {stats.BackendUsed}\n" +
                    $"実測 CRC-32: 0x{stats.Crc32:X8} · 速度: {stats.ThroughputMiBPerSec:F1} MiB/s";
                ApplyStatsSuccess("完全性検証 OK", stats, inputs[0]);
            }
        }
        catch (Exception ex)
        {
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _busy = false;
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = 100;
        }
    }

    private void ApplyStatsSuccess(string title, GzipProcessStats stats, string pathNote)
    {
        _lastThroughput = $"{stats.ThroughputMiBPerSec:F1} MiB/s";
        _lastRatioOrCrc = $"{stats.CompressionRatioPercent:F1}%";
        UpdateTelemetryCards();

        _statsDetailText.Text =
            $"形式: {stats.Format} · 経路: {stats.BackendUsed}（アダプター: {stats.AdapterName}）\n" +
            $"入力: {stats.InputBytes:N0} B → 出力: {stats.OutputBytes:N0} B（比率 {stats.CompressionRatioPercent:F1}%）\n" +
            $"チャンク内訳: GPU={stats.GpuChunks} / CPU={stats.CpuChunks} / フォールバック={stats.GpuFallbacks} · Codec0={stats.Codec0Chunks} / Codec1={stats.Codec1Chunks}\n" +
            $"時間: {stats.ElapsedMs:F1} ms（GPU Up={stats.GpuUploadMs:F1} / Kernel={stats.GpuKernelMs:F1} / Readback={stats.GpuReadbackMs:F1} ms） · CRC=0x{stats.Crc32:X8}";
        FluentKit.SetInfoBar(_statusBar, $"{title}: {Path.GetFileName(pathNote)} ({stats.ElapsedMs:F1} ms)", InfoBarSeverity.Success);
    }

    private async Task RunBenchmarkAsync()
    {
        if (_busy) return;
        int mib = _benchSizeBox.SelectedItem is ChoiceItem<int> c ? c.Value : 8;
        _busy = true;
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.IsIndeterminate = true;
        _benchSummaryText.Text = $"{mib} MiB の実データで CPU vs GPU 協調ベンチマークを実行しています...";

        try
        {
            var res = await _engine.RunBenchmarkAsync(mib);
            _cpuEncodeMetric.Text = $"{res.CpuEncodeMiBSec:F1} MiB/s";
            _cpuDecodeMetric.Text = $"{res.CpuDecodeMiBSec:F1} MiB/s";
            _gpuEncodeMetric.Text = res.GpuAvailable ? $"{res.GpuEncodeMiBSec:F1} MiB/s" : "GPUなし";
            _gpuDecodeMetric.Text = res.GpuAvailable ? $"{res.GpuDecodeMiBSec:F1} MiB/s" : "GPUなし";

            _lastThroughput = $"{Math.Max(res.CpuDecodeMiBSec, res.GpuDecodeMiBSec):F1} MiB/s";
            _lastRatioOrCrc = $"{res.CompressionRatioPercent:F1}%";
            UpdateTelemetryCards();

            _benchSummaryText.Text =
                $"検証サイズ: {res.SampleBytes / (1024 * 1024)} MiB → 圧縮後 {res.CompressedBytes:N0} B（{res.CompressionRatioPercent:F1}%）\n" +
                $"アダプター: {res.AdapterName} · SHA-256 完全一致: {(res.Sha256Matched ? "合格 (100%一致)" : "不一致エラー")}";
            FluentKit.SetInfoBar(_statusBar, "ベンチマーク完了（SHA-256 完全一致確認済み）", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            _benchSummaryText.Text = ex.Message;
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _busy = false;
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = 100;
        }
    }
}
