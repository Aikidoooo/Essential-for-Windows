using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Essential.App.UI.Motion;

/// <summary>
/// OPPO ColorOS 17 Progressive Motion & Xiaomi HyperOS 4 流体モーションを再現する物理演算エンジン。
/// 120Hz 高フレームレート GPU Composition 駆動、操作位置起点の動的キャッチライト、
/// 操作方向・速度に応じた途中反転可能な物理スプリング、空間距離に応じた時間差波及を統合提供する。
/// </summary>
public static class ProgressiveMotion
{
    private static readonly UISettings UiSettings = new();

    public static bool ReduceMotionOverride { get; set; }

    /// <summary>
    /// モーション速度倍率（0.75 = きびきび、1.0 = 標準、1.3 = なめらか）。
    /// </summary>
    public static float SpeedMultiplier { get; set; } = 1.0f;

    /// <summary>
    /// ホバー時の虹色枠ハイライト強度（0.0 = 無効、0.42 = 目に優しい標準、1.0 = 強め）。
    /// </summary>
    public static double RainbowGlowIntensity { get; set; } = 0.42;

    /// <summary>
    /// 虹色枠の回転アニメーション速度（rad/tick、約30fps駆動）。
    /// </summary>
    public static double RainbowOrbitSpeed { get; set; } = 0.032;

    private static readonly ConditionalWeakTable<Border, HoverGlowController> GlowControllers = new();
    private static readonly ConditionalWeakTable<Compositor, CompositionEasingFunction> EntranceEasingCache = new();

    private static CompositionEasingFunction GetEntranceEasing(Compositor comp) =>
        EntranceEasingCache.GetValue(comp, static c => c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f)));

    public static bool IsMotionEnabled => !ReduceMotionOverride && UiSettings.AnimationsEnabled;

    private static TimeSpan ScaledMs(double baseMs) =>
        TimeSpan.FromMilliseconds(Math.Clamp(baseMs * SpeedMultiplier, 20.0, 900.0));

    /// <summary>
    /// ボタン等の操作コントロールへ中断可能な物理スプリング押下・ホバー浮上を付与する。
    /// </summary>
    public static void AttachPressSpring(UIElement element, float pressedScale = 0.976f)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        UpdateCenterPoint(element, visual);

        bool hovered = false;
        if (element is FrameworkElement fe)
        {
            fe.SizeChanged += (_, _) => UpdateCenterPoint(fe, visual);
        }

        void Animate(float scale, float ty)
        {
            UpdateCenterPoint(element, visual);
            if (!IsMotionEnabled)
            {
                visual.Scale = new Vector3(scale, scale, 1f);
                visual.Properties.InsertVector3("Translation", new Vector3(0f, ty, 0f));
                return;
            }

            var comp = visual.Compositor;
            var s = comp.CreateSpringVector3Animation();
            s.Target = "Scale";
            s.FinalValue = new Vector3(scale, scale, 1f);
            s.DampingRatio = 0.84f;
            s.Period = ScaledMs(58);

            var t = comp.CreateSpringVector3Animation();
            t.Target = "Translation";
            t.FinalValue = new Vector3(0f, ty, 0f);
            t.DampingRatio = 0.88f;
            t.Period = ScaledMs(62);

            visual.StartAnimation("Scale", s);
            visual.StartAnimation("Translation", t);
        }

        element.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => { hovered = true; Animate(1.008f, -1.2f); }), true);
        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Animate(pressedScale, 1.0f)), true);
        element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Animate(hovered ? 1.008f : 1f, hovered ? -1.2f : 0f)), true);
        element.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => { hovered = false; Animate(1f, 0f); }), true);
        element.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => { hovered = false; Animate(1f, 0f); }), true);
        element.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => { hovered = false; Animate(1f, 0f); }), true);
    }

    /// <summary>
    /// ウィジェットやカードへ、背景を透けさせないポインター追従型の光沢スポットライトと
    /// 虹色に輝くプリズム枠（BorderBrush）のホバー演出を付与する。
    /// 入力欄等を含むコンテナでも操作を妨げないよう、押下縮小や移動アニメーションは行わない。
    /// </summary>
    public static void AttachHoverGlowRim(Border border, bool secondarySurface = false)
    {
        if (GlowControllers.TryGetValue(border, out _))
        {
            return;
        }

        var controller = new HoverGlowController(border, secondarySurface);
        GlowControllers.Add(border, controller);
        controller.Attach();
    }

    /// <summary>
    /// カードやタイルへポインター追従型スポットライト＋虹色枠ハイライト、方向性微動、物理スプリング押下を付与する。
    /// </summary>
    public static void AttachInteractiveCard(UIElement element, float pressedScale = 0.978f, float hoverLiftY = -2.5f)
    {
        if (element is Border border)
        {
            AttachHoverGlowRim(border);
        }

        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        UpdateCenterPoint(element, visual);

        bool hovered = false;
        bool pressed = false;

        if (element is FrameworkElement fe)
        {
            fe.SizeChanged += (_, _) => UpdateCenterPoint(fe, visual);
        }

        void AnimateState(Point? pointerPos)
        {
            UpdateCenterPoint(element, visual);
            float targetScale = pressed ? pressedScale : (hovered ? 1.007f : 1f);
            float targetY = pressed ? 1.2f : (hovered ? hoverLiftY : 0f);
            float offsetX = 0f;

            if (pointerPos is { } pt && element is FrameworkElement box && box.ActualWidth > 0 && box.ActualHeight > 0)
            {
                float nx = (float)((pt.X / box.ActualWidth) - 0.5) * 2f;
                float ny = (float)((pt.Y / box.ActualHeight) - 0.5) * 2f;
                float strength = pressed ? 2.4f : (hovered ? 1.2f : 0f);
                offsetX = Math.Clamp(nx * strength, -3f, 3f);
                targetY += Math.Clamp(ny * strength * 0.6f, -2f, 2f);
            }

            if (!IsMotionEnabled)
            {
                visual.Scale = new Vector3(targetScale, targetScale, 1f);
                visual.Properties.InsertVector3("Translation", new Vector3(offsetX, targetY, 0f));
                return;
            }

            var comp = visual.Compositor;
            var s = comp.CreateSpringVector3Animation();
            s.Target = "Scale";
            s.FinalValue = new Vector3(targetScale, targetScale, 1f);
            s.DampingRatio = 0.82f;
            s.Period = ScaledMs(62);

            var t = comp.CreateSpringVector3Animation();
            t.Target = "Translation";
            t.FinalValue = new Vector3(offsetX, targetY, 0f);
            t.DampingRatio = 0.86f;
            t.Period = ScaledMs(68);

            visual.StartAnimation("Scale", s);
            visual.StartAnimation("Translation", t);
        }

        element.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, e) =>
        {
            hovered = true;
            AnimateState(e.GetCurrentPoint(element).Position);
        }), true);

        element.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (!hovered && !pressed) return;
            if (pressed) AnimateState(e.GetCurrentPoint(element).Position);
        }), true);

        element.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            pressed = true;
            AnimateState(e.GetCurrentPoint(element).Position);
        }), true);

        element.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            pressed = false;
            AnimateState(e.GetCurrentPoint(element).Position);
        }), true);

        element.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            hovered = false;
            pressed = false;
            AnimateState(null);
        }), true);

        element.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            pressed = false;
            AnimateState(null);
        }), true);

        element.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            hovered = false;
            pressed = false;
            AnimateState(null);
        }), true);
    }

    /// <summary>
    /// Border に対するポインター追従スポットライト＋虹色スペクトル枠のホバー状態を管理するコントローラ。
    /// PointLight を使わず不透明な放射状グラデーションとプリズム線状グラデーションを用いることで、
    /// カード全体が暗く透けて見える現象を防ぎ、光と虹色枠を滑らかに描画する。
    /// </summary>
    private sealed class HoverGlowController
    {
        private readonly Border _border;
        private readonly bool _secondarySurface;
        private DispatcherTimer? _orbitTimer;

        private bool _hovered;
        private bool _hasSavedLocalBackground;
        private object? _savedLocalBackground;
        private bool _hasSavedLocalBorderBrush;
        private object? _savedLocalBorderBrush;

        private RadialGradientBrush? _spotlightBrush;
        private LinearGradientBrush? _rainbowBrush;
        private ElementTheme _cachedTheme;
        private double _normX = 0.5;
        private double _normY = 0.3;
        private double _phase;
        private long _lastPointerTicks;

        public HoverGlowController(Border border, bool secondarySurface)
        {
            _border = border;
            _secondarySurface = secondarySurface;
        }

        private void EnsureTimerStarted()
        {
            if (_orbitTimer is null)
            {
                _orbitTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(33) // 約30fpsで軽量駆動
                };
                _orbitTimer.Tick += (_, _) =>
                {
                    if (!_hovered || !IsMotionEnabled)
                    {
                        _orbitTimer?.Stop();
                        return;
                    }

                    _phase += RainbowOrbitSpeed * SpeedMultiplier * 1.3;
                    if (_phase > Math.PI * 2.0)
                    {
                        _phase -= Math.PI * 2.0;
                    }
                    UpdateRainbowVector();
                };
            }
            _orbitTimer.Start();
        }

        public void Attach()
        {
            _border.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, e) =>
            {
                OnEnter(e.GetCurrentPoint(_border).Position);
            }), true);

            _border.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
            {
                if (!_hovered) return;
                long now = Environment.TickCount64;
                if (now - _lastPointerTicks < 16) return;
                _lastPointerTicks = now;
                UpdatePointer(e.GetCurrentPoint(_border).Position);
            }), true);

            _border.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => OnExit()), true);
            _border.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => OnExit()), true);
            _border.Unloaded += (_, _) => OnExit();
            _border.ActualThemeChanged += (_, _) =>
            {
                _spotlightBrush = null;
                if (_hovered)
                {
                    ApplyGlow();
                }
            };
        }

        private void OnEnter(Point pointerPos)
        {
            if (!_hovered)
            {
                // ホバー前が標準スタイル任せ（Unset）か、呼び出し元が明示的に色を設定したカードかを記録する
                var localBg = _border.ReadLocalValue(Border.BackgroundProperty);
                _hasSavedLocalBackground = localBg != DependencyProperty.UnsetValue;
                _savedLocalBackground = _hasSavedLocalBackground ? localBg : null;

                var localBorder = _border.ReadLocalValue(Border.BorderBrushProperty);
                _hasSavedLocalBorderBrush = localBorder != DependencyProperty.UnsetValue;
                _savedLocalBorderBrush = _hasSavedLocalBorderBrush ? localBorder : null;
            }

            _hovered = true;
            UpdateNormalizedCoordinates(pointerPos);
            ApplyGlow();

            if (IsMotionEnabled && RainbowGlowIntensity > 0.01)
            {
                EnsureTimerStarted();
            }
        }

        private void UpdatePointer(Point pointerPos)
        {
            UpdateNormalizedCoordinates(pointerPos);
            if (_spotlightBrush is not null)
            {
                var pt = new Point(_normX, _normY);
                _spotlightBrush.Center = pt;
                _spotlightBrush.GradientOrigin = pt;
            }
            UpdateRainbowVector();
        }

        private void OnExit()
        {
            if (!_hovered)
            {
                _orbitTimer?.Stop();
                return;
            }

            _hovered = false;
            _orbitTimer?.Stop();

            if (_hasSavedLocalBackground)
            {
                _border.Background = _savedLocalBackground as Brush;
            }
            else
            {
                _border.ClearValue(Border.BackgroundProperty);
            }

            if (_hasSavedLocalBorderBrush)
            {
                _border.BorderBrush = _savedLocalBorderBrush as Brush;
            }
            else
            {
                _border.ClearValue(Border.BorderBrushProperty);
            }
        }

        private void UpdateNormalizedCoordinates(Point pointerPos)
        {
            double w = _border.ActualWidth;
            double h = _border.ActualHeight;
            _normX = w > 1.0 ? Math.Clamp(pointerPos.X / w, 0.05, 0.95) : 0.5;
            _normY = h > 1.0 ? Math.Clamp(pointerPos.Y / h, 0.05, 0.95) : 0.3;
        }

        private void ApplyGlow()
        {
            var theme = _border.ActualTheme;
            if (_spotlightBrush is null || _cachedTheme != theme)
            {
                _cachedTheme = theme;
                _spotlightBrush = BuildSpotlightBrush(theme);
            }

            var pt = new Point(_normX, _normY);
            _spotlightBrush.Center = pt;
            _spotlightBrush.GradientOrigin = pt;
            _border.Background = _spotlightBrush;

            if (RainbowGlowIntensity > 0.01)
            {
                _rainbowBrush ??= BuildRainbowBrush();
                UpdateRainbowVector();
                _border.BorderBrush = _rainbowBrush;
            }
        }

        private RadialGradientBrush BuildSpotlightBrush(ElementTheme theme)
        {
            bool isDark = theme == ElementTheme.Dark;
            Color outerBase = ResolveBaseColor(isDark);

            // 外縁のしっかりした不透明ベース色から、カーソル中心へ向かって控えめに光量を上げる
            Color highlightCore = isDark
                ? LightenColor(outerBase, 18, 240, blueBoost: 10)
                : Color.FromArgb(250, 250, 252, 255);

            Color midHalo = isDark
                ? LightenColor(outerBase, 8, 236, blueBoost: 4)
                : Color.FromArgb(248, 242, 246, 252);

            var brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                RadiusX = 0.72,
                RadiusY = 0.72,
                Center = new Point(_normX, _normY),
                GradientOrigin = new Point(_normX, _normY)
            };
            brush.GradientStops.Add(new GradientStop { Offset = 0.0, Color = highlightCore });
            brush.GradientStops.Add(new GradientStop { Offset = 0.42, Color = midHalo });
            brush.GradientStops.Add(new GradientStop { Offset = 1.0, Color = outerBase });
            return brush;
        }

        private Color ResolveBaseColor(bool isDark)
        {
            if (_hasSavedLocalBackground && _savedLocalBackground is SolidColorBrush solid && solid.Color.A >= 160)
            {
                return solid.Color;
            }

            if (isDark)
            {
                return _secondarySurface
                    ? Color.FromArgb(0xDC, 0x1D, 0x20, 0x27)
                    : Color.FromArgb(0xE8, 0x25, 0x28, 0x30);
            }

            return _secondarySurface
                ? Color.FromArgb(0xEA, 0xF5, 0xF7, 0xFA)
                : Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF);
        }

        private static Color LightenColor(Color c, int delta, byte alpha, int blueBoost = 0) =>
            Color.FromArgb(
                alpha,
                (byte)Math.Clamp(c.R + delta, 0, 255),
                (byte)Math.Clamp(c.G + delta + 2, 0, 255),
                (byte)Math.Clamp(c.B + delta + blueBoost, 0, 255));

        private static LinearGradientBrush BuildRainbowBrush()
        {
            byte alpha = (byte)Math.Clamp((int)Math.Round(210 * RainbowGlowIntensity), 48, 150);
            var brush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            // 目に刺さらない控えめなパステル・プリズム調の虹色グラデーション
            brush.GradientStops.Add(new GradientStop { Offset = 0.00, Color = Color.FromArgb(alpha, 0x67, 0xB8, 0xE3) }); // Soft Sky
            brush.GradientStops.Add(new GradientStop { Offset = 0.17, Color = Color.FromArgb(alpha, 0x8C, 0x96, 0xDF) }); // Soft Indigo
            brush.GradientStops.Add(new GradientStop { Offset = 0.34, Color = Color.FromArgb(alpha, 0xC6, 0x8E, 0xD8) }); // Soft Orchid
            brush.GradientStops.Add(new GradientStop { Offset = 0.51, Color = Color.FromArgb(alpha, 0xD9, 0x8B, 0x9B) }); // Soft Rose
            brush.GradientStops.Add(new GradientStop { Offset = 0.68, Color = Color.FromArgb(alpha, 0xD8, 0xB4, 0x6A) }); // Soft Amber
            brush.GradientStops.Add(new GradientStop { Offset = 0.85, Color = Color.FromArgb(alpha, 0x6B, 0xC4, 0xA2) }); // Soft Mint
            brush.GradientStops.Add(new GradientStop { Offset = 1.00, Color = Color.FromArgb(alpha, 0x67, 0xB8, 0xE3) }); // Wrap Sky
            return brush;
        }

        private void UpdateRainbowVector()
        {
            if (_rainbowBrush is null) return;

            double angle = Math.Atan2(_normY - 0.5, _normX - 0.5) + _phase;
            double dx = 0.65 * Math.Cos(angle);
            double dy = 0.65 * Math.Sin(angle);
            _rainbowBrush.StartPoint = new Point(0.5 + dx, 0.5 + dy);
            _rainbowBrush.EndPoint = new Point(0.5 - dx, 0.5 - dy);
        }
    }

    /// <summary>
    /// 要素へインデックス差に応じた波状スタガー入場アニメーションを付与する。
    /// </summary>
    public static void AnimateEntrance(UIElement element, int staggerIndex = 0, float offsetY = 16f, float offsetX = 0f)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        UpdateCenterPoint(element, visual);

        if (!IsMotionEnabled)
        {
            visual.Opacity = 1f;
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }

        TimeSpan delay = TimeSpan.FromMilliseconds(Math.Clamp(staggerIndex, 0, 7) * 20 * SpeedMultiplier);
        var comp = visual.Compositor;

        float startY = offsetY < 0f ? Math.Abs(offsetY) : offsetY;
        visual.Opacity = 0f;
        visual.Scale = new Vector3(0.975f, 0.975f, 1f);
        visual.Properties.InsertVector3("Translation", new Vector3(offsetX, startY, 0f));

        var scaleSpring = comp.CreateSpringVector3Animation();
        scaleSpring.Target = "Scale";
        scaleSpring.FinalValue = Vector3.One;
        scaleSpring.DampingRatio = 0.88f;
        scaleSpring.Period = ScaledMs(76);
        scaleSpring.DelayTime = delay;

        var transSpring = comp.CreateSpringVector3Animation();
        transSpring.Target = "Translation";
        transSpring.FinalValue = Vector3.Zero;
        transSpring.DampingRatio = 0.88f;
        transSpring.Period = ScaledMs(76);
        transSpring.DelayTime = delay;

        var fade = comp.CreateScalarKeyFrameAnimation();
        fade.Target = "Opacity";
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, GetEntranceEasing(comp));
        fade.Duration = ScaledMs(220);
        fade.DelayTime = delay;

        visual.StartAnimation("Scale", scaleSpring);
        visual.StartAnimation("Translation", transSpring);
        visual.StartAnimation("Opacity", fade);
    }

    /// <summary>
    /// 2次元グリッド上の座標 (row, col) の距離に応じた波紋状スタガー入場（下から）を実行する。
    /// </summary>
    public static void AnimateSpatialStagger(UIElement element, int row, int col)
    {
        int distance = row + col;
        AnimateEntrance(element, distance, offsetY: 16f, offsetX: 0f);
    }

    /// <summary>
    /// 画面・タブ切替時にスケール・位置・不透明度を物理スプリングで下から連続補間する。
    /// </summary>
    public static void AnimatePageEnter(UIElement element, bool forward = true)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        UpdateCenterPoint(element, visual);

        if (!IsMotionEnabled)
        {
            visual.Opacity = 1f;
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }

        var comp = visual.Compositor;
        visual.Opacity = 0f;
        visual.Scale = new Vector3(0.978f, 0.978f, 1f);
        visual.Properties.InsertVector3("Translation", new Vector3(0f, forward ? 16f : 12f, 0f));

        var scaleAnim = comp.CreateSpringVector3Animation();
        scaleAnim.Target = "Scale";
        scaleAnim.FinalValue = Vector3.One;
        scaleAnim.DampingRatio = 0.88f;
        scaleAnim.Period = ScaledMs(78);

        var transAnim = comp.CreateSpringVector3Animation();
        transAnim.Target = "Translation";
        transAnim.FinalValue = Vector3.Zero;
        transAnim.DampingRatio = 0.88f;
        transAnim.Period = ScaledMs(78);

        var fadeAnim = comp.CreateScalarKeyFrameAnimation();
        fadeAnim.Target = "Opacity";
        fadeAnim.InsertKeyFrame(0f, 0f);
        fadeAnim.InsertKeyFrame(1f, 1f, GetEntranceEasing(comp));
        fadeAnim.Duration = ScaledMs(200);

        visual.StartAnimation("Scale", scaleAnim);
        visual.StartAnimation("Translation", transAnim);
        visual.StartAnimation("Opacity", fadeAnim);
    }

    /// <summary>
    /// スクロール量に連動してヘッダー等のサブ要素を流体的に追従・視差移動させる。
    /// </summary>
    public static void AttachScrollLinkedHeader(ScrollViewer scroll, UIElement headerElement)
    {
        var visual = ElementCompositionPreview.GetElementVisual(headerElement);
        ElementCompositionPreview.SetIsTranslationEnabled(headerElement, true);

        scroll.ViewChanged += (_, _) =>
        {
            if (!IsMotionEnabled)
            {
                visual.Opacity = 1f;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                return;
            }
            double offset = Math.Clamp(scroll.VerticalOffset, 0.0, 120.0);
            float t = (float)(offset / 120.0);
            visual.Opacity = 1f - t * 0.25f;
            visual.Properties.InsertVector3("Translation", new Vector3(0f, -t * 6f, 0f));
        };
    }

    /// <summary>
    /// ProgressBar の値をゼロ起点から目標値へ指数減衰補間し、XP やゲージ上昇を滑らかに見せる。
    /// </summary>
    public static void AnimateProgressValue(ProgressBar bar, double targetValue)
    {
        double clamped = Math.Clamp(targetValue, bar.Minimum, bar.Maximum);
        if (!IsMotionEnabled)
        {
            bar.Value = clamped;
            return;
        }

        bar.Value = bar.Minimum;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        int steps = 0;
        timer.Tick += (_, _) =>
        {
            steps++;
            double diff = clamped - bar.Value;
            if (Math.Abs(diff) < 0.35 || steps > 40)
            {
                bar.Value = clamped;
                timer.Stop();
            }
            else
            {
                bar.Value += diff * 0.22;
            }
        };
        timer.Start();
    }

    /// <summary>
    /// NavigationView の選択インジケーター等を GPU Composition スプリングで滑らかに並行移動させる。
    /// </summary>
    public static void AnimateTranslation(UIElement element, float targetX, float targetY, bool animate = true, double periodMs = 68.0, float dampingRatio = 0.84f)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var finalVec = new Vector3(targetX, targetY, 0f);

        if (!animate || !IsMotionEnabled)
        {
            visual.Properties.InsertVector3("Translation", finalVec);
            return;
        }

        var comp = visual.Compositor;
        var spring = comp.CreateSpringVector3Animation();
        spring.Target = "Translation";
        spring.FinalValue = finalVec;
        spring.DampingRatio = dampingRatio;
        spring.Period = ScaledMs(periodMs);
        visual.StartAnimation("Translation", spring);
    }

    /// <summary>
    /// 右下通知カードを指定時間かけて横・下方向へ滑らかに退避フェードアウトさせる。
    /// </summary>
    public static void AnimateDismissSlideOut(UIElement element, float offsetX = 24f, float offsetY = 10f, Action? onCompleted = null)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);

        if (!IsMotionEnabled)
        {
            visual.Opacity = 0f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            onCompleted?.Invoke();
            return;
        }

        var comp = visual.Compositor;
        var batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);
        var duration = ScaledMs(180);

        var fade = comp.CreateScalarKeyFrameAnimation();
        fade.Target = "Opacity";
        fade.InsertKeyFrame(1f, 0f);
        fade.Duration = duration;

        var slide = comp.CreateVector3KeyFrameAnimation();
        slide.Target = "Translation";
        slide.InsertKeyFrame(1f, new Vector3(offsetX, offsetY, 0f), GetEntranceEasing(comp));
        slide.Duration = duration;

        if (onCompleted is not null)
        {
            batch.Completed += (_, _) => onCompleted();
        }
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation", slide);
        batch.End();
    }

    /// <summary>
    /// トースト通知の残り時間バーを左端起点で 1.0 → 0.0 へ GPU 補間縮小する。
    /// </summary>
    public static void AnimateLinearScaleXCountdown(UIElement element, TimeSpan duration)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = Vector3.Zero;

        if (!IsMotionEnabled)
        {
            visual.Scale = new Vector3(1f, 1f, 1f);
            return;
        }

        var comp = visual.Compositor;
        visual.Scale = new Vector3(1f, 1f, 1f);
        var anim = comp.CreateVector3KeyFrameAnimation();
        anim.Target = "Scale";
        anim.InsertKeyFrame(0f, new Vector3(1f, 1f, 1f));
        anim.InsertKeyFrame(1f, new Vector3(0f, 1f, 1f), comp.CreateLinearEasingFunction());
        anim.Duration = duration;
        visual.StartAnimation("Scale", anim);
    }

    private static void UpdateCenterPoint(UIElement element, Visual visual)
    {
        if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
        {
            visual.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);
        }
    }
}
