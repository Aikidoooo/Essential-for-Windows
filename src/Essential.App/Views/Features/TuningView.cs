using Essential.App.UI.Fluent;
using Essential.App.UI.Motion;
using Essential.Core.Features.Tuning;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace Essential.App.Views.Features;

/// <summary>
/// WinUI 3 チューニング画面：
/// 均等 3列セットアップバー + 均等弦ボタン群 + Win2D 精密対称セントメーター + 大型等幅音名表示。
/// </summary>
public sealed class TuningView : UserControl
{
    private readonly MicrophoneTunerSession _session = new();
    private readonly ComboBox _presetBox = new() { Header = "楽器プリセット", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly NumberBox _refBox = new() { Header = "基準 A4 (Hz)", Minimum = 400, Maximum = 480 };
    private readonly Button _toggleBtn;
    private readonly Grid _stringsGrid = new() { ColumnSpacing = 8 };
    private readonly CanvasControl _gaugeCanvas = new() { Height = 120 };
    private readonly TextBlock _noteLabel = new() { Text = "—", FontSize = 64, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _freqLabel = new() { Text = "待機中", HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _centsLabel = new() { Text = "0.0 cents", HorizontalAlignment = HorizontalAlignment.Center };
    private int? _manualNote;
    private double _targetCents;
    private double _displayCents;
    private double _needleVelocity;
    private bool _hasSignal;
    private bool _running;
    private readonly DispatcherTimer _needleTimer;

    public TuningView(Action onBack)
    {
        var root = new StackPanel { Spacing = 20 };
        root.Children.Add(FluentKit.CreateFeatureHeader("チューニング", () =>
        {
            _session.Stop();
            onBack();
        }));

        _presetBox.ItemsSource = PitchDetector.Presets.Select(p => p.Name).ToList();
        _presetBox.SelectedIndex = Math.Clamp(_session.PresetIndex, 0, PitchDetector.Presets.Count - 1);
        _presetBox.SelectionChanged += (_, _) =>
        {
            _session.PresetIndex = _presetBox.SelectedIndex;
            _manualNote = null;
            RebuildStrings();
        };

        _refBox.Value = _session.ReferenceHz;
        _refBox.ValueChanged += (_, _) =>
        {
            if (double.IsFinite(_refBox.Value)) _session.ReferenceHz = (int)_refBox.Value;
        };

        _toggleBtn = FluentKit.CreatePrimaryButton("チューニング開始", (_, _) => ToggleSession());
        _toggleBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _toggleBtn.VerticalAlignment = VerticalAlignment.Bottom;

        var topControls = new Grid { ColumnSpacing = 12 };
        topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        topControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        Grid.SetColumn(_presetBox, 0);
        Grid.SetColumn(_refBox, 1);
        Grid.SetColumn(_toggleBtn, 2);
        topControls.Children.Add(_presetBox);
        topControls.Children.Add(_refBox);
        topControls.Children.Add(_toggleBtn);

        _noteLabel.Style = FluentKit.ResourceStyle("EssentialTabularMetricStyle");
        _noteLabel.FontSize = 68;
        _freqLabel.Style = FluentKit.ResourceStyle("EssentialMutedCaptionStyle");
        _centsLabel.Style = FluentKit.ResourceStyle("EssentialCardTitleStyle");

        _gaugeCanvas.Draw += OnDrawGauge;

        // 120Hz 相当の滑らかな物理減衰スプリングでチューナー針を補間
        _needleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(12) };
        _needleTimer.Tick += (_, _) =>
        {
            double diff = _targetCents - _displayCents;
            _needleVelocity = _needleVelocity * 0.72 + diff * 0.24;
            _displayCents += _needleVelocity;
            _gaugeCanvas.Invalidate();
            if (Math.Abs(diff) < 0.05 && Math.Abs(_needleVelocity) < 0.05)
            {
                _displayCents = _targetCents;
                _needleVelocity = 0;
                if (!_hasSignal) _needleTimer.Stop();
            }
        };

        _session.FrequencyDetected += freq => DispatcherQueue.TryEnqueue(() => UpdateReadout(freq));
        _session.ErrorOccurred += msg => DispatcherQueue.TryEnqueue(() =>
        {
            _running = false;
            _hasSignal = false;
            _toggleBtn.Content = "チューニング開始";
            _freqLabel.Text = msg;
            _gaugeCanvas.Invalidate();
        });

        var tunerBody = new StackPanel
        {
            Spacing = 18,
            Children = { topControls, _stringsGrid, _noteLabel, _freqLabel, _gaugeCanvas, _centsLabel }
        };
        var card = FluentKit.CreateWidgetCard("リアルタイム音程解析 (YIN)", "\uEC4F", 0xFF8764B8u, tunerBody);
        ProgressiveMotion.AnimateEntrance(card, 0);
        root.Children.Add(card);

        Content = FluentKit.WrapCenteredPage(root, 920);
        Unloaded += (_, _) =>
        {
            _needleTimer.Stop();
            _gaugeCanvas.RemoveFromVisualTree();
            _session.Dispose();
        };
        RebuildStrings();
    }

    private void ToggleSession()
    {
        if (_running)
        {
            _session.Stop();
            _running = false;
            _hasSignal = false;
            _toggleBtn.Content = "チューニング開始";
            _gaugeCanvas.Invalidate();
        }
        else
        {
            _session.Start();
            _running = true;
            _toggleBtn.Content = "停止";
        }
    }

    private void RebuildStrings()
    {
        _stringsGrid.Children.Clear();
        _stringsGrid.ColumnDefinitions.Clear();
        var preset = PitchDetector.Presets[_presetBox.SelectedIndex];
        int totalCols = 1 + preset.MidiNotes.Count;
        for (int i = 0; i < totalCols; i++)
        {
            _stringsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var autoBtn = _manualNote is null
            ? FluentKit.CreatePrimaryButton("自動", (_, _) => { _manualNote = null; RebuildStrings(); })
            : FluentKit.CreateSecondaryButton("自動", (_, _) => { _manualNote = null; RebuildStrings(); });
        autoBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(autoBtn, 0);
        _stringsGrid.Children.Add(autoBtn);

        for (int i = 0; i < preset.MidiNotes.Count; i++)
        {
            int target = preset.MidiNotes[i];
            string label = PitchDetector.NoteLabel(target);
            var btn = _manualNote == target
                ? FluentKit.CreatePrimaryButton(label, (_, _) => { _manualNote = target; RebuildStrings(); })
                : FluentKit.CreateSecondaryButton(label, (_, _) => { _manualNote = target; RebuildStrings(); });
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(btn, i + 1);
            _stringsGrid.Children.Add(btn);
        }
    }

    private void UpdateReadout(double? freq)
    {
        if (freq is null)
        {
            _hasSignal = false;
            _noteLabel.Text = "—";
            _freqLabel.Text = _running ? "マイクへ音を入力してください" : "停止中";
            _targetCents = 0;
            _centsLabel.Text = "0.0 cents";
            _needleTimer.Start();
            return;
        }

        var preset = PitchDetector.Presets[_presetBox.SelectedIndex];
        int refHz = _session.ReferenceHz;
        int targetMidi = _manualNote ?? preset.MidiNotes.MinBy(m => Math.Abs(PitchDetector.CentsFrom(freq.Value, PitchDetector.NoteFrequency(m, refHz))));
        double targetFreq = PitchDetector.NoteFrequency(targetMidi, refHz);
        double cents = PitchDetector.CentsFrom(freq.Value, targetFreq);

        _hasSignal = true;
        _targetCents = Math.Clamp(cents, -50, 50);
        if (!ProgressiveMotion.IsMotionEnabled)
        {
            _displayCents = _targetCents;
            _gaugeCanvas.Invalidate();
        }
        else if (!_needleTimer.IsEnabled)
        {
            _needleTimer.Start();
        }
        _noteLabel.Text = PitchDetector.NoteLabel(targetMidi);
        _freqLabel.Text = $"{freq.Value:F1} Hz  (目標 {targetFreq:F1} Hz)";
        _centsLabel.Text = $"{(cents >= 0 ? "+" : "")}{cents:F1} cents";
    }

    private void OnDrawGauge(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth;
        float h = (float)sender.ActualHeight;
        if (w <= 40 || h <= 20) return;

        float centerX = w * 0.5f;
        float baselineY = h * 0.62f;
        float halfSpan = MathF.Min(w * 0.42f, 340f);

        // 背景基準ラインと対称目盛り (-50 .. 0 .. +50)
        ds.DrawLine(centerX - halfSpan, baselineY, centerX + halfSpan, baselineY, Color.FromArgb(90, 140, 150, 165), 2f);
        for (int c = -50; c <= 50; c += 10)
        {
            float x = centerX + (c / 50f) * halfSpan;
            float tickH = c == 0 ? 28f : (c % 25 == 0 ? 16f : 10f);
            var col = c == 0 ? Color.FromArgb(220, 16, 185, 129) : Color.FromArgb(130, 150, 160, 175);
            ds.DrawLine(x, baselineY - tickH, x, baselineY + tickH * 0.5f, col, c == 0 ? 2.5f : 1.5f);
        }

        // 中央ジャストゾーン表示
        float lockWidth = (5f / 50f) * halfSpan;
        ds.FillRoundedRectangle(centerX - lockWidth, baselineY - 6f, lockWidth * 2f, 12f, 4f, 4f, Color.FromArgb(40, 16, 185, 129));

        if (_hasSignal || Math.Abs(_displayCents) > 0.2)
        {
            float needleX = centerX + (float)(_displayCents / 50.0) * halfSpan;
            bool inTune = _hasSignal && Math.Abs(_displayCents) <= 5.0;
            var needleCol = inTune ? Color.FromArgb(255, 16, 185, 129) : Color.FromArgb(255, 0, 120, 212);
            ds.DrawLine(needleX, baselineY - 36f, needleX, baselineY + 18f, needleCol, 4f);
            ds.FillCircle(needleX, baselineY, 7f, needleCol);
        }
    }
}
