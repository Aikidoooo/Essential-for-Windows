using Essential.App.Navigation;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.Core.Features.Downloader;
using Essential.Core.Features.Routine;
using Essential.Core.Features.Scanner;
using Essential.Core.Features.Subscriptions;
using Essential.Core.Productivity;
using Essential.Core.Profile;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI;

namespace Essential.App.Views.Shell;

/// <summary>
/// WinUI 3 ホーム画面（全11機能対応・左右対称）。
/// 上部3カード（アプリレベル・今月の固定費・残りのタスク）＋ 2×2 ライブウィジェット
/// （クイックダウンローダー・クイックQRメーカー・日課トラッカー・サブスク決済予定）＋ 均等ワークスペースグリッドを提供する。
/// </summary>
public sealed class HomeView : UserControl
{
    private readonly AppShellContext _shell;
    private readonly StackPanel _rootStack;
    private readonly Grid _kpiGrid = new() { ColumnSpacing = 16, RowSpacing = 16 };
    private readonly Grid _widgetsGrid = new() { ColumnSpacing = 16, RowSpacing = 16 };
    private readonly StackPanel _workspaceHost = new() { Spacing = 12 };

    private List<FeatureMetadata> _orderedFeatures = [];
    private bool _reorderMode;
    private double _lastWidth;

    private EnergyFlowSnapshot? _cachedFlow;
    private AppLevel _cachedLevel = AppLevelCalculator.CalculateAppLevel(0);
    private int _cachedXp;
    private IReadOnlyList<ScheduledTask> _cachedTasks = [];
    private IReadOnlyList<Subscription> _cachedSubs = [];

    public HomeView(AppShellContext shell)
    {
        _shell = shell;
        _rootStack = new StackPanel { Spacing = 24 };

        var scroll = FluentKit.WrapCenteredPage(_rootStack, maxWidth: 1140, horizontalPadding: 32, verticalPadding: 24);
        SizeChanged += (_, _) => OnViewSizeChanged();
        Content = scroll;

        Refresh(scroll);
    }

    private void OnViewSizeChanged()
    {
        if (Math.Abs(ActualWidth - _lastWidth) < 24) return;
        _lastWidth = ActualWidth;
        RebuildKpiGrid();
        RebuildWidgetsGrid();
        RebuildWorkspaceGrid();
    }

    private void ReloadSnapshotOnce()
    {
        _cachedTasks = new TaskStore().Load();
        _cachedSubs = new SubscriptionStore().Load();

        var today = DateOnly.FromDateTime(DateTime.Now);
        int totalToday = 0, completedToday = 0;
        foreach (var t in _cachedTasks)
        {
            if (TaskSchedule.OccurrencesOn(t, today).Count > 0)
            {
                totalToday++;
                if (t.Completed.Contains(today.ToString("yyyy-MM-dd"))) completedToday++;
            }
        }
        var now = DateTime.Now;
        double monthYen = _cachedSubs.Where(s => s.PaymentInMonth(now.Year, now.Month) is not null).Sum(s => s.Yen);
        _cachedXp = _shell.ProgressStore.LoadXp();
        _cachedLevel = AppLevelCalculator.CalculateAppLevel(_cachedXp);
        _cachedFlow = ProductivityFlowEngine.Compute(
            completedToday, totalToday, 0, _cachedXp, _cachedLevel.Level, _cachedLevel.Progress, monthYen, 0);
    }

    public void Refresh(ScrollViewer? hostScroll = null)
    {
        ReloadSnapshotOnce();
        _rootStack.Children.Clear();
        var shortcutMeta = FeatureCatalog.BuildOrdered().First(f => f.Route == _shell.HomeShortcut);
        var flow = _cachedFlow!;

        // 1. 対称トップヘッダー（画像なし）
        var topHeader = new Grid { ColumnSpacing = 16 };
        topHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftTitle = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        leftTitle.Children.Add(new TextBlock
        {
            Text = "ホーム",
            Style = FluentKit.ResourceStyle("EssentialHeroTitleStyle")
        });
        leftTitle.Children.Add(new TextBlock
        {
            Text = $"{DateTime.Now:yyyy年MM月dd日 (ddd)}",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
        });
        Grid.SetColumn(leftTitle, 0);

        var rightActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        rightActions.Children.Add(FluentKit.CreateSecondaryButton(shortcutMeta.Title, (_, _) => _shell.OpenFeature(shortcutMeta.Route)));
        rightActions.Children.Add(_reorderMode
            ? FluentKit.CreatePrimaryButton("配置を完了", (_, _) => { _reorderMode = false; Refresh(); })
            : FluentKit.CreateSecondaryButton("並び替え", (_, _) => { _reorderMode = true; Refresh(); }));
        Grid.SetColumn(rightActions, 1);

        topHeader.Children.Add(leftTitle);
        topHeader.Children.Add(rightActions);
        ProgressiveMotion.AnimateEntrance(topHeader, 0);
        if (hostScroll is not null) ProgressiveMotion.AttachScrollLinkedHeader(hostScroll, topHeader);
        _rootStack.Children.Add(topHeader);

        // 2. 対称 3列 KPI 行（アプリレベル / 今月の固定費 / 残りのタスク）
        RebuildKpiGrid();
        _rootStack.Children.Add(_kpiGrid);

        // 3. 左右対称 2×2 インタラクティブ・ライブウィジェット
        _rootStack.Children.Add(new TextBlock
        {
            Text = "ウィジェット",
            Style = FluentKit.ResourceStyle("EssentialSectionTitleStyle")
        });
        RebuildWidgetsGrid();
        _rootStack.Children.Add(_widgetsGrid);

        // 4. 左右対称 ワークスペース (全11機能: 4 + 4 + 3 対称行)
        _rootStack.Children.Add(new TextBlock
        {
            Text = "ワークスペース",
            Style = FluentKit.ResourceStyle("EssentialSectionTitleStyle")
        });
        string subSummary = _cachedSubs.Count == 0
            ? "月額と決済日をカレンダーで確認"
            : $"{Subscription.FormatYen((long)flow.MonthlySubscriptionYen)}／月 · {_cachedSubs.Count}件";
        _orderedFeatures = FeatureCatalog.BuildOrdered(subSummary).ToList();
        _rootStack.Children.Add(_workspaceHost);
        RebuildWorkspaceGrid();
    }

    private void RebuildKpiGrid()
    {
        if (_cachedFlow is null) ReloadSnapshotOnce();
        var flow = _cachedFlow!;
        _kpiGrid.Children.Clear();
        _kpiGrid.ColumnDefinitions.Clear();
        _kpiGrid.RowDefinitions.Clear();

        double w = ActualWidth > 0 ? ActualWidth : 1200;
        int cols = w >= 860 ? 3 : 1;
        for (int c = 0; c < cols; c++) _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int rows = (int)Math.Ceiling(3.0 / cols);
        for (int r = 0; r < rows; r++) _kpiGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Auto) });

        var cards = new FrameworkElement[]
        {
            BuildAppLevelKpiCard(),
            BuildFixedCostKpiCard(flow.MonthlySubscriptionYen),
            BuildRemainingTasksKpiCard()
        };

        for (int i = 0; i < cards.Length; i++)
        {
            int r = i / cols, c = i % cols;
            cards[i].VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetRow(cards[i], r);
            Grid.SetColumn(cards[i], c);
            ProgressiveMotion.AnimateSpatialStagger(cards[i], r, c);
            _kpiGrid.Children.Add(cards[i]);
        }
    }

    private Border BuildAppLevelKpiCard()
    {
        var level = _cachedLevel;
        int totalXp = _cachedXp;
        bool isMax = level.Level >= AppLevelCalculator.MaxAppLevel;
        double ratio = isMax ? 1.0 : Math.Clamp(level.Progress, 0.0, 1.0);
        int pct = (int)Math.Round(ratio * 100.0);

        var head = CreateKpiHeaderRow("アプリレベル", "\uE945", 0xFF107C10u);

        var figure = new TextBlock
        {
            Text = $"LV {level.Level}",
            Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle"),
            FontSize = 26,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(figure, FontNumeralAlignment.Tabular);

        var pctBadge = FluentKit.CreateBadge(isMax ? "MAX" : $"{pct}%", 0xFF107C10u);
        pctBadge.VerticalAlignment = VerticalAlignment.Center;

        var metricRow = new Grid { ColumnSpacing = 8 };
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metricRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(figure, 0);
        Grid.SetColumn(pctBadge, 1);
        metricRow.Children.Add(figure);
        metricRow.Children.Add(pctBadge);

        var levelBar = BuildGlassPillBar(ratio, Color.FromArgb(255, 16, 124, 16), Color.FromArgb(255, 45, 200, 108), height: 12);

        int remainingXp = Math.Max(0, level.PointsForNextLevel - level.PointsInLevel);
        var caption = new TextBlock
        {
            Text = isMax
                ? $"累計 {totalXp:N0} XP"
                : $"次のレベルまであと {remainingXp:N0} XP（{level.PointsInLevel:N0} / {level.PointsForNextLevel:N0}）",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var stack = new StackPanel
        {
            Spacing = 10,
            Children = { head, metricRow, levelBar, caption }
        };
        var card = FluentKit.CreateCard(stack, new Thickness(16), 8);
        card.Tapped += (_, _) => _shell.OpenFeature(FeatureRoute.MiniGame);
        ProgressiveMotion.AttachInteractiveCard(card, 0.980f);
        return card;
    }

    private Border BuildFixedCostKpiCard(double monthlyYen)
    {
        var head = CreateKpiHeaderRow("今月の固定費", "\uE787", 0xFF8764B8u);
        var figure = new TextBlock
        {
            Text = $"¥{monthlyYen:N0}",
            Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle"),
            FontSize = 26
        };
        Typography.SetNumeralAlignment(figure, FontNumeralAlignment.Tabular);

        var bar = BuildGlassPillBar(Math.Clamp(monthlyYen / 30000.0, 0.0, 1.0), Color.FromArgb(255, 118, 86, 184), Color.FromArgb(255, 168, 134, 235), height: 8);
        var caption = new TextBlock
        {
            Text = $"{_cachedSubs.Count} 件を管理中",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
            MaxLines = 1
        };

        var stack = new StackPanel
        {
            Spacing = 10,
            Children = { head, figure, bar, caption }
        };
        var card = FluentKit.CreateCard(stack, new Thickness(16), 8);
        card.Tapped += (_, _) => _shell.OpenFeature(FeatureRoute.Subscriptions);
        ProgressiveMotion.AttachInteractiveCard(card, 0.980f);
        return card;
    }

    private Border BuildRemainingTasksKpiCard()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var summary = TaskSchedule.SelectRemainingTasks(_cachedTasks, today, maxPreview: 2);

        var head = CreateKpiHeaderRow("残りのタスク", "\uE73E", 0xFF0078D4u);
        var countText = new TextBlock
        {
            Text = $"あと {summary.RemainingCount} 個",
            Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle"),
            FontSize = 24
        };
        Typography.SetNumeralAlignment(countText, FontNumeralAlignment.Tabular);

        var itemsStack = new StackPanel { Spacing = 6 };
        if (summary.TopTasks.Count == 0)
        {
            itemsStack.Children.Add(new TextBlock
            {
                Text = _cachedTasks.Count == 0 ? "登録されたタスクはありません" : "今日のタスクはすべて完了です",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                MaxLines = 1
            });
        }
        else
        {
            foreach (var task in summary.TopTasks)
            {
                string tag = FormatTaskRepeatLabel(task.Repeat);
                uint tagColor = task.Repeat == TaskRepeat.Daily ? 0xFF0078D4u : 0xFF038387u;
                var badge = FluentKit.CreateBadge(tag, tagColor);
                badge.Padding = new Thickness(6, 2, 6, 2);
                badge.VerticalAlignment = VerticalAlignment.Center;

                var title = new TextBlock
                {
                    Text = task.Title,
                    Style = FluentKit.ResourceStyle("EssentialCardTitleStyle"),
                    FontSize = 12,
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };

                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(badge, 0);
                Grid.SetColumn(title, 1);
                row.Children.Add(badge);
                row.Children.Add(title);
                itemsStack.Children.Add(row);
            }
        }

        var stack = new StackPanel
        {
            Spacing = 8,
            Children = { head, countText, itemsStack }
        };
        var card = FluentKit.CreateCard(stack, new Thickness(16), 8);
        card.Tapped += (_, _) => _shell.OpenFeature(FeatureRoute.Routine);
        ProgressiveMotion.AttachInteractiveCard(card, 0.980f);
        return card;
    }

    private static Grid CreateKpiHeaderRow(string label, string glyph, uint accentArgb)
    {
        var accent = FluentKit.FromArgb(accentArgb);
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labelBlock = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
        };
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 14,
            Foreground = new SolidColorBrush(accent),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(labelBlock, 0);
        Grid.SetColumn(icon, 1);
        head.Children.Add(labelBlock);
        head.Children.Add(icon);
        return head;
    }

    private static Border BuildGlassPillBar(double ratio, Color startColor, Color endColor, double height)
    {
        double clamped = Math.Clamp(ratio, 0.0, 1.0);
        double radius = height * 0.5;
        var trackGrid = new Grid { Height = height };

        if (clamped > 0.0)
        {
            double visibleRatio = Math.Max(0.03, clamped);
            trackGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(visibleRatio, GridUnitType.Star) });
            trackGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0, 1.0 - visibleRatio), GridUnitType.Star) });

            var fillBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                {
                    new GradientStop { Color = startColor, Offset = 0.0 },
                    new GradientStop { Color = endColor, Offset = 1.0 }
                }
            };
            var fillBar = new Border
            {
                CornerRadius = new CornerRadius(radius),
                Background = fillBrush,
                BorderBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)),
                BorderThickness = new Thickness(0, 0.75, 0, 0)
            };
            Grid.SetColumn(fillBar, 0);
            trackGrid.Children.Add(fillBar);
        }

        return new Border
        {
            Height = height,
            CornerRadius = new CornerRadius(radius),
            Background = new SolidColorBrush(Color.FromArgb(34, 128, 128, 128)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = trackGrid
        };
    }

    private static string FormatTaskRepeatLabel(TaskRepeat repeat) => repeat switch
    {
        TaskRepeat.Daily => "デイリー",
        TaskRepeat.Weekdays => "平日",
        TaskRepeat.Weekly => "毎週",
        TaskRepeat.Monthly => "毎月",
        TaskRepeat.Yearly => "毎年",
        TaskRepeat.Custom => "定期",
        _ => "単発"
    };

    private void RebuildWidgetsGrid()
    {
        _widgetsGrid.Children.Clear();
        _widgetsGrid.ColumnDefinitions.Clear();
        _widgetsGrid.RowDefinitions.Clear();

        double w = ActualWidth > 0 ? ActualWidth : 1200;
        int cols = w >= 860 ? 2 : 1;
        for (int c = 0; c < cols; c++) _widgetsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var widgets = new FrameworkElement[]
        {
            BuildQuickDownloaderWidget(),
            BuildQuickQrWidget(),
            BuildRoutineWidget(),
            BuildSubscriptionsWidget()
        };

        int rows = (int)Math.Ceiling(widgets.Length / (double)cols);
        for (int r = 0; r < rows; r++) _widgetsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < widgets.Length; i++)
        {
            int r = i / cols, c = i % cols;
            widgets[i].VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetRow(widgets[i], r);
            Grid.SetColumn(widgets[i], c);
            ProgressiveMotion.AnimateSpatialStagger(widgets[i], r, c);
            _widgetsGrid.Children.Add(widgets[i]);
        }
    }

    private Border BuildRoutineWidget()
    {
        var store = new TaskStore();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var body = new StackPanel { Spacing = 10 };

        var quickInput = new TextBox { PlaceholderText = "新しい日課をすぐ追加", HorizontalAlignment = HorizontalAlignment.Stretch };
        var addRow = new Grid { ColumnSpacing = 8 };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(quickInput, 0);
        var addBtn = FluentKit.CreatePrimaryButton("追加", (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(quickInput.Text)) return;
            var all = store.Load();
            var start = DateTime.Today.AddHours(9);
            all.Add(new ScheduledTask(Guid.NewGuid().ToString(), quickInput.Text.Trim(), "", start, start.AddHours(1), Repeat: TaskRepeat.Daily, Xp: 20));
            store.Save(all);
            Refresh();
        });
        Grid.SetColumn(addBtn, 1);
        addRow.Children.Add(quickInput);
        addRow.Children.Add(addBtn);
        body.Children.Add(addRow);

        var tasks = _cachedTasks.Take(4).ToList();
        if (tasks.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "登録されている日課はありません。上の欄から追加できます。",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                Margin = new Thickness(0, 8, 0, 0)
            });
        }
        else
        {
            foreach (var task in tasks)
            {
                var t = task;
                bool done = t.Completed.Contains(today.ToString("yyyy-MM-dd"));
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var cb = new CheckBox { Content = t.Title, IsChecked = done, MinWidth = 0 };
                cb.Click += (_, _) =>
                {
                    var (_, awarded) = store.ToggleCompleted(t, today, _shell.ProgressStore);
                    if (awarded) _shell.Notify($"+{t.Xp} XP を獲得しました");
                    Refresh();
                };
                Grid.SetColumn(cb, 0);

                var badge = FluentKit.CreateBadge($"+{t.Xp} XP", done ? 0xFF107C10u : 0xFF0078D4u);
                badge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(badge, 1);

                row.Children.Add(cb);
                row.Children.Add(badge);
                body.Children.Add(row);
            }
        }

        return FluentKit.CreateWidgetCard("日課トラッカー", "\uE73E", 0xFF038387u, body, null, "管理", () => _shell.OpenFeature(FeatureRoute.Routine));
    }

    private Border BuildSubscriptionsWidget()
    {
        var store = new SubscriptionStore();
        var subs = _cachedSubs;
        var now = DateTime.Now;
        var body = new StackPanel { Spacing = 10 };

        var nameBox = new TextBox { PlaceholderText = "サービス名" };
        var yenBox = new NumberBox { PlaceholderText = "金額", Minimum = 0, Maximum = 999999, Value = 980 };
        var dayBox = new NumberBox { PlaceholderText = "日", Minimum = 1, Maximum = 31, Value = 1 };

        var quickAdd = new Grid { ColumnSpacing = 6 };
        quickAdd.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        quickAdd.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        quickAdd.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });
        quickAdd.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(nameBox, 0);
        Grid.SetColumn(yenBox, 1);
        Grid.SetColumn(dayBox, 2);
        var addBtn = FluentKit.CreatePrimaryButton("登録", (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text)) return;
            var all = store.Load();
            all.Add(new Subscription(Guid.NewGuid().ToString(), nameBox.Text.Trim(), (long)Math.Max(0, yenBox.Value), Math.Clamp((int)dayBox.Value, 1, 31), DateOnly.FromDateTime(now)));
            store.Save(all);
            Refresh();
        });
        Grid.SetColumn(addBtn, 3);
        quickAdd.Children.Add(nameBox);
        quickAdd.Children.Add(yenBox);
        quickAdd.Children.Add(dayBox);
        quickAdd.Children.Add(addBtn);
        body.Children.Add(quickAdd);

        var upcoming = subs
            .Select(s => (Sub: s, Pay: s.PaymentInMonth(now.Year, now.Month)))
            .Where(x => x.Pay is not null)
            .OrderBy(x => x.Pay)
            .Take(3)
            .ToList();

        if (upcoming.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "今月の登録済みサブスクはありません。",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        else
        {
            foreach (var item in upcoming)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var title = new TextBlock
                {
                    Text = $"{item.Sub.Name}  ({item.Pay:MM/dd})",
                    VerticalAlignment = VerticalAlignment.Center,
                    Style = FluentKit.ResourceStyle("EssentialCardTitleStyle")
                };
                var cost = new TextBlock
                {
                    Text = Subscription.FormatYen(item.Sub.Yen),
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 14,
                    Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle")
                };
                Grid.SetColumn(title, 0);
                Grid.SetColumn(cost, 1);
                row.Children.Add(title);
                row.Children.Add(cost);
                body.Children.Add(row);
            }
        }

        return FluentKit.CreateWidgetCard("サブスク・決済予定", "\uE787", 0xFF8764B8u, body, null, "カレンダー", () => _shell.OpenFeature(FeatureRoute.Subscriptions));
    }

    private Border BuildQuickQrWidget()
    {
        var inputBox = new TextBox
        {
            PlaceholderText = "URL や文字列を入力して即生成",
            AcceptsReturn = true,
            Height = 76,
            TextWrapping = TextWrapping.Wrap
        };
        var qrImg = new Image { Width = 104, Height = 104 };
        SKBitmap? currentBmp = null;

        void UpdateQr()
        {
            currentBmp?.Dispose();
            currentBmp = null;
            if (string.IsNullOrWhiteSpace(inputBox.Text))
            {
                qrImg.Source = null;
                return;
            }
            try
            {
                currentBmp = QrCodeService.GenerateQrBitmap(inputBox.Text, 320);
                qrImg.Source = Win32PlatformHelper.ToWriteableBitmap(currentBmp);
            }
            catch { }
        }
        inputBox.TextChanged += (_, _) => UpdateQr();

        var saveBtn = FluentKit.CreatePrimaryButton("PNG保存", async (_, _) =>
        {
            if (currentBmp is null) return;
            var outPath = await Win32PlatformHelper.PickSaveFileAsync($"Essential_QR_{DateTime.Now:yyyyMMdd_HHmm}", "PNG画像", ".png");
            if (outPath is null) return;
            using var img = SKImage.FromBitmap(currentBmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(outPath, data.ToArray());
            _shell.Notify("QRコードを保存しました");
        });
        saveBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

        var leftCol = new StackPanel { Spacing = 8, Children = { inputBox, saveBtn } };
        var qrFrame = new Border
        {
            Width = 116,
            Height = 116,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            BorderBrush = FluentKit.ResourceBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = qrImg
        };

        var split = new Grid { ColumnSpacing = 12 };
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(qrFrame, 1);
        split.Children.Add(leftCol);
        split.Children.Add(qrFrame);

        return FluentKit.CreateWidgetCard("クイック QR メーカー", "\uED14", 0xFF0078D4u, split, null, "全画面", () => _shell.OpenFeature(FeatureRoute.QrCreate));
    }

    private Border BuildQuickDownloaderWidget()
    {
        var urlBox = new TextBox { PlaceholderText = "https:// (YouTube / X / Instagram / TikTok 等)" };
        var pasteBtn = new Button
        {
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = FluentKit.ResourceStyle("EssentialSecondaryActionButtonStyle"),
            Content = new FontIcon { Glyph = "\uE77F", FontSize = 14 }
        };
        ToolTipService.SetToolTip(pasteBtn, "クリップボードから貼り付け");
        ProgressiveMotion.AttachPressSpring(pasteBtn, 0.96f);
        pasteBtn.Click += async (_, _) =>
        {
            try
            {
                var dp = Clipboard.GetContent();
                if (dp.Contains(StandardDataFormats.Text))
                {
                    string text = (await dp.GetTextAsync()).Trim();
                    if (!string.IsNullOrEmpty(text)) urlBox.Text = text;
                }
            }
            catch { }
        };

        var urlRow = new Grid { ColumnSpacing = 6 };
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(urlBox, 0);
        Grid.SetColumn(pasteBtn, 1);
        urlRow.Children.Add(urlBox);
        urlRow.Children.Add(pasteBtn);

        var typeBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        typeBox.ItemsSource = new[] { "Video", "Audio", "Image", "GIF" };
        typeBox.SelectedIndex = 0;

        var prog = new ProgressBar { Maximum = 100, Value = 0, Visibility = Visibility.Collapsed };
        var status = new TextBlock { Text = "1080p / mp4 / H.264 / 60fps 固定で保存", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };

        Button goBtn = null!;
        typeBox.SelectionChanged += (_, _) =>
        {
            if (typeBox.SelectedIndex == 2)
            {
                goBtn.Content = "画像検索を開く";
                status.Text = "Image は公開画像を検索した後にのみダウンロードできます";
            }
            else if (typeBox.SelectedIndex == 3)
            {
                goBtn.Content = "GIF保存";
                status.Text = "画質: 最高固定 · 形式: GIF 固定";
            }
            else
            {
                goBtn.Content = "保存開始";
                status.Text = typeBox.SelectedIndex == 0 ? "1080p / mp4 / H.264 / 60fps 固定で保存" : "Audio (192kbps / mp3) で保存";
            }
        };

        goBtn = FluentKit.CreatePrimaryButton("保存開始", async (_, _) =>
        {
            if (typeBox.SelectedIndex == 2)
            {
                _shell.OpenFeature(FeatureRoute.Downloader);
                return;
            }
            if (string.IsNullOrWhiteSpace(urlBox.Text)) { status.Text = "URLを入力してください。"; return; }
            prog.Visibility = Visibility.Visible;
            prog.IsIndeterminate = true;
            status.Text = "取得中...";
            try
            {
                var type = typeBox.SelectedIndex switch
                {
                    1 => DownloadMediaType.Audio,
                    3 => DownloadMediaType.Gif,
                    _ => DownloadMediaType.Video
                };
                var selection = new DownloaderSelection(
                    Url: urlBox.Text,
                    MediaType: type,
                    VideoResolution: VideoResolution.P1080,
                    VideoFormat: VideoFormat.Mp4,
                    AudioQuality: AudioQuality.High,
                    AudioFormat: AudioFormat.Mp3,
                    ImageQuality: ImageQuality.P4K,
                    ImageFormat: ImageFormat.Png);
                var p = new Progress<DownloadProgressInfo>(info =>
                {
                    if (info.Progress is { } ratio) { prog.IsIndeterminate = false; prog.Value = ratio * 100.0; }
                    status.Text = info.Message;
                });
                var files = await new YtDlpDownloadEngine().DownloadAsync(selection, p, YtDlpDownloadEngine.DefaultOutputDirectory);
                prog.IsIndeterminate = false;
                prog.Value = 100;
                status.Text = $"完了: {string.Join(", ", files.Select(Path.GetFileName))}";
            }
            catch (Exception ex)
            {
                prog.Visibility = Visibility.Collapsed;
                status.Text = ex.Message;
            }
        });

        var actionGrid = new Grid { ColumnSpacing = 8 };
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(typeBox, 0);
        Grid.SetColumn(goBtn, 1);
        actionGrid.Children.Add(typeBox);
        actionGrid.Children.Add(goBtn);

        var body = new StackPanel { Spacing = 8, Children = { urlRow, actionGrid, prog, status } };
        return FluentKit.CreateWidgetCard("クイックダウンローダー", "\uE896", 0xFFD83B01u, body, null, "詳細", () => _shell.OpenFeature(FeatureRoute.Downloader));
    }

    private void RebuildWorkspaceGrid()
    {
        if (_orderedFeatures.Count == 0) return;
        _workspaceHost.Children.Clear();

        double w = ActualWidth > 0 ? ActualWidth : 1200;
        // 11機能を左右対称に配置：広幅時は (4 + 4 + 3)、狭幅時は (2 + 2 + 2 + 2 + 3) でどの行も全幅均等
        int[] rowCounts = w >= 880 ? [4, 4, 3] : [2, 2, 2, 2, 3];
        int offset = 0;
        for (int rowIdx = 0; rowIdx < rowCounts.Length && offset < _orderedFeatures.Count; rowIdx++)
        {
            int count = Math.Min(rowCounts[rowIdx], _orderedFeatures.Count - offset);
            var rowGrid = new Grid { ColumnSpacing = 12 };
            for (int c = 0; c < count; c++)
            {
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var tile = BuildWorkspaceTile(_orderedFeatures[offset + c], offset + c);
                Grid.SetColumn(tile, c);
                ProgressiveMotion.AnimateSpatialStagger(tile, rowIdx, c);
                rowGrid.Children.Add(tile);
            }
            _workspaceHost.Children.Add(rowGrid);
            offset += count;
        }
    }

    private Border BuildWorkspaceTile(FeatureMetadata feature, int idx)
    {
        var accent = FluentKit.FromArgb(feature.AccentArgb);

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(32, accent.R, accent.G, accent.B)),
            Child = new FontIcon
            {
                Glyph = feature.Glyph,
                FontSize = 17,
                Foreground = new SolidColorBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconBox, 0);
        topRow.Children.Add(iconBox);

        if (_reorderMode)
        {
            var movePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            var leftBtn = new Button { Content = "←", Padding = new Thickness(8, 2, 8, 2), IsEnabled = idx > 0 };
            leftBtn.Click += (_, _) => MoveFeature(idx, idx - 1);
            var rightBtn = new Button { Content = "→", Padding = new Thickness(8, 2, 8, 2), IsEnabled = idx < _orderedFeatures.Count - 1 };
            rightBtn.Click += (_, _) => MoveFeature(idx, idx + 1);
            movePanel.Children.Add(leftBtn);
            movePanel.Children.Add(rightBtn);
            Grid.SetColumn(movePanel, 2);
            topRow.Children.Add(movePanel);
        }

        var textStack = new StackPanel { Spacing = 3 };
        textStack.Children.Add(new TextBlock { Text = feature.Title, Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") });
        textStack.Children.Add(new TextBlock { Text = feature.Subtitle, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), MaxLines = 1 });

        var tileContent = new Grid { RowSpacing = 12 };
        tileContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        tileContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(topRow, 0);
        Grid.SetRow(textStack, 1);
        tileContent.Children.Add(topRow);
        tileContent.Children.Add(textStack);

        var card = FluentKit.CreateCard(tileContent, new Thickness(14), 8);
        card.Height = 118;
        if (!_reorderMode)
        {
            card.Tapped += (_, _) => _shell.OpenFeature(feature.Route);
            ProgressiveMotion.AttachInteractiveCard(card, 0.978f);
        }
        return card;
    }

    private void MoveFeature(int from, int to)
    {
        if (from < 0 || to < 0 || from >= _orderedFeatures.Count || to >= _orderedFeatures.Count) return;
        var item = _orderedFeatures[from];
        _orderedFeatures.RemoveAt(from);
        _orderedFeatures.Insert(to, item);
        FeatureCatalog.SaveOrder(_orderedFeatures.Select(f => f.Route));
        RebuildWorkspaceGrid();
    }
}
