using Essential.App.Navigation;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.Core.Features.Routine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 日課画面：対称4列 KPI + 構造化新規登録フォーム + フィルタ切替 + チェックリスト。
/// </summary>
public sealed class RoutineView : UserControl
{
    private enum RoutineFilter { All, Pending, Completed }

    private readonly AppShellContext _shell;
    private readonly TaskStore _store = new();
    private readonly Grid _kpiGrid = new() { ColumnSpacing = 12 };
    private readonly TextBox _titleBox = new() { Header = "日課タイトル", PlaceholderText = "例: 英単語 15分" };
    private readonly ComboBox _repeatBox = new() { Header = "繰り返し", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TimePicker _timePicker = new() { Header = "予定時刻", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly NumberBox _xpBox = new() { Header = "報酬 XP", Value = 30, Minimum = 1, Maximum = 300 };
    private readonly StackPanel _filterRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _listPanel = new() { Spacing = 10 };
    private RoutineFilter _filter = RoutineFilter.All;

    public RoutineView(AppShellContext shell, Action onBack)
    {
        _shell = shell;
        var root = new StackPanel { Spacing = 20 };
        root.Children.Add(FluentKit.CreateFeatureHeader("日課", onBack, _filterRow));

        for (int c = 0; c < 4; c++) _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(_kpiGrid);

        _repeatBox.ItemsSource = Enum.GetValues<TaskRepeat>();
        _repeatBox.SelectedItem = TaskRepeat.Daily;

        var formGrid = new Grid { ColumnSpacing = 12 };
        formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.0, GridUnitType.Star) });
        formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });
        formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var addBtn = FluentKit.CreatePrimaryButton("追加", (_, _) => AddTask());
        addBtn.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(_titleBox, 0);
        Grid.SetColumn(_repeatBox, 1);
        Grid.SetColumn(_timePicker, 2);
        Grid.SetColumn(_xpBox, 3);
        Grid.SetColumn(addBtn, 4);
        formGrid.Children.Add(_titleBox);
        formGrid.Children.Add(_repeatBox);
        formGrid.Children.Add(_timePicker);
        formGrid.Children.Add(_xpBox);
        formGrid.Children.Add(addBtn);

        var addCard = FluentKit.CreateCard(formGrid, new Thickness(16), 8);
        ProgressiveMotion.AnimateEntrance(addCard, 0);

        root.Children.Add(addCard);
        root.Children.Add(_listPanel);
        Content = FluentKit.WrapCenteredPage(root, 1140);
        Refresh();
    }

    private void AddTask()
    {
        if (string.IsNullOrWhiteSpace(_titleBox.Text)) return;
        var today = DateTime.Today.Add(_timePicker.Time);
        var task = new ScheduledTask(
            Guid.NewGuid().ToString(),
            _titleBox.Text.Trim(),
            "",
            today,
            today.AddHours(1),
            Repeat: (TaskRepeat)(_repeatBox.SelectedItem ?? TaskRepeat.Daily),
            Xp: Math.Clamp((int)_xpBox.Value, 1, 300));

        var list = _store.Load();
        list.Add(task);
        _store.Save(list);
        _titleBox.Text = "";
        Refresh();
    }

    private void Refresh()
    {
        _filterRow.Children.Clear();
        foreach (var f in new (RoutineFilter Key, string Label)[]
        {
            (RoutineFilter.All, "すべて"),
            (RoutineFilter.Pending, "未完了"),
            (RoutineFilter.Completed, "完了済み")
        })
        {
            var k = f.Key;
            _filterRow.Children.Add(_filter == k
                ? FluentKit.CreatePrimaryButton(f.Label, (_, _) => { _filter = k; Refresh(); })
                : FluentKit.CreateSecondaryButton(f.Label, (_, _) => { _filter = k; Refresh(); }));
        }

        var tasks = _store.Load();
        var today = DateOnly.FromDateTime(DateTime.Now);
        string todayKey = today.ToString("yyyy-MM-dd");
        var now = DateTime.Now;

        int completedCount = tasks.Count(t => t.Completed.Contains(todayKey));
        int pendingCount = tasks.Count - completedCount;
        int remainingXp = tasks.Where(t => !t.Completed.Contains(todayKey)).Sum(t => t.Xp);

        _kpiGrid.Children.Clear();
        var kpis = new[]
        {
            FluentKit.CreateSymmetricMetricCard("登録数", $"{tasks.Count}", "全タスク", "\uE73E", 0xFF0078D4u),
            FluentKit.CreateSymmetricMetricCard("本日完了", $"{completedCount}", "達成済み", "\uE73D", 0xFF107C10u),
            FluentKit.CreateSymmetricMetricCard("未完了", $"{pendingCount}", "本日の残り", "\uE823", 0xFFD83B01u),
            FluentKit.CreateSymmetricMetricCard("残り報酬", $"+{remainingXp}", "獲得可能 XP", "\uE945", 0xFF8764B8u),
        };
        for (int c = 0; c < kpis.Length; c++)
        {
            Grid.SetColumn(kpis[c], c);
            _kpiGrid.Children.Add(kpis[c]);
        }

        _listPanel.Children.Clear();
        var visible = tasks.Where(t =>
        {
            bool done = t.Completed.Contains(todayKey);
            return _filter switch
            {
                RoutineFilter.Pending => !done,
                RoutineFilter.Completed => done,
                _ => true
            };
        }).ToList();

        if (visible.Count == 0)
        {
            _listPanel.Children.Add(FluentKit.CreateCard(new TextBlock
            {
                Text = "該当する日課はありません。",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                HorizontalAlignment = HorizontalAlignment.Center
            }, new Thickness(24), 8));
            return;
        }

        for (int i = 0; i < visible.Count; i++)
        {
            var t = visible[i];
            var occ = TaskSchedule.ListOccurrence(t, now);
            var status = occ?.GetStatus(now) ?? Essential.Core.Features.Routine.TaskStatus.Pending;
            bool doneToday = t.Completed.Contains(todayKey);

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cb = new CheckBox { IsChecked = doneToday, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            cb.Click += (_, _) =>
            {
                var (_, awarded) = _store.ToggleCompleted(t, today, _shell.ProgressStore);
                if (awarded) _shell.Notify($"+{t.Xp} XP を獲得しました");
                Refresh();
            };
            Grid.SetColumn(cb, 0);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            info.Children.Add(new TextBlock { Text = t.Title, Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") });
            info.Children.Add(new TextBlock
            {
                Text = $"{t.Repeat}  ·  {t.Start:HH:mm}  ·  {status}",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
            });
            Grid.SetColumn(info, 1);

            var xpBadge = FluentKit.CreateBadge($"+{t.Xp} XP", doneToday ? 0xFF107C10u : 0xFF0078D4u);
            xpBadge.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(xpBadge, 2);

            var delBtn = FluentKit.CreateSubtleButton("削除", (_, _) =>
            {
                var all = _store.Load();
                all.RemoveAll(x => x.Id == t.Id);
                _store.Save(all);
                Refresh();
            });
            Grid.SetColumn(delBtn, 3);

            row.Children.Add(cb);
            row.Children.Add(info);
            row.Children.Add(xpBadge);
            row.Children.Add(delBtn);

            var card = FluentKit.CreateCard(row, new Thickness(14), 8);
            ProgressiveMotion.AnimateEntrance(card, i % 6);
            _listPanel.Children.Add(card);
        }
    }
}
