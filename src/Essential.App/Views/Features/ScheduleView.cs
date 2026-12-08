using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.App.UI.Platform;
using Essential.Core.Features.Schedule;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 行程表ジェネレーター画面（左右対称 2列）：
/// 左ペイン: 旅行基本情報と TXT / PDF / PNG 出力
/// 右ペイン: 構造化された行程ブロック（追加・削除可能）
/// </summary>
public sealed class ScheduleView : UserControl
{
    private readonly TextBox _titleBox = new() { Header = "タイトル", PlaceholderText = "春の京都旅行" };
    private readonly TextBox _purposeBox = new() { Header = "目的", PlaceholderText = "観光・移動計画" };
    private readonly TextBox _placeBox = new() { Header = "集合場所", PlaceholderText = "東京駅 八重洲中央口" };
    private readonly CalendarDatePicker _startPicker = new() { Header = "開始日", Date = DateTimeOffset.Now, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CalendarDatePicker _endPicker = new() { Header = "終了日", Date = DateTimeOffset.Now, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _attendeesBox = new() { Header = "参加者（カンマ・読点区切り）", PlaceholderText = "田中, 佐藤" };
    private readonly TextBox _notesBox = new() { Header = "メモ", AcceptsReturn = true, MinHeight = 84 };
    private readonly StackPanel _entriesPanel = new() { Spacing = 12 };
    private readonly List<(TextBox Dep, TextBox Arr, TextBox Dur, TextBox Ori, TextBox Way, TextBox Dst, TextBox Det, Border Card)> _entryInputs = [];
    private readonly InfoBar _statusBar = FluentKit.CreateStatusInfoBar();

    public ScheduleView(Action onBack)
    {
        var root = new StackPanel { Spacing = 20 };
        root.Children.Add(FluentKit.CreateFeatureHeader("行程表ジェネレーター", onBack));

        var dateGrid = FluentKit.CreateTwoColumnGrid(_startPicker, _endPicker, 12);

        var exportGrid = new Grid { ColumnSpacing = 8 };
        exportGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        exportGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        exportGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var pdfBtn = FluentKit.CreatePrimaryButton("PDF 出力", async (_, _) => await ExportAsync("pdf"));
        var pngBtn = FluentKit.CreateSecondaryButton("PNG 出力", async (_, _) => await ExportAsync("png"));
        var txtBtn = FluentKit.CreateSecondaryButton("TXT 出力", async (_, _) => await ExportAsync("txt"));
        foreach (var b in new[] { pdfBtn, pngBtn, txtBtn }) b.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(pdfBtn, 0); Grid.SetColumn(pngBtn, 1); Grid.SetColumn(txtBtn, 2);
        exportGrid.Children.Add(pdfBtn);
        exportGrid.Children.Add(pngBtn);
        exportGrid.Children.Add(txtBtn);

        var leftCard = FluentKit.CreateWidgetCard("基本情報と書き出し", "\uE787", 0xFFCA5010u, new StackPanel
        {
            Spacing = 12,
            Children = { _titleBox, _purposeBox, _placeBox, dateGrid, _attendeesBox, _notesBox, exportGrid, _statusBar }
        });

        AddEntryRow();
        var addEntryBtn = FluentKit.CreatePrimaryButton("行程を追加", (_, _) => AddEntryRow());
        var rightCard = FluentKit.CreateWidgetCard(
            "行程タイムライン",
            "\uE8FD",
            0xFF0078D4u,
            new ScrollViewer { MaxHeight = 560, Content = _entriesPanel },
            addEntryBtn);

        var split = FluentKit.CreateTwoColumnGrid(leftCard, rightCard, 16, 1.0, 1.15);
        ProgressiveMotion.AnimateEntrance(split, 0);
        root.Children.Add(split);

        Content = FluentKit.WrapCenteredPage(root, 1140);
    }

    private void AddEntryRow()
    {
        var dep = new TextBox { Header = "出発", PlaceholderText = "09:00" };
        var arr = new TextBox { Header = "到着", PlaceholderText = "11:15" };
        var dur = new TextBox { Header = "所要", PlaceholderText = "2時間15分" };
        var ori = new TextBox { Header = "出発地", PlaceholderText = "東京" };
        var way = new TextBox { Header = "経由地", PlaceholderText = "名古屋" };
        var dst = new TextBox { Header = "目的地", PlaceholderText = "京都" };
        var det = new TextBox { Header = "メモ・乗車便など", PlaceholderText = "のぞみ号 自由席" };

        var timeGrid = new Grid { ColumnSpacing = 8 };
        timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(dep, 0); Grid.SetColumn(arr, 1); Grid.SetColumn(dur, 2);
        timeGrid.Children.Add(dep); timeGrid.Children.Add(arr); timeGrid.Children.Add(dur);

        var routeGrid = new Grid { ColumnSpacing = 8 };
        routeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        routeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        routeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(ori, 0); Grid.SetColumn(way, 1); Grid.SetColumn(dst, 2);
        routeGrid.Children.Add(ori); routeGrid.Children.Add(way); routeGrid.Children.Add(dst);

        var detailRow = new Grid { ColumnSpacing = 8 };
        detailRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        detailRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(det, 0);

        Border? card = null;
        var tuple = (dep, arr, dur, ori, way, dst, det, (Border)null!);
        var removeBtn = FluentKit.CreateSubtleButton("削除", (_, _) =>
        {
            if (_entryInputs.Count <= 1 || card is null) return;
            _entryInputs.RemoveAll(x => ReferenceEquals(x.Card, card));
            _entriesPanel.Children.Remove(card);
        });
        removeBtn.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(removeBtn, 1);
        detailRow.Children.Add(det);
        detailRow.Children.Add(removeBtn);

        card = FluentKit.CreateCard(new StackPanel
        {
            Spacing = 10,
            Children = { timeGrid, routeGrid, detailRow }
        }, new Thickness(12), 6, secondary: true);

        tuple = (dep, arr, dur, ori, way, dst, det, card);
        _entryInputs.Add(tuple);
        _entriesPanel.Children.Add(card);
    }

    private ScheduleData BuildData()
    {
        var attendees = _attendeesBox.Text.Split([',', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var entries = _entryInputs.Select(e => new ScheduleEntry(
            e.Dep.Text, e.Arr.Text, e.Dur.Text, e.Ori.Text,
            e.Way.Text.Split([',', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            e.Dst.Text, e.Det.Text)).ToList();

        return new ScheduleData(
            _titleBox.Text,
            _purposeBox.Text,
            _placeBox.Text,
            _startPicker.Date?.ToString("yyyy-MM-dd") ?? "",
            _endPicker.Date?.ToString("yyyy-MM-dd") ?? "",
            attendees,
            _notesBox.Text,
            entries);
    }

    private async Task ExportAsync(string ext)
    {
        var data = BuildData();
        string title = string.IsNullOrWhiteSpace(data.Title) ? "Essential_Schedule" : data.Title;
        var path = await Win32PlatformHelper.PickSaveFileAsync(title, $"{ext.ToUpperInvariant()} ファイル", $".{ext}");
        if (path is null) return;

        try
        {
            switch (ext)
            {
                case "txt": ScheduleDocumentGenerator.WriteText(path, data); break;
                case "png": ScheduleDocumentGenerator.WriteImage(path, data); break;
                default: ScheduleDocumentGenerator.WritePdf(path, data); break;
            }
            FluentKit.SetInfoBar(_statusBar, $"書き出しました: {path}", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error);
        }
    }
}
