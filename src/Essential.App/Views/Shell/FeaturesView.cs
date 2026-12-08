using Essential.App.Navigation;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Essential.App.Views.Shell;

/// <summary>
/// WinUI 3 機能一覧画面：検索・カテゴリ別フィルタ・左右対称 2列カード表示を提供する。
/// </summary>
public sealed class FeaturesView : UserControl
{
    private readonly AppShellContext _shell;
    private readonly StackPanel _root = new() { Spacing = 20 };
    private readonly Grid _cardsGrid = new() { ColumnSpacing = 14, RowSpacing = 14 };
    private readonly StackPanel _categoryBar = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private string _query = "";
    private string _category = "すべて";
    private double _lastWidth;

    private static readonly Dictionary<FeatureRoute, string> Categories = new()
    {
        [FeatureRoute.Routine] = "生産性・ライフ",
        [FeatureRoute.Subscriptions] = "生産性・ライフ",
        [FeatureRoute.Schedule] = "生産性・ライフ",
        [FeatureRoute.Mannaka] = "生産性・ライフ",
        [FeatureRoute.Downloader] = "メディア・ツール・ゲーム",
        [FeatureRoute.LovePdf] = "メディア・ツール・ゲーム",
        [FeatureRoute.Files] = "メディア・ツール・ゲーム",
        [FeatureRoute.Scanner] = "メディア・ツール・ゲーム",
        [FeatureRoute.QrCreate] = "メディア・ツール・ゲーム",
        [FeatureRoute.Tuning] = "メディア・ツール・ゲーム",
        [FeatureRoute.Gzip] = "メディア・ツール・ゲーム",
        [FeatureRoute.MiniGame] = "メディア・ツール・ゲーム",
    };

    public FeaturesView(AppShellContext shell)
    {
        _shell = shell;

        var headerGrid = new Grid { ColumnSpacing = 16 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock
        {
            Text = "すべての機能",
            VerticalAlignment = VerticalAlignment.Center,
            Style = FluentKit.ResourceStyle("EssentialHeroTitleStyle")
        };
        Grid.SetColumn(title, 0);

        var searchBox = new TextBox
        {
            PlaceholderText = "機能名・用途で絞り込み",
            Width = 280,
            VerticalAlignment = VerticalAlignment.Center
        };
        searchBox.TextChanged += (_, _) =>
        {
            _query = searchBox.Text.Trim();
            Refresh();
        };
        Grid.SetColumn(searchBox, 1);

        headerGrid.Children.Add(title);
        headerGrid.Children.Add(searchBox);

        _root.Children.Add(headerGrid);
        _root.Children.Add(_categoryBar);
        _root.Children.Add(_cardsGrid);

        Content = FluentKit.WrapCenteredPage(_root, maxWidth: 1140, horizontalPadding: 32, verticalPadding: 24);
        SizeChanged += (_, _) =>
        {
            if (Math.Abs(ActualWidth - _lastWidth) >= 24)
            {
                _lastWidth = ActualWidth;
                Refresh();
            }
        };
        Refresh();
    }

    public void Refresh()
    {
        _categoryBar.Children.Clear();
        foreach (var cat in new[] { "すべて", "生産性・ライフ", "メディア・ツール・ゲーム" })
        {
            string c = cat;
            var btn = c == _category
                ? FluentKit.CreatePrimaryButton(c, (_, _) => { _category = c; Refresh(); })
                : FluentKit.CreateSecondaryButton(c, (_, _) => { _category = c; Refresh(); });
            _categoryBar.Children.Add(btn);
        }

        _cardsGrid.Children.Clear();
        _cardsGrid.ColumnDefinitions.Clear();
        _cardsGrid.RowDefinitions.Clear();

        var items = FeatureCatalog.BuildOrdered(FeatureCatalog.BuildSubscriptionSummary())
            .Where(f => (_category == "すべて" || (Categories.TryGetValue(f.Route, out var fc) && fc == _category)) &&
                        (string.IsNullOrEmpty(_query) ||
                         f.Title.Contains(_query, StringComparison.OrdinalIgnoreCase) ||
                         f.Subtitle.Contains(_query, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        double w = ActualWidth > 0 ? ActualWidth : 1200;
        int cols = w >= 780 ? 2 : 1;
        for (int c = 0; c < cols; c++) _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int rows = Math.Max(1, (int)Math.Ceiling(items.Count / (double)cols));
        for (int r = 0; r < rows; r++) _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        if (items.Count == 0)
        {
            var empty = FluentKit.CreateCard(new TextBlock
            {
                Text = "一致する機能が見つかりませんでした。",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            Grid.SetColumnSpan(empty, cols);
            _cardsGrid.Children.Add(empty);
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var feature = items[i];
            var accent = FluentKit.FromArgb(feature.AccentArgb);

            var row = new Grid { ColumnSpacing = 14 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconBox = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(30, accent.R, accent.G, accent.B)),
                Child = new FontIcon
                {
                    Glyph = feature.Glyph,
                    FontSize = 20,
                    Foreground = new SolidColorBrush(accent),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(iconBox, 0);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
            textStack.Children.Add(new TextBlock { Text = feature.Title, Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") });
            textStack.Children.Add(new TextBlock { Text = feature.Subtitle, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") });
            Grid.SetColumn(textStack, 1);

            var arrow = new FontIcon
            {
                Glyph = "\uE72A",
                FontSize = 12,
                Foreground = FluentKit.ResourceBrush("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(arrow, 2);

            row.Children.Add(iconBox);
            row.Children.Add(textStack);
            row.Children.Add(arrow);

            var card = FluentKit.CreateCard(row, new Thickness(16), 8);
            card.Tapped += (_, _) => _shell.OpenFeature(feature.Route);
            ProgressiveMotion.AttachInteractiveCard(card);
            ProgressiveMotion.AnimateEntrance(card, i % 6);

            bool isLastSingle = cols == 2 && items.Count % 2 == 1 && i == items.Count - 1;
            Grid.SetRow(card, i / cols);
            Grid.SetColumn(card, i % cols);
            if (isLastSingle) Grid.SetColumnSpan(card, 2);
            _cardsGrid.Children.Add(card);
        }
    }
}
