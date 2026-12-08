using System.Diagnostics;
using System.Text.Json;
using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.Core.Features.Mannaka;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 まんなか！画面（機能は Android 版 Essential と完全互換・UI は WinUI 3 左右対称レイアウト）。
/// 集合時間（今日/明日/明後日＋時刻調整＋プリセット）・遊び設定（カラオケ/公園/ごはん/自由入力）・
/// 参加者ごとの名前/駅まで徒歩分/最寄り駅検索・最長距離最小化 Top3 候補・Leaflet map.html マーカー連携・
/// 周辺 2.5km 施設検索・予定コピー/お気に入り/履歴・出典表示を備える。
/// </summary>
public sealed class MannakaView : UserControl
{
    private enum Stage { Input, Candidates, Facilities }
    private enum SidePanel { Map, Favorites, History, About }

    private readonly MeetingRepository _repo = new();
    private readonly MeetingPlanStore _planStore = new();
    private readonly Action _onBack;

    private List<MeetingParticipant> _participants;
    private List<string> _categories = [];
    private string _customKeyword = "";
    private int _meetingDay;
    private int _meetingMinutes = 19 * 60;

    private Stage _stage = Stage.Input;
    private SidePanel _sidePanel = SidePanel.Map;
    private IReadOnlyList<MeetingPoint> _candidates = [];
    private MeetingPoint? _selectedStation;
    private IReadOnlyList<MeetingPoint> _places = [];
    private bool _choosingActivity;
    private bool _busy;
    private string? _placeError;

    private readonly StackPanel _leftHost = new() { Spacing = 14 };
    private readonly StackPanel _rightBody = new() { Spacing = 12 };
    private readonly WebView2 _mapWebView = new() { Height = 460 };
    private readonly InfoBar _statusBar = FluentKit.CreateStatusInfoBar();
    private bool _webReady;
    private CancellationTokenSource? _facilityCts;

    public MannakaView(Action onBack)
    {
        _onBack = onBack;
        _participants = _planStore.LoadParticipants().ToList();

        var root = new StackPanel { Spacing = 20 };

        var headerTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                FluentKit.CreateSecondaryButton("地図", (_, _) => { _sidePanel = SidePanel.Map; RenderRight(); }),
                FluentKit.CreateSecondaryButton("お気に入り", (_, _) => { _sidePanel = SidePanel.Favorites; RenderRight(); }),
                FluentKit.CreateSecondaryButton("履歴", (_, _) => { _sidePanel = SidePanel.History; RenderRight(); }),
                FluentKit.CreateSecondaryButton("まんなかについて", (_, _) => { _sidePanel = SidePanel.About; RenderRight(); }),
            }
        };

        root.Children.Add(FluentKit.CreateFeatureHeader("まんなか！", HandleBack, headerTools));
        root.Children.Add(_statusBar);

        var split = FluentKit.CreateTwoColumnGrid(_leftHost, _rightBody, 16, 1.05, 1.0);
        ProgressiveMotion.AnimateEntrance(split, 0);
        root.Children.Add(split);

        Content = FluentKit.WrapCenteredPage(root, 1200);
        _ = InitMapWebViewAsync();
        RenderLeft();
        RenderRight();
    }

    private void HandleBack()
    {
        if (_stage == Stage.Facilities)
        {
            _facilityCts?.Cancel();
            _stage = Stage.Candidates;
            _choosingActivity = false;
            RenderLeft();
            RenderRight();
        }
        else if (_stage == Stage.Candidates)
        {
            _stage = Stage.Input;
            RenderLeft();
            RenderRight();
        }
        else
        {
            _onBack();
        }
    }

    private async Task InitMapWebViewAsync()
    {
        try
        {
            await _mapWebView.EnsureCoreWebView2Async();
            string mannakaDir = Path.Combine(AppContext.BaseDirectory, "Assets", "mannaka");
            _mapWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "mannaka.essential.local", mannakaDir, CoreWebView2HostResourceAccessKind.Allow);
            _mapWebView.NavigationStarting += (_, args) =>
            {
                if (args.Uri.StartsWith("essential://candidate/", StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                    string seg = args.Uri["essential://candidate/".Length..];
                    if (int.TryParse(seg, out int idx) && idx >= 0 && idx < _candidates.Count)
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            _selectedStation = _candidates[idx];
                            RenderLeft();
                            var syncTask = SyncMapAsync();
                        });
                    }
                }
            };
            _mapWebView.NavigationCompleted += async (_, _) =>
            {
                _webReady = true;
                await SyncMapAsync();
            };
            _mapWebView.Source = new Uri("https://mannaka.essential.local/map.html");
        }
        catch (Exception ex)
        {
            FluentKit.SetInfoBar(_statusBar, $"地図初期化エラー: {ex.Message}", InfoBarSeverity.Warning);
        }
    }

    private async Task SyncMapAsync()
    {
        if (!_webReady || _mapWebView.CoreWebView2 is null || _candidates.Count == 0) return;
        var pointsPayload = JsonSerializer.Serialize(_candidates.Select(p => new
        {
            name = p.Name,
            latitude = p.Latitude,
            longitude = p.Longitude
        }));
        int selIdx = _selectedStation is null ? 0 : Math.Max(0, _candidates.ToList().IndexOf(_selectedStation));
        string palette = """{"marker":"#0067C0","text":"#FFFFFF","first":"#107C10","firstText":"#FFFFFF"}""";
        try
        {
            await _mapWebView.ExecuteScriptAsync($"if(typeof render==='function')render({pointsPayload},{selIdx},{palette});");
        }
        catch { }
    }

    private void SaveParticipantsState() => _planStore.SaveParticipants(_participants);

    private void RenderLeft()
    {
        _leftHost.Children.Clear();
        switch (_stage)
        {
            case Stage.Input: RenderInputStage(); break;
            case Stage.Candidates: RenderCandidatesStage(); break;
            case Stage.Facilities: RenderFacilitiesStage(); break;
        }
    }

    private void RenderInputStage()
    {
        // 1. 集合時間カード（今日 / 明日 / 明後日 + -30/-5/時刻/+5/+30 + 6プリセット）
        var dayGrid = new Grid { ColumnSpacing = 8 };
        for (int d = 0; d < 3; d++)
        {
            dayGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int idx = d;
            var btn = _meetingDay == idx
                ? FluentKit.CreatePrimaryButton(MeetingPlanLogic.DayLabels[idx], (_, _) => { _meetingDay = idx; RenderLeft(); })
                : FluentKit.CreateSecondaryButton(MeetingPlanLogic.DayLabels[idx], (_, _) => { _meetingDay = idx; RenderLeft(); });
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(btn, d);
            dayGrid.Children.Add(btn);
        }

        var stepGrid = new Grid { ColumnSpacing = 6 };
        stepGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stepGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stepGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stepGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        stepGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var m30 = FluentKit.CreateSecondaryButton("-30", (_, _) => { _meetingMinutes = MeetingPlanLogic.ShiftTime(_meetingMinutes, -30); RenderLeft(); });
        var m5 = FluentKit.CreateSecondaryButton("-5", (_, _) => { _meetingMinutes = MeetingPlanLogic.ShiftTime(_meetingMinutes, -5); RenderLeft(); });
        var timeDisplay = new TimePicker
        {
            Time = TimeSpan.FromMinutes(_meetingMinutes),
            ClockIdentifier = "24HourClock",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        timeDisplay.TimeChanged += (_, args) =>
        {
            _meetingMinutes = (int)args.NewTime.TotalMinutes % 1440;
        };
        var p5 = FluentKit.CreateSecondaryButton("+5", (_, _) => { _meetingMinutes = MeetingPlanLogic.ShiftTime(_meetingMinutes, 5); RenderLeft(); });
        var p30 = FluentKit.CreateSecondaryButton("+30", (_, _) => { _meetingMinutes = MeetingPlanLogic.ShiftTime(_meetingMinutes, 30); RenderLeft(); });

        Grid.SetColumn(m30, 0);
        Grid.SetColumn(m5, 1);
        Grid.SetColumn(timeDisplay, 2);
        Grid.SetColumn(p5, 3);
        Grid.SetColumn(p30, 4);
        stepGrid.Children.Add(m30);
        stepGrid.Children.Add(m5);
        stepGrid.Children.Add(timeDisplay);
        stepGrid.Children.Add(p5);
        stepGrid.Children.Add(p30);

        var presetGrid = new Grid { ColumnSpacing = 6 };
        for (int i = 0; i < MeetingPlanLogic.PresetMinutes.Count; i++)
        {
            presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int preset = MeetingPlanLogic.PresetMinutes[i];
            var btn = _meetingMinutes == preset
                ? FluentKit.CreatePrimaryButton(MeetingPlanLogic.TimeLabel(preset), (_, _) => { _meetingMinutes = preset; RenderLeft(); })
                : FluentKit.CreateSubtleButton(MeetingPlanLogic.TimeLabel(preset), (_, _) => { _meetingMinutes = preset; RenderLeft(); });
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(btn, i);
            presetGrid.Children.Add(btn);
        }

        _leftHost.Children.Add(FluentKit.CreateWidgetCard("集合時間", "\uE823", 0xFF0078D4u, new StackPanel
        {
            Spacing = 10,
            Children = { dayGrid, stepGrid, presetGrid }
        }));

        // 2. 集まって何する？（任意：カラオケ / 公園 / ごはん / 自由入力）
        var catGrid = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < MeetingPlanLogic.DefaultCategories.Count; i++)
        {
            catGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            string cat = MeetingPlanLogic.DefaultCategories[i];
            bool active = _categories.Contains(cat);
            var btn = active
                ? FluentKit.CreatePrimaryButton(cat, (_, _) => { _categories.Remove(cat); RenderLeft(); })
                : FluentKit.CreateSecondaryButton(cat, (_, _) => { _categories.Add(cat); RenderLeft(); });
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(btn, i);
            catGrid.Children.Add(btn);
        }

        var customBox = new TextBox
        {
            Header = "その他・自由指定（任意）",
            PlaceholderText = "焼肉、カフェ、美術館など",
            Text = _customKeyword,
            MaxLength = 80
        };
        customBox.TextChanged += (_, _) => _customKeyword = customBox.Text;

        _leftHost.Children.Add(FluentKit.CreateWidgetCard("集まって何する？（任意）", "\uE71D", 0xFF8764B8u, new StackPanel
        {
            Spacing = 10,
            Children = { catGrid, customBox }
        }));

        // 3. 参加者カード一覧（最低2名、名前・徒歩分・最寄り駅検索）
        var participantsHeaderBtn = FluentKit.CreateSecondaryButton("+ 参加者を追加", (_, _) =>
        {
            int nextId = _participants.Count == 0 ? 0 : _participants.Max(p => p.Id) + 1;
            _participants.Add(new MeetingParticipant(nextId));
            SaveParticipantsState();
            RenderLeft();
        });

        var pStack = new StackPanel { Spacing = 10 };
        for (int i = 0; i < _participants.Count; i++)
        {
            int idx = i;
            var p = _participants[idx];
            var pCard = BuildParticipantCard(p, idx, _participants.Count > 2);
            pStack.Children.Add(pCard);
        }

        int firstMissing = _participants.FindIndex(p => p.Selected is null);
        var searchBtn = FluentKit.CreatePrimaryButton(
            _busy ? "中心駅を探しています..." : "中心駅を探す",
            (_, _) => ExecuteStationSearch());
        searchBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        searchBtn.IsEnabled = !_busy && firstMissing < 0;

        if (firstMissing >= 0)
        {
            pStack.Children.Add(new TextBlock
            {
                Text = $"{firstMissing + 1}人目の最寄り駅を選んでください",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle"),
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }
        pStack.Children.Add(searchBtn);

        _leftHost.Children.Add(FluentKit.CreateWidgetCard("参加者と最寄り駅", "\uE716", 0xFF107C10u, pStack, participantsHeaderBtn));
    }

    private Border BuildParticipantCard(MeetingParticipant p, int index, bool canRemove)
    {
        var nameBox = new TextBox
        {
            Header = $"{index + 1}人目の名前（任意）",
            PlaceholderText = $"{index + 1}人目",
            Text = p.Name,
            MaxLength = 30
        };
        nameBox.TextChanged += (_, _) =>
        {
            _participants[index] = _participants[index] with { Name = nameBox.Text };
            SaveParticipantsState();
        };

        var walkBox = new NumberBox
        {
            Header = "駅まで何分？（任意）",
            PlaceholderText = "例: 10",
            Minimum = 0,
            Maximum = 240,
            Value = int.TryParse(p.WalkMinutes, out int w) ? w : double.NaN
        };
        walkBox.ValueChanged += (_, args) =>
        {
            string val = double.IsFinite(args.NewValue) && args.NewValue >= 0 ? ((int)args.NewValue).ToString() : "";
            _participants[index] = _participants[index] with { WalkMinutes = val };
            SaveParticipantsState();
        };

        var topGrid = new Grid { ColumnSpacing = 8 };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        if (canRemove) topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(nameBox, 0);
        Grid.SetColumn(walkBox, 1);
        topGrid.Children.Add(nameBox);
        topGrid.Children.Add(walkBox);

        if (canRemove)
        {
            var remBtn = FluentKit.CreateSubtleButton("削除", (_, _) =>
            {
                _participants.RemoveAt(index);
                SaveParticipantsState();
                RenderLeft();
            });
            remBtn.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetColumn(remBtn, 2);
            topGrid.Children.Add(remBtn);
        }

        var stationBox = new AutoSuggestBox
        {
            Header = "最寄り駅を選ぶ",
            PlaceholderText = "駅名を入力 (例: 新宿)",
            Text = p.Selected?.Name ?? p.Input,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        stationBox.TextChanged += (_, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            {
                string input = stationBox.Text;
                _participants[index] = _participants[index] with { Input = input, Selected = null };
                var exact = _repo.ExactStations(input);
                var suggest = _repo.SuggestStations(input);
                var merged = exact.Concat(suggest).DistinctBy(s => s.Id).Take(8).ToList();
                stationBox.ItemsSource = merged.Select(s => $"{s.Name} ({s.Detail})").ToList();
                SaveParticipantsState();
            }
        };
        stationBox.SuggestionChosen += (_, args) =>
        {
            string chosen = args.SelectedItem?.ToString() ?? "";
            string name = chosen.Split(" (")[0];
            var found = _repo.ExactStations(name).FirstOrDefault() ?? _repo.SuggestStations(name).FirstOrDefault();
            if (found is not null)
            {
                _participants[index] = _participants[index] with { Input = found.Name, Selected = found };
                SaveParticipantsState();
                RenderLeft();
            }
        };

        var stack = new StackPanel { Spacing = 8, Children = { topGrid, stationBox } };
        if (p.Selected is not null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"選択済み：{p.Selected.Detail}",
                Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
            });
        }
        return FluentKit.CreateCard(stack, new Thickness(12), 6, secondary: true);
    }

    private void ExecuteStationSearch()
    {
        if (_participants.Any(p => p.Selected is null))
        {
            FluentKit.SetInfoBar(_statusBar, "全員の最寄り駅を選んでください。", InfoBarSeverity.Warning);
            return;
        }
        _busy = true;
        FluentKit.SetInfoBar(_statusBar, "みんなの中心駅を探しています...", InfoBarSeverity.Informational);

        try
        {
            var origins = _participants.Select(p => p.Selected!).ToList();
            var center = MeetingGeometry.Center(origins);
            var nearby = _repo.NearbyStations(center);
            var ranked = MeetingGeometry.RankStations(nearby, origins);
            _candidates = ranked.Count > 0 ? ranked : [center];
            _selectedStation = _candidates[0];
            _stage = Stage.Candidates;
            _sidePanel = SidePanel.Map;
            FluentKit.SetInfoBar(_statusBar, "いちばん遠い人の距離が短くなる順で候補を算出しました。", InfoBarSeverity.Success);
            RenderLeft();
            RenderRight();
            _ = SyncMapAsync();
        }
        catch (Exception ex)
        {
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private void RenderCandidatesStage()
    {
        if (_selectedStation is null) return;
        var origins = _participants.Select(p => p.Selected!).ToList();
        var distances = origins.Select(o => MeetingGeometry.DistanceKm(o, _selectedStation)).ToList();
        double maxDist = distances.Count > 0 ? distances.Max() : 0;
        int longestIdx = distances.Count > 0 ? distances.IndexOf(maxDist) : -1;

        var summaryStack = new StackPanel { Spacing = 12 };

        var headRow = new Grid { ColumnSpacing = 12 };
        headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleBlock = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = _selectedStation.Name, Style = FluentKit.ResourceStyle("EssentialHeroTitleStyle") },
                new TextBlock { Text = string.IsNullOrWhiteSpace(_selectedStation.Detail) ? "集合駅候補" : _selectedStation.Detail, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") }
            }
        };
        var rankBadge = FluentKit.CreateBadge(_selectedStation == _candidates.FirstOrDefault() ? "本命 (♛)" : "選択中", 0xFF107C10u);
        rankBadge.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(titleBlock, 0);
        Grid.SetColumn(rankBadge, 1);
        headRow.Children.Add(titleBlock);
        headRow.Children.Add(rankBadge);
        summaryStack.Children.Add(headRow);

        // 参加者ごとの直線距離＋最長バッジ
        var distGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int c = 0; c < _participants.Count; c++) distGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < _participants.Count; i++)
        {
            var p = _participants[i];
            bool isLongest = i == longestIdx;
            var card = FluentKit.CreateCard(new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = string.IsNullOrWhiteSpace(p.Name) ? $"{i + 1}人目" : p.Name, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                    new TextBlock { Text = $"{MeetingPlanLogic.DistanceLabel(distances[i])} km", Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") },
                    isLongest ? FluentKit.CreateBadge("最長", 0xFFD83B01u) : new TextBlock { Text = p.Selected?.Name ?? "", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") }
                }
            }, new Thickness(10), 6, secondary: true);
            Grid.SetColumn(card, i);
            distGrid.Children.Add(card);
        }
        summaryStack.Children.Add(distGrid);

        summaryStack.Children.Add(new TextBlock
        {
            Text = $"最大直線距離 {MeetingPlanLogic.DistanceLabel(maxDist)} km（目安・電車の所要時間は地図リンクで確認できます）",
            Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
        });

        var chooseBtn = FluentKit.CreatePrimaryButton("この駅で集まる（周辺施設を探す）", (_, _) => SelectStationForFacilities(_selectedStation));
        chooseBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        summaryStack.Children.Add(chooseBtn);

        var actionsRow = FluentKit.CreateTwoColumnGrid(
            FluentKit.CreateSecondaryButton("予定をコピー", (_, _) => CopyPlan()),
            FluentKit.CreateSecondaryButton("お気に入りに保存", (_, _) => FavoritePlan()),
            8);
        var mapsRow = FluentKit.CreateTwoColumnGrid(
            FluentKit.CreateSubtleButton("集合駅を地図で開く", (_, _) => OpenUrl(MeetingPlanLogic.BuildGoogleMapsSearchUrl(_selectedStation, _selectedStation.Name))),
            FluentKit.CreateSubtleButton("中間地点を地図で開く", (_, _) => OpenUrl(MeetingPlanLogic.BuildGoogleMapsSearchUrl(MeetingGeometry.Center(origins), "みんなの中間地点"))),
            8);
        summaryStack.Children.Add(actionsRow);
        summaryStack.Children.Add(mapsRow);

        _leftHost.Children.Add(FluentKit.CreateWidgetCard(
            $"まんなか候補（{MeetingPlanLogic.DayLabels[_meetingDay]} {MeetingPlanLogic.TimeLabel(_meetingMinutes)}）",
            "\uE707",
            0xFF107C10u,
            summaryStack,
            FluentKit.CreateSubtleButton("駅入力に戻る", (_, _) => HandleBack())));

        // 第2・第3候補の切替リスト
        var altStack = new StackPanel { Spacing = 8 };
        for (int i = 0; i < _candidates.Count; i++)
        {
            var st = _candidates[i];
            if (st == _selectedStation) continue;
            double stMax = origins.Max(o => MeetingGeometry.DistanceKm(o, st));
            var altBtn = FluentKit.CreateSecondaryButton($"{i + 1}. {st.Name}  —  最大 {MeetingPlanLogic.DistanceLabel(stMax)} km", (_, _) =>
            {
                _selectedStation = st;
                RenderLeft();
                _ = SyncMapAsync();
            });
            altBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            altStack.Children.Add(altBtn);
        }
        if (altStack.Children.Count > 0)
        {
            _leftHost.Children.Add(FluentKit.CreateWidgetCard("他の駅候補へ切替", "\uE8FD", 0xFF0078D4u, altStack));
        }
    }

    private void SelectStationForFacilities(MeetingPoint station)
    {
        _selectedStation = station;
        _stage = Stage.Facilities;
        _places = [];
        _placeError = null;
        _choosingActivity = _categories.Count == 0 && string.IsNullOrWhiteSpace(_customKeyword);
        RenderLeft();
        if (!_choosingActivity)
        {
            _ = SearchFacilitiesAsync();
        }
    }

    private async Task SearchFacilitiesAsync()
    {
        if (_selectedStation is null) return;
        _facilityCts?.Cancel();
        _facilityCts = new CancellationTokenSource();
        var ct = _facilityCts.Token;

        _busy = true;
        _placeError = null;
        RenderLeft();

        try
        {
            var cats = MeetingPlanLogic.EffectiveCategories(_categories, _customKeyword).ToHashSet();
            _places = await _repo.SearchPlacesAsync(_selectedStation, cats, _customKeyword, ct);
            _planStore.SaveHistory(BuildCurrentSummary());
            FluentKit.SetInfoBar(_statusBar, $"{_selectedStation.Name} 周辺 2.5km で {_places.Count} 件の施設が見つかりました。", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _placeError = ex.Message;
            FluentKit.SetInfoBar(_statusBar, ex.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            _busy = false;
            RenderLeft();
        }
    }

    private void RenderFacilitiesStage()
    {
        if (_selectedStation is null) return;
        var body = new StackPanel { Spacing = 12 };

        if (_choosingActivity)
        {
            var catGrid = new Grid { ColumnSpacing = 8 };
            for (int i = 0; i < MeetingPlanLogic.DefaultCategories.Count; i++)
            {
                catGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                string cat = MeetingPlanLogic.DefaultCategories[i];
                bool active = _categories.Contains(cat);
                var btn = active
                    ? FluentKit.CreatePrimaryButton(cat, (_, _) => { _categories.Remove(cat); RenderLeft(); })
                    : FluentKit.CreateSecondaryButton(cat, (_, _) => { _categories.Add(cat); RenderLeft(); });
                btn.HorizontalAlignment = HorizontalAlignment.Stretch;
                Grid.SetColumn(btn, i);
                catGrid.Children.Add(btn);
            }
            var customBox = new TextBox { Header = "その他・自由指定", Text = _customKeyword, PlaceholderText = "焼肉、カフェなど", MaxLength = 80 };
            customBox.TextChanged += (_, _) => _customKeyword = customBox.Text;
            var goBtn = FluentKit.CreatePrimaryButton("付近の施設を検索", (_, _) =>
            {
                _choosingActivity = false;
                _ = SearchFacilitiesAsync();
            });
            goBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            body.Children.Add(catGrid);
            body.Children.Add(customBox);
            body.Children.Add(goBtn);
        }
        else
        {
            var searches = MeetingPlanLogic.EffectiveCategories(_categories, _customKeyword)
                .Concat(string.IsNullOrWhiteSpace(_customKeyword) ? [] : [_customKeyword.Trim()])
                .ToList();

            var metaRow = new Grid { ColumnSpacing = 8 };
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var cond = new TextBlock { Text = $"検索条件: {string.Join("、", searches)}（周辺 2.5km）", VerticalAlignment = VerticalAlignment.Center, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") };
            var chg = FluentKit.CreateSubtleButton("条件変更", (_, _) => { _choosingActivity = true; RenderLeft(); });
            Grid.SetColumn(cond, 0);
            Grid.SetColumn(chg, 1);
            metaRow.Children.Add(cond);
            metaRow.Children.Add(chg);
            body.Children.Add(metaRow);

            if (_busy)
            {
                body.Children.Add(new ProgressBar { IsIndeterminate = true });
            }
            if (!string.IsNullOrWhiteSpace(_placeError))
            {
                body.Children.Add(FluentKit.CreateSecondaryButton("施設を再検索", (_, _) => _ = SearchFacilitiesAsync()));
            }
            else if (!_busy && _places.Count == 0)
            {
                body.Children.Add(new TextBlock { Text = "登録施設が見つかりませんでした。下のボタンから地図で探せます。", Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") });
            }

            var mapSearchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var q in searches)
            {
                string query = q;
                mapSearchRow.Children.Add(FluentKit.CreateSubtleButton($"{query}を地図で探す", (_, _) => OpenUrl(MeetingPlanLogic.BuildGoogleMapsSearchUrl(_selectedStation, query))));
            }
            body.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = mapSearchRow });

            var listPanel = new StackPanel { Spacing = 8 };
            foreach (var p in _places)
            {
                var place = p;
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var info = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = place.Name, Style = FluentKit.ResourceStyle("EssentialCardTitleStyle") },
                        new TextBlock { Text = $"{place.Category} · 約 {MeetingPlanLogic.DistanceLabel(MeetingGeometry.DistanceKm(_selectedStation, place))} km" + (string.IsNullOrWhiteSpace(place.Detail) ? "" : $" · {place.Detail}"), Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") }
                    }
                };
                var openMap = FluentKit.CreateSubtleButton("地図で見る", (_, _) => OpenUrl(MeetingPlanLogic.BuildGoogleMapsSearchUrl(place, place.Name)));
                Grid.SetColumn(info, 0);
                Grid.SetColumn(openMap, 1);
                row.Children.Add(info);
                row.Children.Add(openMap);
                listPanel.Children.Add(FluentKit.CreateCard(row, new Thickness(10), 6, secondary: true));
            }
            body.Children.Add(new ScrollViewer { MaxHeight = 290, Content = listPanel });

            body.Children.Add(FluentKit.CreateTwoColumnGrid(
                FluentKit.CreatePrimaryButton("予定をコピー", (_, _) => CopyPlan()),
                FluentKit.CreateSecondaryButton("お気に入りに保存", (_, _) => FavoritePlan()),
                8));
        }

        _leftHost.Children.Add(FluentKit.CreateWidgetCard(
            $"{_selectedStation.Name} の付近の施設",
            "\uE721",
            0xFF0078D4u,
            body,
            FluentKit.CreateSubtleButton("候補へ戻る", (_, _) => HandleBack())));
    }

    private void RenderRight()
    {
        _rightBody.Children.Clear();
        if (_sidePanel == SidePanel.Map)
        {
            _rightBody.Children.Add(FluentKit.CreateWidgetCard("集合駅マップ（マーカークリックで候補切替）", "\uE707", 0xFF0078D4u, _mapWebView));
        }
        else if (_sidePanel is SidePanel.Favorites or SidePanel.History)
        {
            bool isFav = _sidePanel == SidePanel.Favorites;
            var entries = isFav ? _planStore.LoadFavorites() : _planStore.LoadHistory();
            var list = new StackPanel { Spacing = 8 };
            if (entries.Count == 0)
            {
                list.Children.Add(new TextBlock
                {
                    Text = isFav ? "検索結果から予定をお気に入り保存できます。" : "中心駅・周辺施設を検索すると最近の予定がここに残ります。",
                    Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle")
                });
            }
            foreach (var e in entries)
            {
                string entry = e;
                var row = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock { Text = entry.Split("https://")[0].Trim(), TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                        FluentKit.CreateSubtleButton("予定をコピー", (_, _) => CopyText(entry))
                    }
                };
                list.Children.Add(FluentKit.CreateCard(row, new Thickness(10), 6, secondary: true));
            }
            _rightBody.Children.Add(FluentKit.CreateWidgetCard(isFav ? "お気に入りの予定" : "最近の予定", isFav ? "\uE735" : "\uE81C", 0xFF8764B8u, new ScrollViewer { MaxHeight = 460, Content = list }));
        }
        else
        {
            var about = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "参加者の最寄り駅から、いちばん遠い人の移動距離が短くなる集合駅候補と周辺スポットを提案します。", TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "駅名検索と中心駅計算はオフラインで処理し、施設検索時のみ集合地点と条件を OpenStreetMap Overpass API へ送信します。", TextWrapping = TextWrapping.Wrap, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                    new TextBlock { Text = "駅データ：国土交通省 国土数値情報（鉄道データ）2025年度版を加工（CC BY 4.0）", TextWrapping = TextWrapping.Wrap, Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle") },
                    FluentKit.CreateTwoColumnGrid(
                        FluentKit.CreateSubtleButton("駅データの出典を開く", (_, _) => OpenUrl("https://nlftp.mlit.go.jp/ksj/gml/datalist/KsjTmplt-N02-2025.html")),
                        FluentKit.CreateSubtleButton("OpenStreetMap ライセンス", (_, _) => OpenUrl("https://www.openstreetmap.org/copyright")),
                        8)
                }
            };
            _rightBody.Children.Add(FluentKit.CreateWidgetCard("まんなかについて", "\uE946", 0xFF038387u, about));
        }
    }

    private string BuildCurrentSummary()
    {
        if (_selectedStation is null) return "";
        return MeetingPlanLogic.BuildPlanSummary(
            _selectedStation, _participants, _meetingDay, _meetingMinutes, _categories, _customKeyword, _places);
    }

    private void CopyPlan() => CopyText(BuildCurrentSummary());

    private void CopyText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
        FluentKit.SetInfoBar(_statusBar, "予定をクリップボードにコピーしました。", InfoBarSeverity.Success);
    }

    private void FavoritePlan()
    {
        string summary = BuildCurrentSummary();
        if (string.IsNullOrWhiteSpace(summary)) return;
        _planStore.SaveFavorite(summary);
        FluentKit.SetInfoBar(_statusBar, "お気に入りに保存しました。", InfoBarSeverity.Success);
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); }
        catch { }
    }
}
