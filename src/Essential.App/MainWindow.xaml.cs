using System.Diagnostics;
using System.Runtime.InteropServices;
using Essential.App.Navigation;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.App.Views.Features;
using Essential.App.Views.Profile;
using Essential.App.Views.Shell;
using Essential.Core.Platform;
using Essential.Core.Profile;
using Essential.Core.Update;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace Essential.App;

/// <summary>
/// Essential for Windows メインウィンドウ。
/// MicaAlt バックドロップ + WinUI 3 NavigationView（検索統合・折りたたみ左ナビ・戻るボタン）＋
/// 全11機能ルートを統括する。
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly AppShellContext _shell = new();
    private readonly Dictionary<string, NavigationViewItem> _navItemsByTag = new();

    private string _currentTag = "home";
    private FeatureRoute? _activeFeature;
    private HomeView? _homeView;
    private FeaturesView? _featuresView;
    private ProfileView? _profileView;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _updateToastTimer;
    private DispatcherTimer? _placementSaveTimer;
    private AppWindow? _appWindow;
    private WindowRect _lastRestoredRect = new(0, 0, WindowPlacementPolicy.DefaultWidth, WindowPlacementPolicy.DefaultHeight);
    private bool _isMaximized;
    private bool _placementInitialized;
    private int _updateToastEpoch;
    private BitmapImage? _cachedLightIcon;
    private BitmapImage? _cachedDarkIcon;
    private bool _lastAppliedDark;
    private bool _iconInitialized;
    private bool _suppressNavSelection;

    public MainWindow()
    {
        InitializeComponent();

        var hwnd = WindowNative.GetWindowHandle(this);
        Win32PlatformHelper.MainWindowHwnd = hwnd;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        ConfigureWindowPlacement(hwnd);
        TryConfigureMicaBackdrop();

        BuildNavigationItems();

        _shell.StateChanged += OnShellStateChanged;
        _shell.OpenFeatureRequested += OpenFeature;
        _shell.OpenProfileRequested += () => NavigateToShellTag("profile");
        _shell.NotificationBannerRequested += ShowToast;
        ProgressiveMotion.SpeedMultiplier = _shell.AppearanceStore.GetFloat("motion_speed_scale", 1.0f);

        RootHostGrid.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape && _activeFeature is not null)
            {
                CloseFeature();
                e.Handled = true;
            }
        };

        ApplyTheme();

        MainNav.PaneOpened += (_, _) => QueueNavIndicatorUpdate(animate: false);
        MainNav.PaneClosed += (_, _) => QueueNavIndicatorUpdate(animate: false);
        MainNav.DisplayModeChanged += (_, _) => QueueNavIndicatorUpdate(animate: false);
        SizeChanged += (_, _) => QueueNavIndicatorUpdate(animate: false);

        // ウィンドウ表示を最優先し、初期ホーム構築と起動時更新チェックを次フレームへ逃がす
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            NavigateToShellTag("home");
            QueueNavIndicatorUpdate(animate: false);
            if (App.StartupGzipInputPaths is { Count: > 0 } startupPaths)
            {
                _shell.PendingGzipInputPaths = startupPaths;
                OpenFeature(FeatureRoute.Gzip);
            }
            else
            {
                var args = Environment.GetCommandLineArgs();
                for (int i = 1; i + 1 < args.Length; i++)
                {
                    if (string.Equals(args[i], "--gzip", StringComparison.OrdinalIgnoreCase))
                    {
                        _shell.PendingGzipInputPaths = [args[i + 1]];
                        OpenFeature(FeatureRoute.Gzip);
                        break;
                    }
                }
            }
            _ = Task.Run(async () =>
            {
                bool hasUpdateFlag = false;
                try { hasUpdateFlag = WindowsSelfUpdateInstaller.ConsumePendingUpdateRewardFlag(); } catch { }
                try
                {
                    bool awarded = _shell.ProgressStore.AwardSemanticAppUpdate(UpdatePolicy.CurrentAppVersion, hasUpdateFlag);
                    if (awarded)
                    {
                        ShowToast($"+{AppProgressStore.UpdateRewardXp:N0} XP を獲得しました（アプリ更新報酬）");
                    }
                }
                catch { }
                try { WindowsSelfUpdateInstaller.CleanupUpdateArtifacts(); } catch { }
                if (_shell.CheckUpdatesOnStartup)
                {
                    try
                    {
                        var res = await new GitHubUpdateRepository()
                            .CheckForUpdateAsync(UpdatePolicy.CurrentAppVersion);
                        if (res.Status == UpdateCheckStatus.UpdateAvailable && res.Release is { } rel)
                        {
                            _shell.PendingAvailableRelease = rel;
                            DispatcherQueue.TryEnqueue(() => ShowUpdateToast(rel));
                        }
                    }
                    catch { }
                }
            });
        });
    }

    private void BuildNavigationItems()
    {
        MainNav.MenuItems.Clear();
        MainNav.FooterMenuItems.Clear();
        _navItemsByTag.Clear();

        var homeItem = CreateNavItem("ホーム", "\uE80F", "home");
        var featuresItem = CreateNavItem("すべての機能", "\uE80A", "features");
        MainNav.MenuItems.Add(homeItem);
        MainNav.MenuItems.Add(featuresItem);
        MainNav.MenuItems.Add(new NavigationViewItemSeparator());

        var featuresByRoute = FeatureCatalog.BuildOrdered().ToDictionary(f => f.Route);

        void AddGroup(string groupTitle, string groupGlyph, FeatureRoute[] routes)
        {
            var parent = new NavigationViewItem
            {
                Content = groupTitle,
                Icon = new FontIcon { Glyph = groupGlyph },
                SelectsOnInvoked = false,
                IsExpanded = true
            };
            foreach (var r in routes)
            {
                if (!featuresByRoute.TryGetValue(r, out var meta)) continue;
                var sub = CreateNavItem(meta.Title, meta.Glyph, $"feature:{meta.RequestId}");
                parent.MenuItems.Add(sub);
            }
            MainNav.MenuItems.Add(parent);
        }

        AddGroup("生産性・ライフ", "\uE73E",
        [
            FeatureRoute.Routine,
            FeatureRoute.Subscriptions,
            FeatureRoute.Schedule,
            FeatureRoute.Mannaka
        ]);

        AddGroup("メディア・ツール・ゲーム", "\uE8B7",
        [
            FeatureRoute.Downloader,
            FeatureRoute.LovePdf,
            FeatureRoute.Files,
            FeatureRoute.Scanner,
            FeatureRoute.QrCreate,
            FeatureRoute.Tuning,
            FeatureRoute.Gzip,
            FeatureRoute.MiniGame
        ]);

        var profileItem = CreateNavItem("プロフィール・設定", "\uE77B", "profile");
        MainNav.FooterMenuItems.Add(profileItem);
    }

    private NavigationViewItem CreateNavItem(string title, string glyph, string tag)
    {
        var item = new NavigationViewItem
        {
            Content = title,
            Icon = new FontIcon { Glyph = glyph },
            Tag = tag
        };
        item.Loaded += (_, _) =>
        {
            if (ReferenceEquals(MainNav.SelectedItem, item))
            {
                HideBuiltInSelectionIndicator(item);
                UpdateNavSmoothIndicator(animate: false);
            }
        };
        _navItemsByTag[tag] = item;
        return item;
    }

    private static void HideBuiltInSelectionIndicator(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Name == "SelectionIndicator")
            {
                fe.Opacity = 0;
                fe.Width = 0;
                fe.Height = 0;
                fe.Visibility = Visibility.Collapsed;
                continue;
            }
            HideBuiltInSelectionIndicator(child);
        }
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var nested = FindVisualDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private bool _hasPlacedNavIndicator;

    private void QueueNavIndicatorUpdate(bool animate)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () => UpdateNavSmoothIndicator(animate));
    }

    private void UpdateNavSmoothIndicator(bool animate)
    {
        try
        {
            if (MainNav.DisplayMode == NavigationViewDisplayMode.Minimal && !MainNav.IsPaneOpen)
            {
                NavSmoothIndicator.Opacity = 0;
                return;
            }
            if (MainNav.SelectedItem is not NavigationViewItem selectedItem)
            {
                NavSmoothIndicator.Opacity = 0;
                return;
            }

            HideBuiltInSelectionIndicator(selectedItem);
            FrameworkElement target = (FrameworkElement?)FindVisualDescendant<NavigationViewItemPresenter>(selectedItem) ?? selectedItem;
            if (target.ActualHeight <= 0 || target.XamlRoot is null) return;

            Point origin = target.TransformToVisual(NavIndicatorOverlay).TransformPoint(new Point(0, 0));
            double x = 4.0;
            double y = origin.Y + (target.ActualHeight - NavSmoothIndicator.Height) * 0.5;
            if (y < 0) return;

            NavSmoothIndicator.Opacity = 1;
            bool shouldAnimate = animate && _hasPlacedNavIndicator;
            _hasPlacedNavIndicator = true;
            ProgressiveMotion.AnimateTranslation(NavSmoothIndicator, (float)x, (float)y, shouldAnimate, periodMs: 66.0, dampingRatio: 0.84f);
        }
        catch { }
    }

    /// <summary>
    /// ウィンドウの起動時配置を決定する。
    /// Windows (STARTUPINFO / 前回位置・サイズ・最大化・マルチモニター境界 / カスケード) に従い、
    /// 保存済み配置が存在しない初回起動時は作業領域の中央へ配置する。
    /// </summary>
    private void ConfigureWindowPlacement(IntPtr hwnd)
    {
        try
        {
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            GetStartupInfoW(out var startupInfo);
            const int StartfUseShowWindow = 0x00000001;
            const int StartfUseSize = 0x00000002;
            const int StartfUsePosition = 0x00000004;
            const short SwShowNormal = 1;
            const short SwShowMinimized = 2;
            const short SwShowMaximized = 3;
            const short SwShowMinNoActive = 7;

            bool hasShowCmd = (startupInfo.dwFlags & StartfUseShowWindow) != 0;
            bool hasExplicitPos = (startupInfo.dwFlags & StartfUsePosition) != 0;
            bool hasExplicitSize = (startupInfo.dwFlags & StartfUseSize) != 0;

            var prefs = _shell.AppearanceStore;
            bool hasSaved = prefs.GetBool("window_placement_saved", false);
            int cascadeSteps = CountOtherEssentialInstances();

            WindowRect targetRect;
            if (hasExplicitPos || hasExplicitSize)
            {
                var display = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                var wa = display.WorkArea;
                var centered = WindowPlacementPolicy.ComputeCenteredRect(new WindowRect(wa.X, wa.Y, wa.Width, wa.Height));
                int reqX = hasExplicitPos ? startupInfo.dwX : centered.X;
                int reqY = hasExplicitPos ? startupInfo.dwY : centered.Y;
                int reqW = hasExplicitSize && startupInfo.dwXSize > 0 ? startupInfo.dwXSize : centered.Width;
                int reqH = hasExplicitSize && startupInfo.dwYSize > 0 ? startupInfo.dwYSize : centered.Height;
                targetRect = WindowPlacementPolicy.ClampToWorkArea(
                    new WindowRect(reqX, reqY, reqW, reqH),
                    new WindowRect(wa.X, wa.Y, wa.Width, wa.Height),
                    cascadeSteps);
            }
            else if (!hasSaved)
            {
                // 初回起動時: 現在の作業領域の中央へ既定サイズで配置する
                var display = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                var wa = display.WorkArea;
                targetRect = WindowPlacementPolicy.ComputeCenteredRect(new WindowRect(wa.X, wa.Y, wa.Width, wa.Height));
            }
            else
            {
                int sx = prefs.GetInt("window_x", 0);
                int sy = prefs.GetInt("window_y", 0);
                int sw = prefs.GetInt("window_w", WindowPlacementPolicy.DefaultWidth);
                int sh = prefs.GetInt("window_h", WindowPlacementPolicy.DefaultHeight);
                var candidate = new RectInt32(sx, sy, Math.Max(WindowPlacementPolicy.MinWidth, sw), Math.Max(WindowPlacementPolicy.MinHeight, sh));
                var display = DisplayArea.GetFromRect(candidate, DisplayAreaFallback.Nearest);
                var wa = display.WorkArea;
                targetRect = WindowPlacementPolicy.ClampToWorkArea(
                    new WindowRect(sx, sy, sw, sh),
                    new WindowRect(wa.X, wa.Y, wa.Width, wa.Height),
                    cascadeSteps);
            }

            _appWindow.MoveAndResize(new RectInt32(targetRect.X, targetRect.Y, targetRect.Width, targetRect.Height));
            _lastRestoredRect = targetRect;

            bool savedMax = hasSaved && prefs.GetBool("window_maximized", false);
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                if (hasShowCmd && startupInfo.wShowWindow == SwShowMaximized)
                {
                    _isMaximized = true;
                    presenter.Maximize();
                }
                else if (hasShowCmd && (startupInfo.wShowWindow == SwShowMinimized || startupInfo.wShowWindow == SwShowMinNoActive))
                {
                    _isMaximized = savedMax;
                    presenter.Minimize();
                }
                else if (savedMax && (!hasShowCmd || startupInfo.wShowWindow != SwShowNormal))
                {
                    _isMaximized = true;
                    presenter.Maximize();
                }
                else
                {
                    _isMaximized = false;
                }
            }

            _appWindow.Changed += OnAppWindowChanged;
            Closed += OnMainWindowClosed;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _placementInitialized = true;
            });
        }
        catch { }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!_placementInitialized || (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange))
        {
            return;
        }

        QueueNavIndicatorUpdate(animate: false);

        if (sender.Presenter is OverlappedPresenter presenter)
        {
            if (presenter.State == OverlappedPresenterState.Minimized)
            {
                return;
            }

            if (presenter.State == OverlappedPresenterState.Maximized)
            {
                _isMaximized = true;
            }
            else if (presenter.State == OverlappedPresenterState.Restored)
            {
                _isMaximized = false;
                var pos = sender.Position;
                var sz = sender.Size;
                if (sz.Width >= WindowPlacementPolicy.MinWidth && sz.Height >= WindowPlacementPolicy.MinHeight)
                {
                    _lastRestoredRect = new WindowRect(pos.X, pos.Y, sz.Width, sz.Height);
                }
            }
        }

        ScheduleSaveWindowPlacement();
    }

    private void ScheduleSaveWindowPlacement()
    {
        if (_placementSaveTimer is null)
        {
            _placementSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _placementSaveTimer.Tick += (_, _) =>
            {
                _placementSaveTimer.Stop();
                SaveWindowPlacement();
            };
        }
        _placementSaveTimer.Stop();
        _placementSaveTimer.Start();
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        _placementSaveTimer?.Stop();
        SaveWindowPlacement();
    }

    private void SaveWindowPlacement()
    {
        try
        {
            if (_appWindow is not null && _appWindow.Presenter is OverlappedPresenter presenter)
            {
                if (presenter.State == OverlappedPresenterState.Maximized)
                {
                    _isMaximized = true;
                }
                else if (presenter.State == OverlappedPresenterState.Restored)
                {
                    _isMaximized = false;
                    var pos = _appWindow.Position;
                    var sz = _appWindow.Size;
                    if (sz.Width >= WindowPlacementPolicy.MinWidth && sz.Height >= WindowPlacementPolicy.MinHeight)
                    {
                        _lastRestoredRect = new WindowRect(pos.X, pos.Y, sz.Width, sz.Height);
                    }
                }
            }

            _shell.AppearanceStore.Edit(e =>
            {
                e.PutBool("window_placement_saved", true)
                    .PutInt("window_x", _lastRestoredRect.X)
                    .PutInt("window_y", _lastRestoredRect.Y)
                    .PutInt("window_w", _lastRestoredRect.Width)
                    .PutInt("window_h", _lastRestoredRect.Height)
                    .PutBool("window_maximized", _isMaximized);
            });
        }
        catch { }
    }

    private static int CountOtherEssentialInstances()
    {
        try
        {
            int curPid = Environment.ProcessId;
            int others = 0;
            foreach (var p in Process.GetProcessesByName("Essential"))
            {
                try
                {
                    if (p.Id != curPid && p.MainWindowHandle != IntPtr.Zero)
                    {
                        others++;
                    }
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
            return Math.Min(others, 4);
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern void GetStartupInfoW(out STARTUPINFOW lpStartupInfo);

    private void TryConfigureMicaBackdrop()
    {
        try
        {
            if (MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            }
            else if (DesktopAcrylicController.IsSupported())
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }
        }
        catch { }
    }

    private void OnShellStateChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyTheme();
            if (_activeFeature is null)
            {
                if (_currentTag == "home") _homeView?.Refresh();
                else if (_currentTag == "features") _featuresView?.Refresh();
                else if (_currentTag == "profile") _profileView?.Refresh(animateEntrance: false);
            }
        });
    }

    private void ApplyTheme()
    {
        bool dark = _shell.IsDarkTheme;
        RootHostGrid.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        NavSmoothIndicator.Background = new SolidColorBrush(dark
            ? Color.FromArgb(255, 76, 194, 255)
            : Color.FromArgb(255, 0, 103, 192));

        try
        {
            if (!_iconInitialized || _lastAppliedDark != dark)
            {
                _lastAppliedDark = dark;
                _iconInitialized = true;
                var cached = dark ? _cachedDarkIcon : _cachedLightIcon;
                if (cached is null)
                {
                    string iconFile = dark ? "essential_icon_dark.png" : "essential_icon.png";
                    string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "themes", iconFile);
                    if (!File.Exists(iconPath))
                    {
                        iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "themes", "essential_icon.png");
                    }
                    if (File.Exists(iconPath))
                    {
                        cached = new BitmapImage
                        {
                            DecodePixelWidth = 40,
                            UriSource = new Uri(iconPath)
                        };
                        if (dark) _cachedDarkIcon = cached;
                        else _cachedLightIcon = cached;
                    }
                }
                if (cached is not null) TitleBarAppIcon.Source = cached;
            }
        }
        catch { }

        try
        {
            var windowId = Win32Interop.GetWindowIdFromWindow(Win32PlatformHelper.MainWindowHwnd);
            var titleBar = AppWindow.GetFromWindowId(windowId).TitleBar;
            if (titleBar is not null)
            {
                titleBar.ButtonForegroundColor = dark ? Colors.White : Color.FromArgb(255, 24, 24, 24);
                titleBar.ButtonHoverForegroundColor = dark ? Colors.White : Colors.Black;
                titleBar.ButtonHoverBackgroundColor = dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(16, 0, 0, 0);
                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            }
        }
        catch { }
    }

    private void NavigateToShellTag(string tag)
    {
        bool enteringFromElsewhere = _activeFeature is not null || !string.Equals(_currentTag, tag, StringComparison.Ordinal);
        _activeFeature = null;
        _currentTag = tag;
        MainNav.IsBackEnabled = false;

        bool wasCached;
        UIElement view;
        switch (tag)
        {
            case "features":
                wasCached = _featuresView is not null;
                view = _featuresView ??= new FeaturesView(_shell);
                if (wasCached) _featuresView!.Refresh();
                break;
            case "profile":
                wasCached = _profileView is not null;
                view = _profileView ??= new ProfileView(_shell);
                if (wasCached) _profileView!.Refresh(animateEntrance: enteringFromElsewhere);
                break;
            default:
                wasCached = _homeView is not null;
                view = _homeView ??= new HomeView(_shell);
                if (wasCached) _homeView!.Refresh();
                break;
        }

        SelectNavItem(tag);
        PageContentHost.Content = view;
        if (!wasCached || enteringFromElsewhere)
        {
            ProgressiveMotion.AnimatePageEnter(view, forward: false);
        }
    }

    private void SelectNavItem(string tag)
    {
        if (_navItemsByTag.TryGetValue(tag, out var item))
        {
            if (!ReferenceEquals(MainNav.SelectedItem, item))
            {
                _suppressNavSelection = true;
                MainNav.SelectedItem = item;
                _suppressNavSelection = false;
            }
            QueueNavIndicatorUpdate(animate: true);
        }
    }

    private void OpenFeature(FeatureRoute route)
    {
        _activeFeature = route;
        MainNav.IsBackEnabled = true;

        var meta = FeatureCatalog.BuildOrdered().FirstOrDefault(f => f.Route == route);
        if (meta is not null)
        {
            SelectNavItem($"feature:{meta.RequestId}");
        }

        UIElement view = route switch
        {
            FeatureRoute.Downloader => new DownloaderView(_shell, CloseFeature),
            FeatureRoute.Scanner => new ScannerView(_shell, CloseFeature),
            FeatureRoute.QrCreate => new QrCreateView(CloseFeature),
            FeatureRoute.Schedule => new ScheduleView(CloseFeature),
            FeatureRoute.Files => new FilesView(CloseFeature),
            FeatureRoute.MiniGame => new MiniGameView(_shell, CloseFeature),
            FeatureRoute.Routine => new RoutineView(_shell, CloseFeature),
            FeatureRoute.Mannaka => new MannakaView(CloseFeature),
            FeatureRoute.Subscriptions => new SubscriptionsView(CloseFeature),
            FeatureRoute.Tuning => new TuningView(CloseFeature),
            FeatureRoute.LovePdf => new LovePdfView(CloseFeature),
            FeatureRoute.Gzip => new GzipView(_shell, CloseFeature),
            _ => new DownloaderView(_shell, CloseFeature)
        };

        PageContentHost.Content = view;
        ProgressiveMotion.AnimatePageEnter(view, forward: true);
    }

    private void CloseFeature() => NavigateToShellTag(_currentTag);

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavSelection) return;
        QueueNavIndicatorUpdate(animate: true);
        if (args.SelectedItemContainer is NavigationViewItem item && item.Tag is string tag)
        {
            if (tag is "home" or "features" or "profile")
            {
                NavigateToShellTag(tag);
            }
            else if (tag.StartsWith("feature:", StringComparison.Ordinal))
            {
                string reqId = tag["feature:".Length..];
                var meta = FeatureCatalog.BuildOrdered().FirstOrDefault(f => f.RequestId == reqId);
                if (meta is not null) OpenFeature(meta.Route);
            }
        }
    }

    private void OnNavBackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
    {
        if (_activeFeature is not null)
        {
            CloseFeature();
        }
    }

    private void OnFeatureSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            string q = sender.Text.Trim();
            sender.ItemsSource = FeatureCatalog.BuildOrdered()
                .Where(f => string.IsNullOrEmpty(q) ||
                            f.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            f.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Title)
                .ToList();
        }
    }

    private void OnFeatureSearchSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        string chosen = args.SelectedItem?.ToString() ?? "";
        var meta = FeatureCatalog.BuildOrdered().FirstOrDefault(f => f.Title == chosen);
        if (meta is not null)
        {
            sender.Text = "";
            OpenFeature(meta.Route);
        }
    }

    private void OnFeatureSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string q = (args.ChosenSuggestion?.ToString() ?? args.QueryText).Trim();
        var meta = FeatureCatalog.BuildOrdered().FirstOrDefault(f =>
            f.Title.Equals(q, StringComparison.OrdinalIgnoreCase) ||
            f.Title.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (meta is not null)
        {
            sender.Text = "";
            OpenFeature(meta.Route);
        }
    }

    private void ShowToast(string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ToastInfoBar.Message = message;
            ToastInfoBar.Severity = InfoBarSeverity.Success;
            ToastInfoBar.IsOpen = true;
            ProgressiveMotion.AnimateEntrance(ToastInfoBar, 0, 12f);

            if (_toastTimer is null)
            {
                _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
                _toastTimer.Tick += (_, _) =>
                {
                    _toastTimer.Stop();
                    ToastInfoBar.IsOpen = false;
                };
            }
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    /// <summary>
    /// 新しいバージョンが検出された際に右下へ 5 秒間だけ自動消滅する更新通知を表示する。
    /// </summary>
    private void ShowUpdateToast(AppReleaseInfo release)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _updateToastEpoch++;
            int epoch = _updateToastEpoch;

            UpdateToastTitle.Text = $"新しいバージョン {release.TagName}";
            string sizeLabel = release.AssetSizeBytes > 0
                ? $"{release.AssetSizeBytes / 1_000_000.0:F1} MB · 設定から更新できます"
                : "GitHub Releases に公開されています";
            UpdateToastDetail.Text = sizeLabel;

            UpdateToastCard.Visibility = Visibility.Visible;
            ProgressiveMotion.AnimateEntrance(UpdateToastCard, 0, offsetY: 16f, offsetX: 0f);
            ProgressiveMotion.AnimateLinearScaleXCountdown(UpdateToastCountdownFill, TimeSpan.FromSeconds(5));

            if (_updateToastTimer is null)
            {
                _updateToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _updateToastTimer.Tick += (_, _) =>
                {
                    _updateToastTimer.Stop();
                    HideUpdateToast(_updateToastEpoch);
                };
            }
            _updateToastTimer.Stop();
            _updateToastTimer.Start();
        });
    }

    private void HideUpdateToast(int? expectedEpoch = null)
    {
        _updateToastTimer?.Stop();
        if (UpdateToastCard.Visibility != Visibility.Visible) return;

        int epoch = expectedEpoch ?? _updateToastEpoch;
        ProgressiveMotion.AnimateDismissSlideOut(UpdateToastCard, offsetX: 0f, offsetY: 14f, onCompleted: () =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_updateToastEpoch == epoch)
                {
                    UpdateToastCard.Visibility = Visibility.Collapsed;
                }
            });
        });
    }

    private void OnUpdateToastCloseClicked(object sender, RoutedEventArgs e)
    {
        _updateToastEpoch++;
        HideUpdateToast(_updateToastEpoch);
    }

    private void OnUpdateToastOpenClicked(object sender, RoutedEventArgs e)
    {
        _updateToastEpoch++;
        HideUpdateToast(_updateToastEpoch);
        NavigateToShellTag("profile");
    }
}
