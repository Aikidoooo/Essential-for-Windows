using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.Core.Features.Subscriptions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 サブスク管理画面（左右対称 2列）：
/// 左ペイン: 7列の月間決済カレンダー（各決済日にサービスバッジ表示）
/// 右ペイン: 新規追加フォーム + 月次サマリー + 管理リスト
/// </summary>
public sealed class SubscriptionsView : UserControl
{
    private readonly SubscriptionStore _store = new();
    private readonly TextBox _nameBox = new() { Header = "サービス名", PlaceholderText = "例: Adobe CC" };
    private readonly NumberBox _yenBox = new() { Header = "月額 (円)", Value = 980, Minimum = 0, Maximum = 1_000_000 };
    private readonly NumberBox _dayBox = new() { Header = "決済日 (1-31)", Value = 1, Minimum = 1, Maximum = 31 };
    private readonly TextBlock _monthTitleBlock = new() { Style = FluentKit.ResourceStyle("EssentialSectionTitleStyle"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _monthTotalBlock = new() { Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle"), FontSize = 22 };
    private readonly Grid _calendarGrid = new() { ColumnSpacing = 4, RowSpacing = 4 };
    private readonly StackPanel _listPanel = new() { Spacing = 8 };
    private DateTime _displayMonth = new(DateTime.Now.Year, DateTime.Now.Month, 1);

    public SubscriptionsView(Action onBack)
    {
        var root = new StackPanel { Spacing = 20 };

        var monthNav = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children =
            {
                FluentKit.CreateSecondaryButton("前月", (_, _) => { _displayMonth = _displayMonth.AddMonths(-1); Refresh(); }),
                _monthTitleBlock,
                FluentKit.CreateSecondaryButton("翌月", (_, _) => { _displayMonth = _displayMonth.AddMonths(1); Refresh(); })
            }
        };
        root.Children.Add(FluentKit.CreateFeatureHeader("サブスク管理", onBack, monthNav));

        var leftCard = FluentKit.CreateWidgetCard("決済カレンダー", "\uE787", 0xFF8764B8u, _calendarGrid, _monthTotalBlock);

        var addFields = new Grid { ColumnSpacing = 8 };
        addFields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        addFields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        addFields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        addFields.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var addBtn = FluentKit.CreatePrimaryButton("追加", (_, _) => AddSubscription());
        addBtn.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(_nameBox, 0);
        Grid.SetColumn(_yenBox, 1);
        Grid.SetColumn(_dayBox, 2);
        Grid.SetColumn(addBtn, 3);
        addFields.Children.Add(_nameBox);
        addFields.Children.Add(_yenBox);
        addFields.Children.Add(_dayBox);
        addFields.Children.Add(addBtn);

        var rightBody = new StackPanel
        {
            Spacing = 14,
            Children = { addFields, new ScrollViewer { MaxHeight = 420, Content = _listPanel } }
        };
        var rightCard = FluentKit.CreateWidgetCard("登録サブスク一覧", "\uE8FD", 0xFF0078D4u, rightBody);

        var split = FluentKit.CreateTwoColumnGrid(leftCard, rightCard, 16);
        ProgressiveMotion.AnimateEntrance(split, 0);
        root.Children.Add(split);

        Content = FluentKit.WrapCenteredPage(root, 1140);
        Refresh();
    }

    private void AddSubscription()
    {
        if (string.IsNullOrWhiteSpace(_nameBox.Text)) return;
        var list = _store.Load();
        list.Add(new Subscription(
            Guid.NewGuid().ToString(),
            _nameBox.Text.Trim(),
            (long)Math.Max(0, _yenBox.Value),
            Math.Clamp((int)_dayBox.Value, 1, 31),
            DateOnly.FromDateTime(DateTime.Now)));
        _store.Save(list);
        _nameBox.Text = "";
        Refresh();
    }

    private void Refresh()
    {
        var list = _store.Load();
        var payments = list
            .Select(s => (Sub: s, PayDate: s.PaymentInMonth(_displayMonth.Year, _displayMonth.Month)))
            .ToList();
        long total = payments.Where(x => x.PayDate is not null).Sum(x => x.Sub.Yen);

        _monthTitleBlock.Text = _displayMonth.ToString("yyyy年MM月");
        _monthTotalBlock.Text = Subscription.FormatYen(total);

        BuildCalendar(payments);
        BuildList(payments);
    }

    private void BuildCalendar(List<(Subscription Sub, DateOnly? PayDate)> payments)
    {
        _calendarGrid.Children.Clear();
        _calendarGrid.ColumnDefinitions.Clear();
        _calendarGrid.RowDefinitions.Clear();

        for (int c = 0; c < 7; c++) _calendarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _calendarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int r = 0; r < 6; r++) _calendarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        string[] weekDays = ["日", "月", "火", "水", "木", "金", "土"];
        for (int c = 0; c < 7; c++)
        {
            var hdr = new TextBlock
            {
                Text = weekDays[c],
                HorizontalAlignment = HorizontalAlignment.Center,
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                Margin = new Thickness(0, 0, 0, 4)
            };
            Grid.SetRow(hdr, 0);
            Grid.SetColumn(hdr, c);
            _calendarGrid.Children.Add(hdr);
        }

        int daysInMonth = DateTime.DaysInMonth(_displayMonth.Year, _displayMonth.Month);
        int startCol = (int)_displayMonth.DayOfWeek;
        var today = DateOnly.FromDateTime(DateTime.Now);

        for (int day = 1; day <= daysInMonth; day++)
        {
            int slot = startCol + (day - 1);
            int row = 1 + (slot / 7);
            int col = slot % 7;

            var date = new DateOnly(_displayMonth.Year, _displayMonth.Month, day);
            var daySubs = payments.Where(p => p.PayDate == date).Select(p => p.Sub).ToList();
            bool isToday = date == today;

            var cellStack = new StackPanel { Spacing = 2 };
            cellStack.Children.Add(new TextBlock
            {
                Text = day.ToString(),
                FontSize = 11,
                FontWeight = isToday ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
                Style = FluentKit.ResourceStyle("EssentialCardTitleStyle")
            });

            if (daySubs.Count > 0)
            {
                long dayYen = daySubs.Sum(s => s.Yen);
                cellStack.Children.Add(FluentKit.CreateBadge($"¥{dayYen:N0}", 0xFF8764B8u));
            }

            var cell = FluentKit.CreateCard(cellStack, new Thickness(6), 4, secondary: daySubs.Count == 0);
            cell.MinHeight = 56;
            if (isToday)
            {
                cell.BorderThickness = new Thickness(1.5);
                cell.BorderBrush = FluentKit.ResourceBrush("EssentialAccentBrush");
            }
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, col);
            _calendarGrid.Children.Add(cell);
        }
    }

    private void BuildList(List<(Subscription Sub, DateOnly? PayDate)> payments)
    {
        _listPanel.Children.Clear();
        if (payments.Count == 0)
        {
            _listPanel.Children.Add(new TextBlock
            {
                Text = "登録されたサブスクはありません。",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
            });
            return;
        }

        for (int i = 0; i < payments.Count; i++)
        {
            var sub = payments[i].Sub;
            var payDate = payments[i].PayDate;
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = sub.Name, Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") },
                    new TextBlock
                    {
                        Text = payDate is null ? "開始前" : $"決済日: {payDate:yyyy-MM-dd}（毎月{sub.BillingDay}日）",
                        Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
                    }
                }
            };
            Grid.SetColumn(info, 0);

            var price = new TextBlock
            {
                Text = Subscription.FormatYen(sub.Yen),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 16,
                Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle")
            };
            Grid.SetColumn(price, 1);

            var delBtn = FluentKit.CreateSubtleButton("削除", (_, _) =>
            {
                var all = _store.Load();
                all.RemoveAll(x => x.Id == sub.Id);
                _store.Save(all);
                Refresh();
            });
            Grid.SetColumn(delBtn, 2);

            row.Children.Add(info);
            row.Children.Add(price);
            row.Children.Add(delBtn);

            _listPanel.Children.Add(FluentKit.CreateCard(row, new Thickness(12), 6, secondary: true));
        }
    }
}
