using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using WDidUDo.Core;
using WDidUDo.Native;

namespace WDidUDo.UI;

/// <summary>
/// Native WPF per-pixel transparent, always-on-top, optionally click-through floating overlay.
/// Mirrors wwwroot/ggst-renderer.js geometry and authentic GGST purple->red polyline stick trail.
///
/// Optimized for 60fps-locked fighting games:
/// - Instant (0ms) event-driven ball &amp; button response on key change
/// - 60fps-paced zero-allocation DrawingContext stick trail fade that sleeps at 0% CPU when idle
/// - Pre-frozen vector brushes &amp; radial shadow gradients (zero software DropShadowEffect shaders)
/// </summary>
public partial class OverlayWindow : Window
{
    private const double LogicalWidth = 448;
    private const double LogicalHeight = 204;

    private const double Gx = 104;
    private const double Gy = 102;
    private const double Corner = 66;
    private const double Edge = 76;

    // 60fps frame pacing threshold (~16.2ms allows clean lock on 60/120/144/240Hz displays)
    private static readonly long MinTrailFrameIntervalTicks = (long)(Stopwatch.Frequency * 0.0162);

    internal static readonly Dictionary<int, Point> DirPos = new()
    {
        [7] = new Point(Gx - Corner, Gy - Corner),
        [8] = new Point(Gx, Gy - Edge),
        [9] = new Point(Gx + Corner, Gy - Corner),
        [4] = new Point(Gx - Edge, Gy),
        [5] = new Point(Gx, Gy),
        [6] = new Point(Gx + Edge, Gy),
        [1] = new Point(Gx - Corner, Gy + Corner),
        [2] = new Point(Gx, Gy + Edge),
        [3] = new Point(Gx + Corner, Gy + Corner),
    };

    private sealed record ButtonSpec(
        string Id,
        double X,
        double Y,
        Color BaseColor,
        Color ActiveColor,
        string Kind,
        string? Label = null);

    private static readonly ButtonSpec[] ButtonSpecs =
    [
        new(ActionIds.P,     234, 54,  FromHex("#A55EEA"), FromHex("#D6A8FF"), "text",   "P"),
        new(ActionIds.K,     288, 54,  FromHex("#2E9BFF"), FromHex("#8AD0FF"), "text",   "K"),
        new(ActionIds.S,     342, 54,  FromHex("#19B573"), FromHex("#69F5B5"), "text",   "S"),
        new(ActionIds.HS,    396, 54,  FromHex("#DC2626"), FromHex("#FF7070"), "text",   "HS"),
        new(ActionIds.D,     234, 108, FromHex("#EA7B15"), FromHex("#FFB866"), "text",   "D"),
        new(ActionIds.Dash,  288, 108, FromHex("#B4B9C2"), Colors.White,       "dash"),
        new(ActionIds.RC,    342, 108, FromHex("#D81B60"), FromHex("#FF6DA3"), "text",   "RC"),
        new(ActionIds.Taunt, 396, 108, FromHex("#C2B854"), FromHex("#FFF380"), "taunt"),
        new(ActionIds.FD,    234, 162, FromHex("#279960"), FromHex("#6CF2A8"), "shield"),
    ];

    private sealed class ButtonVisuals
    {
        public required ButtonSpec Spec { get; init; }
        public required SolidColorBrush BaseBrush { get; init; }
        public required SolidColorBrush ActiveBrush { get; init; }
        public required Ellipse TintCircle { get; init; }
        public required UIElement ActiveRingGroup { get; init; }
        public TextBlock? LabelText { get; init; }
        public List<Shape> IconShapes { get; } = [];
        public bool IsPressed { get; set; }
    }

    private readonly InputStateEngine _engine;
    private readonly StickTrailTracker _trailTracker = new();
    private readonly Dictionary<string, ButtonVisuals> _buttonVisuals = new(StringComparer.OrdinalIgnoreCase);

    private Rectangle _panelRect = null!;
    private StickTrailVisual _trailVisual = null!;
    private Canvas _ballContainer = null!;
    private Canvas _ballDashOverlay = null!;

    private AppConfig _config;
    private InputSnapshot _latestSnapshot;
    private long _lastAppliedSequence = -1;
    private long _lastTrailFrameTicks;
    private bool _trailLoopSubscribed;
    private bool _handleReady;
    private bool _initialPositionApplied;

    public OverlayWindow(InputStateEngine engine, ConfigStore configStore)
    {
        _ = configStore; // Config mutations route centrally through InputStateEngine
        InitializeComponent();

        _engine = engine;
        _config = _engine.GetConfig();
        _latestSnapshot = _engine.GetSnapshot();

        BuildVectorScene();

        SourceInitialized += (_, _) =>
        {
            _handleReady = true;
            WindowInterop.ApplyOverlayWindowStyles(this, _config.Appearance.ClickThrough);
        };

        ApplyConfig(_config, syncVisibility: false);
        ApplySnapshot(_latestSnapshot);

        _engine.StateChanged += OnEngineStateChanged;
        _engine.ConfigChanged += OnEngineConfigChanged;
        IsVisibleChanged += OnWindowVisibleChanged;
        Closed += OnWindowClosed;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _engine.StateChanged -= OnEngineStateChanged;
        _engine.ConfigChanged -= OnEngineConfigChanged;
        IsVisibleChanged -= OnWindowVisibleChanged;
        StopTrailLoop();
    }

    private void OnWindowVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            StopTrailLoop();
        }
        else if (_config.Appearance.ShowStickTrail && _trailTracker.HasSegments)
        {
            _trailVisual.InvalidateVisual();
            StartTrailLoop();
        }
    }

    private void OnEngineStateChanged(InputSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
    }

    private void OnEngineConfigChanged(AppConfig config)
    {
        Dispatcher.BeginInvoke(() => ApplyConfig(config));
    }

    private void StageCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_config.Appearance.ClickThrough) return;
        try
        {
            DragMove();
            var (clampedLeft, clampedTop) = WindowInterop.ClampToVirtualScreen(Left, Top, Width, Height);
            Left = clampedLeft;
            Top = clampedTop;

            // Push dragged coordinates back into InputStateEngine so ControlWindow & Web Studio stay in sync
            _config = _engine.MutateConfig(cfg =>
            {
                cfg.Appearance.WindowLeft = clampedLeft;
                cfg.Appearance.WindowTop = clampedTop;
            });
        }
        catch
        {
            // Ignore drag cancel exceptions
        }
    }

    public void ApplyConfig(AppConfig cfg, bool syncVisibility = true)
    {
        _config = cfg.Clone();
        var app = _config.Appearance;

        double opacity = Math.Clamp(app.PanelOpacity, 0.0, 1.0);
        byte fillAlpha = (byte)Math.Round(opacity * 255);
        byte borderAlpha = (byte)Math.Round(opacity * 0.65 * 255);
        _panelRect.Fill = CreateFrozenBrush(Color.FromArgb(fillAlpha, 224, 224, 228));
        _panelRect.Stroke = opacity <= 0.02
            ? Brushes.Transparent
            : CreateFrozenBrush(Color.FromArgb(borderAlpha, 255, 255, 255));

        double scale = Math.Clamp(app.Scale, 0.5, 2.5);
        RootScale.ScaleX = scale;
        RootScale.ScaleY = scale;
        Width = Math.Ceiling((LogicalWidth + 16) * scale);
        Height = Math.Ceiling((LogicalHeight + 16) * scale);

        if (app.WindowLeft.HasValue && app.WindowTop.HasValue)
        {
            var (clampedLeft, clampedTop) = WindowInterop.ClampToVirtualScreen(
                app.WindowLeft.Value, app.WindowTop.Value, Width, Height);
            if (Math.Abs(Left - clampedLeft) > 0.5) Left = clampedLeft;
            if (Math.Abs(Top - clampedTop) > 0.5) Top = clampedTop;
            _initialPositionApplied = true;
        }
        else if (!_initialPositionApplied)
        {
            var (clampedLeft, clampedTop) = WindowInterop.ClampToVirtualScreen(40, 40, Width, Height);
            Left = clampedLeft;
            Top = clampedTop;
            _initialPositionApplied = true;
        }

        if (_handleReady)
        {
            WindowInterop.ApplyOverlayWindowStyles(this, app.ClickThrough);
        }

        _trailVisual.Configure(app.ShowStickTrail, app.TrailDurationMs);
        if (!app.ShowStickTrail)
        {
            StopTrailLoop();
            _trailVisual.InvalidateVisual();
        }
        else if (_trailTracker.HasSegments && IsVisible)
        {
            _trailVisual.InvalidateVisual();
            StartTrailLoop();
        }

        if (syncVisibility)
        {
            if (app.ShowDesktopOverlay)
            {
                if (!IsVisible) Show();
            }
            else
            {
                if (IsVisible) Hide();
            }
        }

        UpdateDashBallOverlay();
    }

    private void ApplySnapshot(InputSnapshot snapshot)
    {
        if (snapshot.Sequence < _lastAppliedSequence) return;
        _lastAppliedSequence = snapshot.Sequence;
        _latestSnapshot = snapshot;

        int dir = snapshot.Direction is >= 1 and <= 9 ? snapshot.Direction : 5;
        long nowMs = NowMs();

        bool moved = _trailTracker.RecordDirection(dir, nowMs);

        Point pt = DirPos[dir];
        Canvas.SetLeft(_ballContainer, pt.X);
        Canvas.SetTop(_ballContainer, pt.Y);

        if (moved && _config.Appearance.ShowStickTrail && IsVisible)
        {
            // Render new trail segment immediately with 0ms latency, then animate 60fps fade
            _lastTrailFrameTicks = Stopwatch.GetTimestamp();
            _trailVisual.InvalidateVisual();
            StartTrailLoop();
        }

        var activeButtons = snapshot.ActiveButtons;
        foreach (var kv in _buttonVisuals)
        {
            bool isPressed = ContainsOrdinalIgnoreCase(activeButtons, kv.Key);
            SetButtonPressed(kv.Value, isPressed);
        }

        UpdateDashBallOverlay();
    }

    private static bool ContainsOrdinalIgnoreCase(IReadOnlyList<string> list, string target)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void UpdateDashBallOverlay()
    {
        bool dashPressed = ContainsOrdinalIgnoreCase(_latestSnapshot.ActiveButtons, ActionIds.Dash);
        bool show = _config.Appearance.ShowDashOnBall && dashPressed;
        _ballDashOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartTrailLoop()
    {
        if (_trailLoopSubscribed) return;
        CompositionTarget.Rendering += OnRenderFrame;
        _trailLoopSubscribed = true;
    }

    private void StopTrailLoop()
    {
        if (!_trailLoopSubscribed) return;
        CompositionTarget.Rendering -= OnRenderFrame;
        _trailLoopSubscribed = false;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        if (!IsVisible || !_config.Appearance.ShowStickTrail)
        {
            StopTrailLoop();
            return;
        }

        // Lock trail decay redraws to 60fps (matching GGST's 60fps engine lock) on 144/240Hz monitors
        long nowTicks = Stopwatch.GetTimestamp();
        if (nowTicks - _lastTrailFrameTicks < MinTrailFrameIntervalTicks)
        {
            return;
        }
        _lastTrailFrameTicks = nowTicks;

        long nowMs = nowTicks * 1000L / Stopwatch.Frequency;
        int duration = Math.Max(60, _config.Appearance.TrailDurationMs);
        _trailTracker.Prune(nowMs, duration);
        _trailVisual.InvalidateVisual();

        // Sleep completely (0% CPU/GPU) as soon as the last trail segment finishes fading
        if (!_trailTracker.HasSegments)
        {
            StopTrailLoop();
        }
    }

    private void BuildVectorScene()
    {
        StageCanvas.Children.Clear();
        _buttonVisuals.Clear();

        // Shared frozen vector shadow & glow brushes (replaces 19 software DropShadowEffects)
        RadialGradientBrush dropShadowGrad = BuildFrozenRadialShadowBrush();
        RadialGradientBrush activeGlowGrad = BuildFrozenActiveGlowBrush();

        // 1. Outer translucent light-grey rounded panel
        _panelRect = new Rectangle
        {
            Width = LogicalWidth - 8,
            Height = LogicalHeight - 8,
            RadiusX = 18,
            RadiusY = 18,
            StrokeThickness = 1.2
        };
        Canvas.SetLeft(_panelRect, 4);
        Canvas.SetTop(_panelRect, 4);
        StageCanvas.Children.Add(_panelRect);

        // 2. Convex pillow-square 8-way restrictor gate
        Geometry gateGeo = BuildGateGeometry();
        StageCanvas.Children.Add(new Path
        {
            Data = gateGeo,
            Fill = CreateFrozenBrush(Color.FromArgb(220, 122, 122, 126)),
            Stroke = CreateFrozenBrush(FromHex("#2E2E33")),
            StrokeThickness = 4.8,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        });
        StageCanvas.Children.Add(new Path
        {
            Data = gateGeo,
            Fill = Brushes.Transparent,
            Stroke = CreateFrozenBrush(FromHex("#D6D6DA")),
            StrokeThickness = 2.6,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        });

        // 8 perimeter directional anchor dots
        Brush dotFill = CreateFrozenBrush(FromHex("#DCDCE0"));
        Brush dotStroke = CreateFrozenBrush(FromHex("#3A3A40"));
        foreach (int d in new[] { 7, 8, 9, 4, 6, 1, 2, 3 })
        {
            Point pt = DirPos[d];
            var dot = new Ellipse
            {
                Width = 10.8,
                Height = 10.8,
                Fill = dotFill,
                Stroke = dotStroke,
                StrokeThickness = 1.3,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(dot, pt.X - 5.4);
            Canvas.SetTop(dot, pt.Y - 5.4);
            StageCanvas.Children.Add(dot);
        }

        // 3. Zero-allocation DrawingContext flat polyline trail layer
        _trailVisual = new StickTrailVisual(_trailTracker)
        {
            Width = LogicalWidth,
            Height = LogicalHeight,
            IsHitTestVisible = false
        };
        StageCanvas.Children.Add(_trailVisual);

        // 4. Glossy 3D orange-red arcade ball-top
        _ballContainer = new Canvas { IsHitTestVisible = false };
        Canvas.SetLeft(_ballContainer, Gx);
        Canvas.SetTop(_ballContainer, Gy);

        var ballShadow = new Ellipse
        {
            Width = 51,
            Height = 51,
            Fill = dropShadowGrad,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ballShadow, -25.5);
        Canvas.SetTop(ballShadow, -23.5);
        _ballContainer.Children.Add(ballShadow);

        var ballGrad = new RadialGradientBrush
        {
            Center = new Point(0.34, 0.30),
            GradientOrigin = new Point(0.30, 0.26),
            RadiusX = 0.68,
            RadiusY = 0.68
        };
        ballGrad.GradientStops.Add(new GradientStop(Colors.White, 0.0));
        ballGrad.GradientStops.Add(new GradientStop(FromHex("#FF9966"), 0.16));
        ballGrad.GradientStops.Add(new GradientStop(FromHex("#E8360E"), 0.42));
        ballGrad.GradientStops.Add(new GradientStop(FromHex("#A81800"), 0.78));
        ballGrad.GradientStops.Add(new GradientStop(FromHex("#5E0800"), 1.0));
        ballGrad.Freeze();

        var ball = new Ellipse
        {
            Width = 43,
            Height = 43,
            Fill = ballGrad,
            Stroke = CreateFrozenBrush(FromHex("#400A00")),
            StrokeThickness = 1.5
        };
        Canvas.SetLeft(ball, -21.5);
        Canvas.SetTop(ball, -21.5);
        _ballContainer.Children.Add(ball);

        // Authentic Dash-on-ball overlay
        _ballDashOverlay = new Canvas { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        var dashDisc = new Ellipse
        {
            Width = 43,
            Height = 43,
            Fill = CreateFrozenBrush(Color.FromArgb(185, 20, 20, 24)),
            Stroke = Brushes.White,
            StrokeThickness = 2.4
        };
        Canvas.SetLeft(dashDisc, -21.5);
        Canvas.SetTop(dashDisc, -21.5);
        _ballDashOverlay.Children.Add(dashDisc);
        foreach (var sh in CreateDashIconShapes(Brushes.White, 0, 0, 1.15))
        {
            _ballDashOverlay.Children.Add(sh);
        }
        _ballContainer.Children.Add(_ballDashOverlay);

        StageCanvas.Children.Add(_ballContainer);

        // 5. Right 9 GGST circular buttons
        var btnGrad = new RadialGradientBrush
        {
            Center = new Point(0.40, 0.32),
            GradientOrigin = new Point(0.40, 0.32),
            RadiusX = 0.72,
            RadiusY = 0.72
        };
        btnGrad.GradientStops.Add(new GradientStop(FromHex("#2B2B30"), 0.0));
        btnGrad.GradientStops.Add(new GradientStop(FromHex("#151518"), 0.75));
        btnGrad.GradientStops.Add(new GradientStop(FromHex("#0A0A0C"), 1.0));
        btnGrad.Freeze();

        Brush btnStrokeBrush = CreateFrozenBrush(FromHex("#060608"));
        Brush innerRimBrush = CreateFrozenBrush(Color.FromArgb(30, 255, 255, 255));
        FontFamily btnFont = new("Segoe UI");

        foreach (var spec in ButtonSpecs)
        {
            SolidColorBrush baseColorBrush = CreateFrozenBrush(spec.BaseColor);
            SolidColorBrush activeColorBrush = CreateFrozenBrush(spec.ActiveColor);

            var btnShadow = new Ellipse
            {
                Width = 53,
                Height = 53,
                Fill = dropShadowGrad,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(btnShadow, spec.X - 26.5);
            Canvas.SetTop(btnShadow, spec.Y - 24.5);
            StageCanvas.Children.Add(btnShadow);

            var baseCircle = new Ellipse
            {
                Width = 45,
                Height = 45,
                Fill = btnGrad,
                Stroke = btnStrokeBrush,
                StrokeThickness = 1.8,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(baseCircle, spec.X - 22.5);
            Canvas.SetTop(baseCircle, spec.Y - 22.5);
            StageCanvas.Children.Add(baseCircle);

            var innerRim = new Ellipse
            {
                Width = 41.2,
                Height = 41.2,
                Stroke = innerRimBrush,
                StrokeThickness = 1.1,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(innerRim, spec.X - 20.6);
            Canvas.SetTop(innerRim, spec.Y - 20.6);
            StageCanvas.Children.Add(innerRim);

            var tintCircle = new Ellipse
            {
                Width = 42.4,
                Height = 42.4,
                Fill = baseColorBrush,
                Opacity = 0,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(tintCircle, spec.X - 21.2);
            Canvas.SetTop(tintCircle, spec.Y - 21.2);
            StageCanvas.Children.Add(tintCircle);

            // Vector glow + crisp white ring (hardware-accelerated, zero DropShadowEffect)
            var activeRingGroup = new Canvas
            {
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            var glowHalo = new Ellipse
            {
                Width = 58,
                Height = 58,
                Fill = activeGlowGrad,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(glowHalo, spec.X - 29);
            Canvas.SetTop(glowHalo, spec.Y - 29);
            activeRingGroup.Children.Add(glowHalo);

            var activeRing = new Ellipse
            {
                Width = 45.6,
                Height = 45.6,
                Stroke = Brushes.White,
                StrokeThickness = 2.8,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(activeRing, spec.X - 22.8);
            Canvas.SetTop(activeRing, spec.Y - 22.8);
            activeRingGroup.Children.Add(activeRing);
            StageCanvas.Children.Add(activeRingGroup);

            TextBlock? labelText = null;
            if (spec.Kind == "text")
            {
                bool multi = (spec.Label?.Length ?? 0) > 1;
                labelText = new TextBlock
                {
                    Text = spec.Label,
                    Width = 44,
                    TextAlignment = TextAlignment.Center,
                    FontFamily = btnFont,
                    FontSize = multi ? 21 : 26,
                    FontWeight = multi ? FontWeights.SemiBold : FontWeights.Medium,
                    Foreground = baseColorBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(labelText, spec.X - 22);
                Canvas.SetTop(labelText, spec.Y - (multi ? 14 : 18));
                StageCanvas.Children.Add(labelText);
            }

            var visuals = new ButtonVisuals
            {
                Spec = spec,
                BaseBrush = baseColorBrush,
                ActiveBrush = activeColorBrush,
                TintCircle = tintCircle,
                ActiveRingGroup = activeRingGroup,
                LabelText = labelText
            };

            if (spec.Kind == "dash")
            {
                foreach (var sh in CreateDashIconShapes(baseColorBrush, spec.X, spec.Y, 1.12))
                {
                    StageCanvas.Children.Add(sh);
                    visuals.IconShapes.Add(sh);
                }
            }
            else if (spec.Kind == "taunt")
            {
                foreach (var sh in CreateTauntIconShapes(baseColorBrush, spec.X, spec.Y))
                {
                    StageCanvas.Children.Add(sh);
                    visuals.IconShapes.Add(sh);
                }
            }
            else if (spec.Kind == "shield")
            {
                foreach (var sh in CreateShieldIconShapes(baseColorBrush, spec.X, spec.Y))
                {
                    StageCanvas.Children.Add(sh);
                    visuals.IconShapes.Add(sh);
                }
            }

            _buttonVisuals[spec.Id] = visuals;
        }
    }

    private static void SetButtonPressed(ButtonVisuals vis, bool pressed)
    {
        if (vis.IsPressed == pressed) return;
        vis.IsPressed = pressed;

        SolidColorBrush brush = pressed ? vis.ActiveBrush : vis.BaseBrush;

        vis.TintCircle.Opacity = pressed ? (vis.Spec.Id == ActionIds.Dash ? 0.28 : 0.32) : 0.0;
        vis.ActiveRingGroup.Visibility = pressed ? Visibility.Visible : Visibility.Collapsed;

        if (vis.LabelText is not null)
        {
            vis.LabelText.Foreground = brush;
        }

        foreach (var sh in vis.IconShapes)
        {
            if (sh.Tag as string == "tongue-line") continue;
            if (sh.Fill is not null && sh.Fill != Brushes.Transparent)
            {
                sh.Fill = brush;
            }
            if (sh.Stroke is not null && sh.Stroke != Brushes.Transparent)
            {
                sh.Stroke = pressed && vis.Spec.Kind == "shield" ? Brushes.White : brush;
            }
        }
    }

    private static RadialGradientBrush BuildFrozenRadialShadowBrush()
    {
        var grad = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(145, 0, 0, 0), 0.0));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(135, 0, 0, 0), 0.76));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(45, 0, 0, 0), 0.90));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0));
        grad.Freeze();
        return grad;
    }

    private static RadialGradientBrush BuildFrozenActiveGlowBrush()
    {
        var grad = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.68));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(170, 255, 255, 255), 0.79));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(70, 255, 255, 255), 0.90));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
        grad.Freeze();
        return grad;
    }

    private static Geometry BuildGateGeometry()
    {
        Point p7 = DirPos[7], p8 = DirPos[8], p9 = DirPos[9];
        Point p6 = DirPos[6], p3 = DirPos[3], p2 = DirPos[2];
        Point p1 = DirPos[1], p4 = DirPos[4];

        double cTopY = 2 * p8.Y - 0.5 * (p7.Y + p9.Y);
        double cRightX = 2 * p6.X - 0.5 * (p9.X + p3.X);
        double cBotY = 2 * p2.Y - 0.5 * (p3.Y + p1.Y);
        double cLeftX = 2 * p4.X - 0.5 * (p1.X + p7.X);

        var fig = new PathFigure { StartPoint = p7, IsClosed = true, IsFilled = true };
        fig.Segments.Add(new QuadraticBezierSegment(new Point(Gx, cTopY), p9, true));
        fig.Segments.Add(new QuadraticBezierSegment(new Point(cRightX, Gy), p3, true));
        fig.Segments.Add(new QuadraticBezierSegment(new Point(Gx, cBotY), p1, true));
        fig.Segments.Add(new QuadraticBezierSegment(new Point(cLeftX, Gy), p7, true));

        var geo = new PathGeometry([fig]);
        geo.Freeze();
        return geo;
    }

    private static List<Shape> CreateDashIconShapes(Brush brush, double cx, double cy, double scale)
    {
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(scale, scale));
        tg.Children.Add(new TranslateTransform(cx, cy));
        tg.Freeze();

        return
        [
            MakeTransformedPath("M 4,-11.6 A 3.1,3.1 0 1 1 3.99,-11.6 Z", brush, null, 0, tg),
            MakeTransformedPath("M 2.5,-4.5 L -1.5,2", null, brush, 3.2, tg),
            MakeTransformedPath("M -6.5,-2 L -1.5,-5 L 2,-4 L 7.5,-2.5", null, brush, 2.3, tg),
            MakeTransformedPath("M -1.5,2 L 4.5,3.5 L 2.2,10", null, brush, 2.7, tg),
            MakeTransformedPath("M -1.5,2 L -6.5,6.8 L -9.5,10.2", null, brush, 2.6, tg),
            MakeTransformedPath("M -11,-3.5 L -7.5,-3.5", null, brush, 1.4, tg, 0.75),
            MakeTransformedPath("M -12,1.5 L -8.5,1.5", null, brush, 1.4, tg, 0.75),
        ];
    }

    private static List<Shape> CreateTauntIconShapes(Brush brush, double cx, double cy)
    {
        var tr = new TranslateTransform(cx, cy);
        tr.Freeze();
        var tongueLine = MakeTransformedPath("M 0,4.5 L 0,8.4", null, CreateFrozenBrush(FromHex("#151518")), 1.2, tr);
        tongueLine.Tag = "tongue-line";

        return
        [
            MakeTransformedPath("M 0,-14 A 14,14 0 1 1 -0.01,-14 Z", null, brush, 2.0, tr),
            MakeTransformedPath("M -5.2,-6.8 A 3.4,3.4 0 1 1 -5.21,-6.8 Z", null, brush, 1.8, tr),
            MakeTransformedPath("M -5.0,-4.5 A 1.3,1.3 0 1 1 -5.01,-4.5 Z", brush, null, 0, tr),
            MakeTransformedPath("M 5.4,-7.8 A 4.0,4.0 0 1 1 5.39,-7.8 Z", null, brush, 1.8, tr),
            MakeTransformedPath("M 5.1,-5.0 A 1.4,1.4 0 1 1 5.09,-5.0 Z", brush, null, 0, tr),
            MakeTransformedPath("M -6.2,3.2 Q 0,5.5 6.2,3.2", null, brush, 1.8, tr),
            MakeTransformedPath("M -3.2,4.3 L -3.2,8.2 Q 0,11.4 3.2,8.2 L 3.2,4.3 Z", brush, brush, 1.0, tr),
            tongueLine
        ];
    }

    private static List<Shape> CreateShieldIconShapes(Brush brush, double cx, double cy)
    {
        var tr = new TranslateTransform(cx, cy);
        tr.Freeze();
        return
        [
            MakeTransformedPath(
                "M 0,-13 L 10.5,-9.5 L 10.5,-0.8 C 10.5,6.2 5.4,10.8 0,13.4 C -5.4,10.8 -10.5,6.2 -10.5,-0.8 L -10.5,-9.5 Z",
                brush, brush, 1.2, tr)
        ];
    }

    private static Path MakeTransformedPath(string data, Brush? fill, Brush? stroke, double thickness, Transform transform, double opacity = 1.0)
    {
        var geo = Geometry.Parse(data);
        geo.Freeze();
        return new Path
        {
            Data = geo,
            Fill = fill ?? Brushes.Transparent,
            Stroke = stroke ?? Brushes.Transparent,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            RenderTransform = transform,
            Opacity = opacity,
            IsHitTestVisible = false
        };
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    internal static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static Color FromHex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    internal static long NowMs() => Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;

    /// <summary>
    /// Zero-allocation stick trail visual using a 128-entry pre-frozen Pen/Brush lookup table.
    /// Eliminates per-frame WPF Shape/UIElement creation and layout passes.
    /// </summary>
    private sealed class StickTrailVisual : FrameworkElement
    {
        private const int LutSteps = 128;
        private static readonly (Pen Pen, SolidColorBrush Brush, double DotRadius)[] StyleLut = BuildStyleLut();

        private readonly StickTrailTracker _tracker;
        private bool _enabled = true;
        private int _durationMs = 320;

        public StickTrailVisual(StickTrailTracker tracker)
        {
            _tracker = tracker;
        }

        public void Configure(bool enabled, int durationMs)
        {
            _enabled = enabled;
            _durationMs = Math.Max(60, durationMs);
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (!_enabled || !_tracker.HasSegments) return;

            long nowMs = NowMs();
            var segments = _tracker.GetActiveSegments(nowMs, _durationMs);
            if (segments.Count == 0) return;

            for (int i = 0; i < segments.Count; i++)
            {
                TrailSegment seg = segments[i];
                double ageRatio = Math.Clamp((double)(nowMs - seg.CreatedAtMs) / _durationMs, 0.0, 1.0);
                int idx = Math.Clamp((int)Math.Round(ageRatio * (LutSteps - 1)), 0, LutSteps - 1);
                var style = StyleLut[idx];

                Point pFrom = DirPos[seg.FromDir];
                Point pTo = DirPos[seg.ToDir];

                dc.DrawLine(style.Pen, pFrom, pTo);

                if (i == 0)
                {
                    dc.DrawEllipse(style.Brush, null, pFrom, style.DotRadius, style.DotRadius);
                }
            }
        }

        private static (Pen Pen, SolidColorBrush Brush, double DotRadius)[] BuildStyleLut()
        {
            var lut = new (Pen, SolidColorBrush, double)[LutSteps];
            for (int i = 0; i < LutSteps; i++)
            {
                double ageRatio = (double)i / (LutSteps - 1);
                double strokeWidth = Lerp(14.5, 3.5, Math.Pow(ageRatio, 1.35));
                double opacity = ageRatio > 0.78 ? Lerp(1.0, 0.0, (ageRatio - 0.78) / 0.22) : 1.0;
                byte alpha = (byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255);

                byte r, b;
                if (ageRatio < 0.5)
                {
                    double k = ageRatio * 2.0;
                    r = (byte)Math.Round(Lerp(236, 192, k));
                    b = (byte)Math.Round(Lerp(34, 84, k));
                }
                else
                {
                    double k = (ageRatio - 0.5) * 2.0;
                    r = (byte)Math.Round(Lerp(192, 140, k));
                    b = (byte)Math.Round(Lerp(84, 142, k));
                }

                var brush = new SolidColorBrush(Color.FromArgb(alpha, r, 0, b));
                brush.Freeze();

                var pen = new Pen(brush, strokeWidth)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                pen.Freeze();

                lut[i] = (pen, brush, strokeWidth * 0.68);
            }
            return lut;
        }
    }
}
