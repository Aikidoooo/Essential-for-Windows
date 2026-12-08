using System.Collections.Concurrent;
using Essential.App.UI.Motion;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Essential.App.UI.Fluent;

/// <summary>
/// WinUI 3 Fluent Design System 2 準拠の共通 UI ビルダー群。
/// 左右対称レイアウト、等幅数値 KPI、ネイティブ Accent/Default/Subtle ボタン、
/// 構造化されたライブウィジェットコンテナを提供する。
/// </summary>
public static class FluentKit
{
    public static Border CreateCard(UIElement child, Thickness? padding = null, double radius = 8, bool secondary = false)
    {
        var styleKey = secondary ? "EssentialFluentSecondaryCardStyle" : "EssentialFluentCardStyle";
        var border = new Border
        {
            Style = ResourceStyle(styleKey),
            CornerRadius = new CornerRadius(radius),
            Padding = padding ?? new Thickness(16),
            BorderThickness = new Thickness(1.5),
            Child = child,
        };

        if (border.Style is null)
        {
            string bgKey = secondary ? "EssentialCardSecondaryFillBrush" : "EssentialCardFillBrush";
            if (Application.Current.Resources.TryGetValue(bgKey, out var bg) && bg is Brush bgBrush)
                border.Background = bgBrush;
            else
                border.Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x25, 0x28, 0x30));

            if (Application.Current.Resources.TryGetValue("EssentialCardStrokeBrush", out var stroke) && stroke is Brush strokeBrush)
                border.BorderBrush = strokeBrush;
            else
                border.BorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        }

        return border;
    }

    public static Border CreateWidgetCard(
        string title,
        string glyph,
        uint accentArgb,
        UIElement body,
        FrameworkElement? headerRight = null,
        string? openLabel = null,
        Action? onOpen = null)
    {
        var accent = FromArgb(accentArgb);

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(34, accent.R, accent.G, accent.B)),
            Child = new FontIcon
            {
                Glyph = glyph,
                FontSize = 14,
                Foreground = new SolidColorBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconBox, 0);

        var titleBlock = new TextBlock
        {
            Text = title,
            VerticalAlignment = VerticalAlignment.Center,
            Style = ResourceStyle("EssentialCardTitleStyle")
        };
        Grid.SetColumn(titleBlock, 1);

        header.Children.Add(iconBox);
        header.Children.Add(titleBlock);

        if (headerRight is not null || onOpen is not null)
        {
            var rightStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (headerRight is not null) rightStack.Children.Add(headerRight);
            if (onOpen is not null)
            {
                var openBtn = CreateSubtleButton(openLabel ?? "開く", (_, _) => onOpen());
                openBtn.Padding = new Thickness(8, 4, 8, 4);
                openBtn.MinHeight = 28;
                openBtn.FontSize = 12;
                rightStack.Children.Add(openBtn);
            }
            Grid.SetColumn(rightStack, 2);
            header.Children.Add(rightStack);
        }

        var divider = new Border
        {
            Height = 1,
            Background = ResourceBrush("DividerStrokeColorDefaultBrush") ?? new SolidColorBrush(Color.FromArgb(24, 128, 128, 128)),
            Margin = new Thickness(0, 10, 0, 12)
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid.SetRow(header, 0);
        Grid.SetRow(divider, 1);
        Grid.SetRow((FrameworkElement)body, 2);

        root.Children.Add(header);
        root.Children.Add(divider);
        root.Children.Add(body);

        var card = CreateCard(root, new Thickness(16), 8);
        ProgressiveMotion.AttachHoverGlowRim(card);
        return card;
    }

    public static Border CreateSymmetricMetricCard(
        string label,
        string figure,
        string detail,
        string glyph,
        uint accentArgb,
        Action? onTap = null,
        double? progressRatio = null)
    {
        var accent = FromArgb(accentArgb);
        var stack = new StackPanel { Spacing = 8 };

        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labelBlock = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Style = ResourceStyle("EssentialMutedCaptionStyle")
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

        var figureBlock = new TextBlock
        {
            Text = figure,
            Style = ResourceStyle("EssentialTabularMetricStyle")
        };

        var footer = new StackPanel { Spacing = 4 };
        if (progressRatio is { } ratio)
        {
            var bar = new ProgressBar
            {
                Value = 0,
                Maximum = 100.0,
                Height = 4,
                CornerRadius = new CornerRadius(2)
            };
            ProgressiveMotion.AnimateProgressValue(bar, Math.Clamp(ratio * 100.0, 0.0, 100.0));
            footer.Children.Add(bar);
        }
        footer.Children.Add(new TextBlock
        {
            Text = detail,
            Style = ResourceStyle("EssentialMutedCaptionStyle")
        });

        stack.Children.Add(head);
        stack.Children.Add(figureBlock);
        stack.Children.Add(footer);

        var card = CreateCard(stack, new Thickness(16), 8);
        if (onTap is not null)
        {
            card.Tapped += (_, _) => onTap();
            ProgressiveMotion.AttachInteractiveCard(card, 0.980f);
        }
        else
        {
            ProgressiveMotion.AttachHoverGlowRim(card);
        }
        return card;
    }

    public static Button CreatePrimaryButton(string text, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Content = text,
            Style = ResourceStyle("EssentialPrimaryActionButtonStyle")
        };
        btn.Click += onClick;
        ProgressiveMotion.AttachPressSpring(btn, 0.982f);
        return btn;
    }

    public static Button CreateSecondaryButton(string text, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Content = text,
            Style = ResourceStyle("EssentialSecondaryActionButtonStyle")
        };
        btn.Click += onClick;
        ProgressiveMotion.AttachPressSpring(btn, 0.982f);
        return btn;
    }

    public static Button CreateSubtleButton(string text, RoutedEventHandler? onClick = null)
    {
        var btn = new Button
        {
            Content = text,
            Style = ResourceStyle("EssentialSubtleActionButtonStyle")
        };
        if (onClick is not null) btn.Click += onClick;
        ProgressiveMotion.AttachPressSpring(btn, 0.982f);
        return btn;
    }

    public static Border CreateBadge(string text, uint accentArgb)
    {
        var accent = FromArgb(accentArgb);
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Background = new SolidColorBrush(Color.FromArgb(30, accent.R, accent.G, accent.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(72, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(accent)
            }
        };
    }

    public static Grid CreateFeatureHeader(string title, Action onBack, FrameworkElement? rightSlot = null, string? subtitle = null)
    {
        var grid = new Grid
        {
            Margin = new Thickness(0, 0, 0, 8),
            ColumnSpacing = 12
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var backBtn = new Button
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(0),
            Style = ResourceStyle("EssentialSecondaryActionButtonStyle"),
            Content = new FontIcon { Glyph = "\uE72B", FontSize = 14 },
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTipService.SetToolTip(backBtn, "戻る");
        backBtn.Click += (_, _) => onBack();
        ProgressiveMotion.AttachPressSpring(backBtn, 0.96f);
        Grid.SetColumn(backBtn, 0);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        titleStack.Children.Add(new TextBlock
        {
            Text = title,
            Style = ResourceStyle("EssentialHeroTitleStyle")
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = subtitle,
                Style = ResourceStyle("EssentialMutedCaptionStyle")
            });
        }
        Grid.SetColumn(titleStack, 1);

        grid.Children.Add(backBtn);
        grid.Children.Add(titleStack);

        if (rightSlot is not null)
        {
            rightSlot.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(rightSlot, 2);
            grid.Children.Add(rightSlot);
        }
        return grid;
    }

    public static Grid CreateTwoColumnGrid(
        FrameworkElement left,
        FrameworkElement right,
        double spacing = 16,
        double leftWeight = 1.0,
        double rightWeight = 1.0)
    {
        var grid = new Grid { ColumnSpacing = spacing, RowSpacing = spacing };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(leftWeight, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(rightWeight, GridUnitType.Star) });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    public static ScrollViewer WrapCenteredPage(FrameworkElement content, double maxWidth = 1120, double horizontalPadding = 32, double verticalPadding = 24)
    {
        content.HorizontalAlignment = HorizontalAlignment.Center;
        content.Margin = new Thickness(0, verticalPadding, 0, verticalPadding);

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = content
        };

        void UpdateWidth()
        {
            double vw = scroll.ViewportWidth > 0 ? scroll.ViewportWidth : scroll.ActualWidth;
            if (vw <= 0) return;
            double available = Math.Max(300, vw - horizontalPadding * 2);
            content.Width = Math.Min(maxWidth, available);
        }

        scroll.Loaded += (_, _) => UpdateWidth();
        scroll.SizeChanged += (_, _) => UpdateWidth();
        return scroll;
    }

    public static InfoBar CreateStatusInfoBar(string initialMessage = "")
    {
        return new InfoBar
        {
            IsOpen = !string.IsNullOrWhiteSpace(initialMessage),
            IsClosable = false,
            Severity = InfoBarSeverity.Informational,
            Message = initialMessage
        };
    }

    public static void SetInfoBar(InfoBar bar, string message, InfoBarSeverity severity = InfoBarSeverity.Informational, string? title = null)
    {
        bar.Title = title ?? "";
        bar.Message = message;
        bar.Severity = severity;
        bar.IsOpen = !string.IsNullOrWhiteSpace(message);
    }

    private static readonly ConcurrentDictionary<string, Style?> StyleCache = new(StringComparer.Ordinal);

    public static Style? ResourceStyle(string key) =>
        StyleCache.GetOrAdd(key, static k =>
            Application.Current.Resources.TryGetValue(k, out var val) && val is Style s ? s : null);

    public static Brush? ResourceBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var val) && val is Brush b ? b : null;

    public static Color FromArgb(uint argb) => Color.FromArgb(
        (byte)((argb >> 24) & 0xFF),
        (byte)((argb >> 16) & 0xFF),
        (byte)((argb >> 8) & 0xFF),
        (byte)(argb & 0xFF));
}
