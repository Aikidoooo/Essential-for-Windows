using Essential.App.Navigation;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.Core.Features.Downloader;
using Essential.Core.Features.Gzip;
using Essential.Core.Profile;
using Essential.Core.Update;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;

namespace Essential.App.Views.Profile;

/// <summary>
/// WinUI 3 プロフィール・設定画面。
/// レベルバー（LV 1〜60 滑らか補間）・表示名設定・ダーク／ライトモード切替・
/// モーション速度＆軽減設定・ホームショートカット・更新確認を提供する（レベル報酬UIは除外）。
/// </summary>
public sealed class ProfileView : UserControl
{
    private readonly AppShellContext _shell;
    private readonly StackPanel _rootStack = new() { Spacing = 20 };
    private string _updateStatus = "";
    private InfoBarSeverity _updateSeverity = InfoBarSeverity.Informational;
    private AppReleaseInfo? _availableRelease;
    private bool _updatingApp;
    private double _updateDownloadProgress;
    private GzipGpuInfo? _cachedGpuInfo;
    private bool _probingGpu;

    public ProfileView(AppShellContext shell)
    {
        _shell = shell;
        Content = FluentKit.WrapCenteredPage(_rootStack, maxWidth: 1140, horizontalPadding: 32, verticalPadding: 24);
        Refresh(animateEntrance: true);
    }

    /// <summary>
    /// プロフィール・設定画面の内容を再構築する。
    /// <paramref name="animateEntrance"/> は初回表示および他画面からの遷移時のみ true とし、
    /// 画面内の設定変更や非同期更新による再描画では再フェードインさせない。
    /// </summary>
    public void Refresh(bool animateEntrance = false)
    {
        _rootStack.Children.Clear();
        var level = _shell.ProgressStore.LoadLevel();
        int totalXp = _shell.ProgressStore.LoadXp();
        string name = _shell.ProfileStore.LoadName();
        string icon = _shell.ProfileStore.LoadIcon();
        string? avatarPath = _shell.ProfileStore.LoadImagePath();

        _rootStack.Children.Add(new TextBlock
        {
            Text = "プロフィールと設定",
            Style = FluentKit.ResourceStyle("EssentialHeroTitleStyle")
        });

        // 1. プロフィールカード（アバター ＋ レベルバー ＋ 表示名設定）
        var profileGrid = new Grid { ColumnSpacing = 20 };
        profileGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        profileGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        profileGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        FrameworkElement avatarElement;
        if (avatarPath is not null && File.Exists(avatarPath))
        {
            avatarElement = new Image
            {
                Source = new BitmapImage(new Uri(avatarPath)),
                Width = 76,
                Height = 76,
                Stretch = Stretch.UniformToFill
            };
        }
        else
        {
            avatarElement = new TextBlock
            {
                Text = icon,
                FontSize = 34,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var avatarBorder = new Border
        {
            Width = 76,
            Height = 76,
            CornerRadius = new CornerRadius(38),
            Background = FluentKit.ResourceBrush("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = FluentKit.ResourceBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = avatarElement,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(avatarBorder, 0);

        var levelHeaderRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        levelHeaderRow.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(name) ? "Essential ユーザー" : name,
            Style = FluentKit.ResourceStyle("EssentialSectionTitleStyle"),
            VerticalAlignment = VerticalAlignment.Center
        });
        levelHeaderRow.Children.Add(FluentKit.CreateBadge($"LV {level.Level}", 0xFF0078D4u));

        var levelDetailText = new TextBlock
        {
            Text = level.Level >= AppLevelCalculator.MaxAppLevel
                ? $"MAX レベル到達  ·  累計 {totalXp:N0} XP"
                : $"次のレベルまであと {level.PointsForNextLevel - level.PointsInLevel:N0} XP（現在 {level.PointsInLevel:N0} / {level.PointsForNextLevel:N0} XP · 累計 {totalXp:N0} XP）",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
        };

        var levelProgressBar = new ProgressBar
        {
            Maximum = 100.0,
            Value = animateEntrance ? 0 : level.Progress * 100.0,
            Height = 10,
            CornerRadius = new CornerRadius(5)
        };
        if (animateEntrance)
        {
            ProgressiveMotion.AnimateProgressValue(levelProgressBar, level.Progress * 100.0);
        }

        var infoStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 8,
            Children = { levelHeaderRow, levelProgressBar, levelDetailText }
        };
        Grid.SetColumn(infoStack, 1);

        var nameBox = new TextBox
        {
            Header = "表示名 (15文字まで)",
            Text = name,
            PlaceholderText = "表示名を入力",
            MaxLength = 15,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        void CommitDisplayName()
        {
            string trimmed = nameBox.Text.Trim();
            _shell.ProfileStore.SaveName(trimmed);
            _shell.Notify("表示名を保存しました");
            Refresh();
        }
        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                CommitDisplayName();
                e.Handled = true;
            }
        };

        var saveNameBtn = FluentKit.CreatePrimaryButton("保存", (_, _) => CommitDisplayName());
        saveNameBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        var avatarBtn = FluentKit.CreateSecondaryButton("画像を変更", async (_, _) => await PickAvatarAsync());
        avatarBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var rightEditor = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                nameBox,
                FluentKit.CreateTwoColumnGrid(saveNameBtn, avatarBtn, 8)
            }
        };
        Grid.SetColumn(rightEditor, 2);

        profileGrid.Children.Add(avatarBorder);
        profileGrid.Children.Add(infoStack);
        profileGrid.Children.Add(rightEditor);

        var profileCard = FluentKit.CreateCard(profileGrid, new Thickness(20), 8);
        if (animateEntrance)
        {
            ProgressiveMotion.AnimateEntrance(profileCard, 0);
        }
        _rootStack.Children.Add(profileCard);

        // 2. 左右対称 2列設定グリッド（左: テーマ・モーション / 右: ショートカット・更新）
        var leftStack = new StackPanel { Spacing = 14 };

        // テーマはダークモード／ライトモードのみ
        var themeLabel = new TextBlock { Text = "テーマ", Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") };
        var lightBtn = !_shell.IsDarkTheme
            ? FluentKit.CreatePrimaryButton("ライトモード", (_, _) => { _shell.IsDarkTheme = false; })
            : FluentKit.CreateSecondaryButton("ライトモード", (_, _) => { _shell.IsDarkTheme = false; });
        var darkBtn = _shell.IsDarkTheme
            ? FluentKit.CreatePrimaryButton("ダークモード", (_, _) => { _shell.IsDarkTheme = true; })
            : FluentKit.CreateSecondaryButton("ダークモード", (_, _) => { _shell.IsDarkTheme = true; });
        lightBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        darkBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        leftStack.Children.Add(themeLabel);
        leftStack.Children.Add(FluentKit.CreateTwoColumnGrid(lightBtn, darkBtn, 8));

        var motionToggle = new ToggleSwitch
        {
            Header = "モーション軽減",
            IsOn = _shell.ReduceMotion
        };
        motionToggle.Toggled += (_, _) => _shell.ReduceMotion = motionToggle.IsOn;
        leftStack.Children.Add(motionToggle);

        var speedBox = new ComboBox
        {
            Header = "モーション速度",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = !_shell.ReduceMotion
        };
        var speedItems = new (string Label, float Scale)[]
        {
            ("きびきび (0.75x)", 0.75f),
            ("標準 (1.0x)", 1.0f),
            ("なめらか (1.3x)", 1.3f)
        };
        speedBox.ItemsSource = speedItems.Select(x => x.Label).ToList();
        float curScale = _shell.AppearanceStore.GetFloat("motion_speed_scale", 1.0f);
        ProgressiveMotion.SpeedMultiplier = curScale;
        speedBox.SelectedIndex = Array.FindIndex(speedItems, x => Math.Abs(x.Scale - curScale) < 0.05f) is int idx and >= 0 ? idx : 1;
        speedBox.SelectionChanged += (_, _) =>
        {
            if (speedBox.SelectedIndex >= 0 && speedBox.SelectedIndex < speedItems.Length)
            {
                float s = speedItems[speedBox.SelectedIndex].Scale;
                _shell.AppearanceStore.SetFloat("motion_speed_scale", s);
                ProgressiveMotion.SpeedMultiplier = s;
                _shell.Notify($"モーション速度を {speedItems[speedBox.SelectedIndex].Label} に変更しました");
            }
        };
        leftStack.Children.Add(speedBox);

        var leftCard = FluentKit.CreateWidgetCard("テーマとモーション", "\uE790", 0xFF0078D4u, leftStack);

        var rightStack = new StackPanel { Spacing = 14 };
        var shortcutCombo = new ComboBox { Header = "ホーム右上のクイック機能", HorizontalAlignment = HorizontalAlignment.Stretch };
        var allFeatures = FeatureCatalog.BuildOrdered();
        foreach (var f in allFeatures) shortcutCombo.Items.Add(new ComboBoxItem { Content = f.Title, Tag = f.Route });
        shortcutCombo.SelectedIndex = Math.Max(0, allFeatures.ToList().FindIndex(f => f.Route == _shell.HomeShortcut));
        shortcutCombo.SelectionChanged += (_, _) =>
        {
            if (shortcutCombo.SelectedItem is ComboBoxItem ci && ci.Tag is FeatureRoute route)
                _shell.HomeShortcut = route;
        };
        rightStack.Children.Add(shortcutCombo);

        var ytdlpBtn = FluentKit.CreateSecondaryButton("yt-dlp を更新", async (_, _) =>
        {
            _updateStatus = "yt-dlp を更新しています...";
            _updateSeverity = InfoBarSeverity.Informational;
            Refresh();
            try
            {
                string log = await new YtDlpDownloadEngine().UpdateYtDlpAsync();
                _updateStatus = log.Trim();
                _updateSeverity = InfoBarSeverity.Success;
            }
            catch (Exception ex)
            {
                _updateStatus = ex.Message;
                _updateSeverity = InfoBarSeverity.Error;
            }
            Refresh();
        });
        ytdlpBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var startupUpdateToggle = new ToggleSwitch
        {
            Header = "起動時に GitHub 更新を確認",
            OnContent = "ON",
            OffContent = "OFF",
            IsOn = _shell.CheckUpdatesOnStartup
        };
        startupUpdateToggle.Toggled += (_, _) =>
        {
            if (startupUpdateToggle.IsOn != _shell.CheckUpdatesOnStartup)
            {
                _shell.CheckUpdatesOnStartup = startupUpdateToggle.IsOn;
            }
        };
        rightStack.Children.Add(startupUpdateToggle);

        rightStack.Children.Add(new TextBlock
        {
            Text = $"配信元: GitHub ({UpdatePolicy.DefaultRepository}) · 更新時に +1,200 XP 配布",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        });

        var appUpdBtn = FluentKit.CreateSecondaryButton("アップデートを確認", async (_, _) =>
        {
            if (_updatingApp) return;
            _updateStatus = "GitHub Releases を確認しています...";
            _updateSeverity = InfoBarSeverity.Informational;
            Refresh();
            try
            {
                var res = await new GitHubUpdateRepository().CheckForUpdateAsync(UpdatePolicy.CurrentAppVersion);
                if (res.Status == UpdateCheckStatus.UpdateAvailable && res.Release is { } rel)
                {
                    _availableRelease = rel;
                    _shell.PendingAvailableRelease = rel;
                    _updateStatus = $"新版 {rel.TagName} ({rel.AssetSizeBytes / 1_000_000.0:F1} MB) が利用可能です";
                    _updateSeverity = InfoBarSeverity.Success;
                }
                else
                {
                    _availableRelease = null;
                    _shell.PendingAvailableRelease = null;
                    _updateStatus = res.Message;
                    _updateSeverity = res.Status == UpdateCheckStatus.Error ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
                }
            }
            catch (Exception ex)
            {
                _updateStatus = ex.Message;
                _updateSeverity = InfoBarSeverity.Warning;
            }
            Refresh();
        });
        appUpdBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        appUpdBtn.IsEnabled = !_updatingApp;
        rightStack.Children.Add(FluentKit.CreateTwoColumnGrid(ytdlpBtn, appUpdBtn, 8));

        var releaseToShow = _availableRelease ?? _shell.PendingAvailableRelease;
        if (releaseToShow is { } relInfo)
        {
            var relStack = new StackPanel { Spacing = 8 };
            string digestState = string.IsNullOrWhiteSpace(relInfo.Sha256Digest) ? "SHA-256 未添付" : "SHA-256 署名あり";
            relStack.Children.Add(new TextBlock
            {
                Text = $"{relInfo.TagName}  ·  {relInfo.AssetName ?? "パッケージ"} ({relInfo.AssetSizeBytes / 1_000_000.0:F1} MB)  ·  {digestState}",
                Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(relInfo.ReleaseNotes))
            {
                relStack.Children.Add(new ScrollViewer
                {
                    MaxHeight = 110,
                    Content = new TextBlock
                    {
                        Text = relInfo.ReleaseNotes,
                        Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                        TextWrapping = TextWrapping.Wrap
                    }
                });
            }
            if (_updatingApp)
            {
                relStack.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = _updateDownloadProgress * 100.0,
                    Height = 6,
                    CornerRadius = new CornerRadius(3)
                });
            }
            var installBtn = FluentKit.CreatePrimaryButton(
                _updatingApp ? $"ダウンロード中 ({_updateDownloadProgress * 100.0:F0}%)" : "ダウンロードして更新・再起動",
                async (_, _) => await DownloadAndApplyUpdateAsync(relInfo));
            installBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            installBtn.IsEnabled = !_updatingApp && !string.IsNullOrWhiteSpace(relInfo.AssetUrl);
            relStack.Children.Add(installBtn);

            rightStack.Children.Add(FluentKit.CreateCard(relStack, new Thickness(12), 6, secondary: true));
        }

        if (!string.IsNullOrWhiteSpace(_updateStatus))
        {
            var infoBar = FluentKit.CreateStatusInfoBar(_updateStatus);
            infoBar.Severity = _updateSeverity;
            rightStack.Children.Add(infoBar);
        }

        var rightCard = FluentKit.CreateWidgetCard(
            "ショートカットと更新",
            "\uE895",
            0xFF107C10u,
            rightStack,
            headerRight: FluentKit.CreateBadge($"v{UpdatePolicy.CurrentAppVersion}", 0xFF0078D4u));

        var split = FluentKit.CreateTwoColumnGrid(leftCard, rightCard, 16);
        if (animateEntrance)
        {
            ProgressiveMotion.AnimateEntrance(split, 1);
        }
        _rootStack.Children.Add(split);

        // 3. 左右対称 2列 オリジナル Gzip 設定グリッド（左: ON/OFF・モード / 右: GPU アダプター・対応形式）
        var gzipLeftStack = new StackPanel { Spacing = 12 };
        bool gzipEnabled = _shell.OriginalGzipEnabled;

        var gzipToggle = new ToggleSwitch
        {
            Header = "オリジナル Gzip (GPU 超高速圧縮・展開)",
            OnContent = "ON (wgpu GPU + CPU 協調有効)",
            OffContent = "OFF (CPU 並列のみに制限)",
            IsOn = gzipEnabled
        };
        gzipToggle.Toggled += (_, _) =>
        {
            if (gzipToggle.IsOn != _shell.OriginalGzipEnabled)
            {
                _shell.OriginalGzipEnabled = gzipToggle.IsOn;
                _shell.Notify(gzipToggle.IsOn
                    ? "オリジナル Gzip (GPU超高速圧縮・展開) を ON にしました"
                    : "オリジナル Gzip を OFF (CPU のみモード) にしました");
                Refresh();
            }
        };
        gzipLeftStack.Children.Add(gzipToggle);

        var gzipBackendBox = new ComboBox
        {
            Header = "既定の実行バックエンド",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = gzipEnabled
        };
        var backendOptions = new (string Label, GzipBackendMode Mode)[]
        {
            ("自動協調 Auto (CPU + wgpu GPU)", GzipBackendMode.Auto),
            ("GPU 優先 (wgpu / WGSL コンピュート)", GzipBackendMode.Gpu),
            ("CPU 並列のみ (rayon)", GzipBackendMode.Cpu)
        };
        gzipBackendBox.ItemsSource = backendOptions.Select(x => x.Label).ToList();
        var curBackend = _shell.OriginalGzipBackend;
        int curBackendIdx = Array.FindIndex(backendOptions, x => x.Mode == curBackend);
        gzipBackendBox.SelectedIndex = curBackendIdx >= 0 ? curBackendIdx : 0;
        gzipBackendBox.SelectionChanged += (_, _) =>
        {
            if (gzipBackendBox.SelectedIndex >= 0 && gzipBackendBox.SelectedIndex < backendOptions.Length)
            {
                var chosen = backendOptions[gzipBackendBox.SelectedIndex];
                _shell.OriginalGzipBackend = chosen.Mode;
                _shell.Notify($"Gzip 既定バックエンドを「{chosen.Label}」に変更しました");
            }
        };
        gzipLeftStack.Children.Add(gzipBackendBox);

        var openGzipBtn = FluentKit.CreateSecondaryButton("オリジナル Gzip スタジオを開く", (_, _) => _shell.OpenFeature(FeatureRoute.Gzip));
        openGzipBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        gzipLeftStack.Children.Add(openGzipBtn);

        bool shellRegistered = GzipContextMenuManager.IsRegistered();
        var regBtn = shellRegistered
            ? FluentKit.CreateSecondaryButton("Windows 11 右クリックメニューから解除", async (_, _) =>
            {
                try
                {
                    await GzipContextMenuManager.UnregisterAsync();
                    _shell.Notify("Windows 11 右クリックメニューから解除しました");
                    Refresh();
                }
                catch (Exception ex)
                {
                    _shell.Notify($"解除エラー: {ex.Message}");
                }
            })
            : FluentKit.CreatePrimaryButton("Windows 11 右クリックメニューに登録", async (_, _) =>
            {
                try
                {
                    bool ok = await GzipContextMenuManager.RegisterAsync();
                    _shell.Notify(ok
                        ? "Windows 11 右クリックメニューに登録しました"
                        : "右クリックメニューの登録状態を確認できませんでした");
                    Refresh();
                }
                catch (Exception ex)
                {
                    _shell.Notify($"登録に失敗しました: {ex.Message}");
                }
            });
        regBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        gzipLeftStack.Children.Add(regBtn);

        var gzipLeftCard = FluentKit.CreateWidgetCard(
            "オリジナル Gzip 設定",
            "\uE7B8",
            0xFF0099BCu,
            gzipLeftStack,
            headerRight: FluentKit.CreateBadge(gzipEnabled ? "ON · GPU有効" : "OFF · CPUのみ", gzipEnabled ? 0xFF107C10u : 0xFF6B7280u));

        var gzipRightStack = new StackPanel { Spacing = 10 };
        var adapterText = new TextBlock
        {
            Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"),
            Text = _cachedGpuInfo is null
                ? "GPU デバイスを検出中..."
                : (_cachedGpuInfo.Available ? _cachedGpuInfo.AdapterName : $"GPU 利用不可 ({_cachedGpuInfo.AdapterName})")
        };
        var backendDetailText = new TextBlock
        {
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            TextWrapping = TextWrapping.Wrap,
            Text = _cachedGpuInfo is null
                ? "wgpu (Vulkan / DX12) コンピュートアダプターを確認しています"
                : (_cachedGpuInfo.Available
                    ? $"バックエンド: {_cachedGpuInfo.Backend} · 種別: {_cachedGpuInfo.DeviceType} · 上限バッファ: {_cachedGpuInfo.MaxStorageBufferBytes / (1024 * 1024)} MiB"
                    : "CPU 並列フォールバック (rayon / CRC-32 ISO-HDLC) で動作します")
        };
        var shellStatusText = new TextBlock
        {
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            TextWrapping = TextWrapping.Wrap,
            Text = shellRegistered
                ? "右クリックメニュー: Windows 11 第1階層へ登録済み（Essential Gzip）"
                : "右クリックメニュー: 未登録（左のボタンから Explorer 第1階層へ登録できます）"
        };
        var specText = new TextBlock
        {
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            TextWrapping = TextWrapping.Wrap,
            Text = gzipEnabled
                ? "対応形式: CGA1 (.cga 共有辞書＋128独立セクション WGSL) / 標準 ZIP (Deflate / ZIP64)"
                : "現在プロフィール設定で OFF のため GPU ディスパッチは抑止され、CPU のみで安全処理します。"
        };
        var refreshGpuBtn = FluentKit.CreateSubtleButton("GPU 状態を再検出", (_, _) =>
        {
            _cachedGpuInfo = null;
            _probingGpu = false;
            Refresh();
        });
        gzipRightStack.Children.Add(adapterText);
        gzipRightStack.Children.Add(backendDetailText);
        gzipRightStack.Children.Add(shellStatusText);
        gzipRightStack.Children.Add(specText);
        gzipRightStack.Children.Add(refreshGpuBtn);

        var gzipRightCard = FluentKit.CreateWidgetCard(
            "Gzip GPU コンピュート状態",
            "\uE950",
            0xFF8764B8u,
            gzipRightStack);

        var gzipSplit = FluentKit.CreateTwoColumnGrid(gzipLeftCard, gzipRightCard, 16);
        if (animateEntrance)
        {
            ProgressiveMotion.AnimateEntrance(gzipSplit, 2);
        }
        _rootStack.Children.Add(gzipSplit);

        if (_cachedGpuInfo is null && !_probingGpu)
        {
            _probingGpu = true;
            _ = LoadGpuInfoAsync();
        }
    }

    private async Task LoadGpuInfoAsync()
    {
        try
        {
            var info = await new EssentialGzipEngine().ProbeGpuAsync();
            _cachedGpuInfo = info;
            DispatcherQueue.TryEnqueue(() => Refresh());
        }
        finally
        {
            _probingGpu = false;
        }
    }

    private async Task PickAvatarAsync()
    {
        var path = await Win32PlatformHelper.PickSingleFileAsync(".png", ".jpg", ".jpeg", ".webp");
        if (path is null) return;
        using var bmp = SKBitmap.Decode(path);
        if (bmp is null) return;
        int size = Math.Min(bmp.Width, bmp.Height);
        using var cropped = new SKBitmap(512, 512);
        using (var canvas = new SKCanvas(cropped))
        {
            canvas.DrawBitmap(bmp, new SKRect((bmp.Width - size) / 2f, (bmp.Height - size) / 2f, (bmp.Width + size) / 2f, (bmp.Height + size) / 2f), new SKRect(0, 0, 512, 512));
        }
        _shell.ProfileStore.SaveCroppedImage(cropped, banner: false, homeBackground: false);
        Refresh();
    }

    private async Task DownloadAndApplyUpdateAsync(AppReleaseInfo release)
    {
        if (_updatingApp) return;
        _updatingApp = true;
        _updateDownloadProgress = 0;
        _updateStatus = $"{release.TagName} を GitHub からダウンロードしています...";
        _updateSeverity = InfoBarSeverity.Informational;
        Refresh();

        try
        {
            var repo = new GitHubUpdateRepository(_shell.GitHubUpdateRepository);
            long lastUiTick = 0;
            var progress = new Progress<double>(ratio =>
            {
                _updateDownloadProgress = ratio;
                long now = Environment.TickCount64;
                if (now - lastUiTick >= 150 || ratio >= 0.99)
                {
                    lastUiTick = now;
                    _updateStatus = $"{release.TagName} をダウンロード中... ({ratio * 100.0:F0}%)";
                    Refresh();
                }
            });

            string pkgPath = await repo.DownloadPackageAsync(release, progress: progress);
            _updateStatus = "検証完了。アップデートを適用して再起動します...";
            _updateSeverity = InfoBarSeverity.Success;
            Refresh();

            WindowsSelfUpdateInstaller.LaunchUpdatePackageAndPrepareRestart(pkgPath);
            Application.Current.Exit();
        }
        catch (Exception ex)
        {
            _updatingApp = false;
            _updateStatus = $"アップデートに失敗しました: {ex.Message}";
            _updateSeverity = InfoBarSeverity.Error;
            Refresh();
        }
    }
}
