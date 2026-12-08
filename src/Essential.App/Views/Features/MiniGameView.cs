using System.Text.Json;
using Essential.App.Navigation;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.Core.Features.MiniGame;
using Essential.Core.Profile;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.UI;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 ミニゲームハブ＆2種ゲーム画面：
/// どすこいオンライン / マインスイーパー（PC版 24×12 固定・地雷40個・コード開示対応）。
/// </summary>
public sealed class MiniGameView : UserControl
{
    private enum GameSelection { Menu, Dosukoi, Minesweeper }

    private readonly AppShellContext _shell;
    private readonly Action _onBack;
    private readonly ContentPresenter _host = new();
    private GameSelection _current = GameSelection.Menu;
    private DispatcherTimer? _gameTimer;
    private DispatcherTimer? _xpTimer;

    public MiniGameView(AppShellContext shell, Action onBack)
    {
        _shell = shell;
        _onBack = onBack;
        Content = _host;
        ShowMenu();
        Unloaded += (_, _) => StopTimers();
    }

    private void StopTimers()
    {
        _gameTimer?.Stop();
        _gameTimer = null;
        _xpTimer?.Stop();
        _xpTimer = null;
    }

    private void BackToMenuOrRoot()
    {
        StopTimers();
        if (_current == GameSelection.Menu) _onBack();
        else ShowMenu();
    }

    private void ShowMenu()
    {
        StopTimers();
        _current = GameSelection.Menu;
        var root = new StackPanel { Spacing = 20 };
        root.Children.Add(FluentKit.CreateFeatureHeader("ミニゲーム", BackToMenuOrRoot));

        var games = new (string Title, string Desc, string Glyph, string XpRule, uint Accent, GameSelection Target)[]
        {
            ("どすこいオンライン", "オンライン対戦相撲ゲーム", "\uE7FC", "5分ごと +2 XP", 0xFFD83B01u, GameSelection.Dosukoi),
            ("マインスイーパー", "24×12 PC版ロジック地雷除去", "\uE9CE", "クリア報酬 +100 XP", 0xFF107C10u, GameSelection.Minesweeper),
        };

        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < games.Length; i++)
        {
            var g = games[i];
            var body = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = g.Desc, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), TextWrapping = TextWrapping.Wrap },
                    FluentKit.CreateBadge(g.XpRule, g.Accent)
                }
            };
            var card = FluentKit.CreateWidgetCard(g.Title, g.Glyph, g.Accent, body, null, "プレイ", () => LaunchGame(g.Target));
            card.Tapped += (_, _) => LaunchGame(g.Target);
            ProgressiveMotion.AttachInteractiveCard(card, 0.978f);
            ProgressiveMotion.AnimateSpatialStagger(card, 0, i);

            Grid.SetColumn(card, i);
            grid.Children.Add(card);
        }

        root.Children.Add(grid);
        _host.Content = FluentKit.WrapCenteredPage(root, 1140);
    }

    private void LaunchGame(GameSelection target)
    {
        StopTimers();
        _current = target;
        switch (target)
        {
            case GameSelection.Dosukoi: ShowDosukoi(); break;
            case GameSelection.Minesweeper: ShowMinesweeper(); break;
        }
    }

    private async void ShowDosukoi()
    {
        var web = new WebView2 { Height = 640 };
        var root = new StackPanel { Spacing = 16 };
        root.Children.Add(FluentKit.CreateFeatureHeader("どすこいオンライン", BackToMenuOrRoot));
        root.Children.Add(FluentKit.CreateCard(web, new Thickness(4), 8));
        _host.Content = FluentKit.WrapCenteredPage(root, 1140);

        var tracker = new GamePlayXpTracker("dosukoi", 2);
        _xpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _xpTimer.Tick += (_, _) =>
        {
            int xp = tracker.Tick(true);
            if (xp > 0) _shell.Notify($"+{xp} XP を獲得しました");
        };
        _xpTimer.Start();

        await web.EnsureCoreWebView2Async();
        string assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");
        web.CoreWebView2.SetVirtualHostNameToFolderMapping("dosukoi.essential.local", assetsDir, CoreWebView2HostResourceAccessKind.Allow);
        web.NavigationStarting += (_, args) =>
        {
            if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var navUri) && navUri.Scheme != Uri.UriSchemeHttps)
            {
                args.Cancel = true;
            }
        };
        string nameJson = JsonSerializer.Serialize(_shell.ProfileStore.LoadName());
        web.NavigationCompleted += async (_, _) =>
        {
            try { await web.ExecuteScriptAsync($"localStorage.setItem('dosukoi_nickname', {nameJson});"); } catch { }
        };
        web.Source = new Uri("https://dosukoi.essential.local/dosukoi.html");
    }

    private void ShowMinesweeper()
    {
        var game = new MinesweeperGame(MinesweeperGame.DefaultColumns, MinesweeperGame.DefaultRows, MinesweeperGame.DefaultMines);
        bool flagMode = false;
        bool xpGranted = false;
        int elapsedSeconds = 0;

        var minesValueText = new TextBlock { Text = "040", Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle"), FontSize = 22 };
        var timerValueText = new TextBlock { Text = "000", Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle"), FontSize = 22 };
        var progressValueText = new TextBlock { Text = $"0 / {game.TotalSafeCells}", Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle"), FontSize = 22 };
        var statusBanner = FluentKit.CreateStatusInfoBar("左クリックでマスを開き、右クリックで旗を立てられます。数字クリックで周囲一括開示もできます。");

        var modeBtn = FluentKit.CreateSecondaryButton("操作: 開くモード", null!);
        var resetBtn = FluentKit.CreatePrimaryButton("やり直す", null!);

        _gameTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _gameTimer.Tick += (_, _) =>
        {
            if (game.HasStarted && game.State == MinesweeperState.Playing)
            {
                elapsedSeconds = Math.Min(999, elapsedSeconds + 1);
                timerValueText.Text = elapsedSeconds.ToString("000");
            }
        };
        _gameTimer.Start();

        var cellButtons = new Button[game.Rows, game.Columns];
        var boardGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        for (int r = 0; r < game.Rows; r++) boardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < game.Columns; c++) boardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var unrevealedBg = new SolidColorBrush(Color.FromArgb(200, 56, 66, 86));
        var unrevealedBorder = new SolidColorBrush(Color.FromArgb(140, 120, 136, 165));
        var revealedBg = new SolidColorBrush(Color.FromArgb(75, 160, 175, 200));
        var revealedBorder = new SolidColorBrush(Color.FromArgb(55, 160, 175, 200));
        var mineHitBg = new SolidColorBrush(Color.FromArgb(220, 210, 55, 55));
        var wonMineBg = new SolidColorBrush(Color.FromArgb(180, 22, 163, 74));

        Color GetNumberColor(int n) => n switch
        {
            1 => Color.FromArgb(255, 76, 155, 255),
            2 => Color.FromArgb(255, 52, 211, 153),
            3 => Color.FromArgb(255, 248, 113, 113),
            4 => Color.FromArgb(255, 129, 140, 248),
            5 => Color.FromArgb(255, 251, 146, 60),
            6 => Color.FromArgb(255, 45, 212, 191),
            7 => Color.FromArgb(255, 226, 232, 240),
            8 => Color.FromArgb(255, 148, 163, 184),
            _ => Colors.White
        };

        void Render()
        {
            for (int r = 0; r < game.Rows; r++)
            {
                for (int c = 0; c < game.Columns; c++)
                {
                    var cell = game.Grid[r, c];
                    var btn = cellButtons[r, c];

                    if (cell.IsRevealed)
                    {
                        if (cell.IsMine)
                        {
                            btn.Background = game.State == MinesweeperState.Won ? wonMineBg : mineHitBg;
                            btn.BorderBrush = new SolidColorBrush(Colors.Transparent);
                            btn.Foreground = new SolidColorBrush(Colors.White);
                            btn.Content = new FontIcon { Glyph = "\uE9CE", FontSize = 14 };
                        }
                        else
                        {
                            btn.Background = revealedBg;
                            btn.BorderBrush = revealedBorder;
                            if (cell.AdjacentMines > 0)
                            {
                                btn.Foreground = new SolidColorBrush(GetNumberColor(cell.AdjacentMines));
                                btn.Content = cell.AdjacentMines.ToString();
                            }
                            else
                            {
                                btn.Content = "";
                            }
                        }
                    }
                    else if (cell.IsFlagged)
                    {
                        btn.Background = unrevealedBg;
                        btn.BorderBrush = new SolidColorBrush(Color.FromArgb(220, 249, 115, 22));
                        btn.Foreground = new SolidColorBrush(Color.FromArgb(255, 251, 146, 60));
                        btn.Content = new FontIcon { Glyph = "\uE7C1", FontSize = 13 };
                    }
                    else
                    {
                        btn.Background = unrevealedBg;
                        btn.BorderBrush = unrevealedBorder;
                        btn.Content = "";
                    }
                }
            }

            minesValueText.Text = Math.Max(0, game.RemainingMines).ToString("000");
            progressValueText.Text = $"{game.RevealedSafeCount} / {game.TotalSafeCells}";

            if (game.State == MinesweeperState.Won)
            {
                if (!xpGranted)
                {
                    xpGranted = true;
                    int xp = AppLevelCalculator.MinesweeperXp(game.Columns, game.Rows);
                    _shell.ProgressStore.AddXp(xp);
                    FluentKit.SetInfoBar(statusBanner, $"クリアしました！ タイム {elapsedSeconds}秒 · +{xp} XP を獲得しました。", InfoBarSeverity.Success);
                    _shell.Notify($"マインスイーパー クリア +{xp} XP");
                }
            }
            else if (game.State == MinesweeperState.Lost)
            {
                FluentKit.SetInfoBar(statusBanner, "地雷を踏みました。「やり直す」から再挑戦できます。", InfoBarSeverity.Error);
            }
            else
            {
                FluentKit.SetInfoBar(statusBanner, "左クリックでマスを開き、右クリックで旗を立てられます。数字クリックで周囲一括開示もできます。", InfoBarSeverity.Informational);
            }
        }

        for (int r = 0; r < game.Rows; r++)
        {
            for (int c = 0; c < game.Columns; c++)
            {
                int rr = r, cc = c;
                var btn = new Button
                {
                    Width = 36,
                    Height = 36,
                    Margin = new Thickness(1.5),
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1),
                    FontWeight = FontWeights.Bold,
                    FontSize = 14
                };
                btn.Click += (_, _) =>
                {
                    if (flagMode && !game.Grid[rr, cc].IsRevealed) game.ToggleFlag(rr, cc);
                    else game.Reveal(rr, cc);
                    Render();
                };
                btn.RightTapped += (_, e) =>
                {
                    e.Handled = true;
                    game.ToggleFlag(rr, cc);
                    Render();
                };
                ProgressiveMotion.AttachPressSpring(btn, 0.94f);
                cellButtons[r, c] = btn;
                Grid.SetRow(btn, r);
                Grid.SetColumn(btn, c);
                boardGrid.Children.Add(btn);
            }
        }

        modeBtn.Click += (_, _) =>
        {
            flagMode = !flagMode;
            modeBtn.Content = flagMode ? "操作: 旗モード" : "操作: 開くモード";
            modeBtn.Style = FluentKit.ResourceStyle(flagMode ? "EssentialPrimaryActionButtonStyle" : "EssentialSecondaryActionButtonStyle");
        };

        resetBtn.Click += (_, _) =>
        {
            game = new MinesweeperGame(MinesweeperGame.DefaultColumns, MinesweeperGame.DefaultRows, MinesweeperGame.DefaultMines);
            xpGranted = false;
            elapsedSeconds = 0;
            timerValueText.Text = "000";
            Render();
        };

        // 上部対称 HUDバー
        var hudGrid = new Grid { ColumnSpacing = 12 };
        hudGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hudGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hudGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hudGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Border MakeStatBox(string label, TextBlock valueText, string glyph, uint accentArgb)
        {
            var accent = FluentKit.FromArgb(accentArgb);
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    new FontIcon { Glyph = glyph, FontSize = 16, Foreground = new SolidColorBrush(accent), VerticalAlignment = VerticalAlignment.Center },
                    new StackPanel
                    {
                        Spacing = 1,
                        Children =
                        {
                            new TextBlock { Text = label, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"), FontSize = 11 },
                            valueText
                        }
                    }
                }
            };
            return FluentKit.CreateCard(row, new Thickness(12, 8, 12, 8), 8, secondary: true);
        }

        var statMines = MakeStatBox("残り地雷", minesValueText, "\uE7C1", 0xFFD83B01u);
        var statTime = MakeStatBox("経過秒", timerValueText, "\uE916", 0xFF0078D4u);
        var statSafe = MakeStatBox("安全マス (24×12)", progressValueText, "\uE73E", 0xFF107C10u);
        var controlBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { modeBtn, resetBtn } };

        Grid.SetColumn(statMines, 0);
        Grid.SetColumn(statTime, 1);
        Grid.SetColumn(statSafe, 2);
        Grid.SetColumn(controlBtns, 3);
        hudGrid.Children.Add(statMines);
        hudGrid.Children.Add(statTime);
        hudGrid.Children.Add(statSafe);
        hudGrid.Children.Add(controlBtns);

        var boardCard = FluentKit.CreateCard(new StackPanel
        {
            Spacing = 14,
            Children = { hudGrid, boardGrid, statusBanner }
        }, new Thickness(18), 8);

        var root = new StackPanel { Spacing = 16 };
        root.Children.Add(FluentKit.CreateFeatureHeader("マインスイーパー (24×12)", BackToMenuOrRoot));
        root.Children.Add(boardCard);

        _host.Content = FluentKit.WrapCenteredPage(root, 1080);
        Render();
    }
}
