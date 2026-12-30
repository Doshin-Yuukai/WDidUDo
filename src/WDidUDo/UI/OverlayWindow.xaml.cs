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
/// Faithfully matches Guilty Gear -Strive-'s in-game Virtual Controller:
/// - Soft borderless translucent panel + crisp single-stroke pillow-square gate with 8 edge dots + center dot 5
/// - Multi-color stick trail (Red -> Magenta -> Purple -> Vivid Blue) welded 1:1 to the moving ball center
/// - Snappy 1-frame (18ms) ball micro-glide with subtle translucent motion-blur ghost
/// - All 9 buttons (P/K/S/HS/D/Dash/RC/Taunt/FD) mount directly ON the moving red stick ball-top when pressed,
///   moving 1:1 with the stick across every direction transition (with automatic fallback when multiple buttons are held)
/// - Right-side 9-button scale pop (1.22x) on press + quick squash rebound (0.78x -> 1.0x) on release
/// - 60fps-paced 100% pre-frozen zero-allocation rendering that sleeps at 0% CPU when idle
/// </summary>
public partial class OverlayWindow : Window
{
    private const double LogicalWidth = 448;
    private const double LogicalHeight = 204;

    private const double Gx = 104;
    private const double Gy = 102;
    private const double Corner = 69;
    private const double Edge = 79;

    // 1-frame (~18ms) crisp arcade micro-snap so fast inputs never feel rubber-banded
    private const double BallGlideDurationMs = 18.0;
    private const double BallBadgePopMs = 34.0;
    private const double ButtonPressPopMs = 34.0;
    private const double ButtonReleaseBounceMs = 125.0;
    private const double ButtonPressedScale = 1.22;
    private const double ButtonReleaseMinScale = 0.78;

    // 14.0ms threshold never skips 60Hz VSync (~16.67ms ± jitter) while throttling 120/144/240Hz to ~60fps
    private static readonly long MinFrameIntervalTicks = (long)(Stopwatch.Frequency * 0.0140);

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
        int TieBreakPriority,
        string? Label = null);

    // Authentic GGST 4 + 4 + 1 grid with deterministic chord tie-break priority
    private static readonly ButtonSpec[] ButtonSpecs =
    [
        new(ActionIds.P,     242, 54,  FromHex("#A44CE0"), FromHex("#D69EFF"), "text",   5, "P"),
        new(ActionIds.K,     294, 54,  FromHex("#2E8EE0"), FromHex("#78CCFF"), "text",   6, "K"),
        new(ActionIds.S,     346, 54,  FromHex("#17A56E"), FromHex("#5CF2AF"), "text",   7, "S"),
        new(ActionIds.HS,    398, 54,  FromHex("#CC2222"), FromHex("#FF5E5E"), "text",   8, "HS"),
        new(ActionIds.D,     242, 106, FromHex("#DC7818"), FromHex("#FFB057"), "text",   9, "D"),
        new(ActionIds.Dash,  294, 106, FromHex("#AEB4BE"), Colors.White,       "dash",   1),
        new(ActionIds.RC,    346, 106, FromHex("#CE1A62"), FromHex("#FF66A0"), "text",   4, "RC"),
        new(ActionIds.Taunt, 398, 106, FromHex("#BAB052"), FromHex("#FFF078"), "taunt",  2),
        new(ActionIds.FD,    242, 158, FromHex("#26945C"), FromHex("#64F0A4"), "shield", 3),
    ];

    private sealed class ButtonVisuals
    {
        public required ButtonSpec Spec { get; init; }
        public required ScaleTransform ScaleTransform { get; init; }
        public required SolidColorBrush BaseBrush { get; init; }
        public required SolidColorBrush ActiveBrush { get; init; }
        public required Ellipse RimCircle { get; init; }
        public required Ellipse TintCircle { get; init; }
        public TextBlock? LabelText { get; init; }
        public List<Shape> IconShapes { get; } = [];
        public bool IsPressed { get; set; }
        public long PressOrder { get; set; }
        public long PressStartMs { get; set; }
        public long ReleaseStartMs { get; set; }
        public double CurrentScale { get; set; } = 1.0;
        public double AnimStartScale { get; set; } = 1.0;
        public bool Animating { get; set; }
    }

    private readonly InputStateEngine _engine;
    private readonly StickTrailTracker _trailTracker = new();
    private readonly Dictionary<string, ButtonVisuals> _buttonVisuals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, UIElement> _ballBadgeGlyphs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<InputSnapshot> _pendingSnapshots = new(8);
    private readonly Action _drainSnapshotsAction;
    private bool _snapshotDrainPending;

    private Rectangle _panelRect = null!;
    private StickTrailVisual _trailVisual = null!;
    private Canvas _ballGhostContainer = null!;
    private Canvas _ballContainer = null!;
    private Canvas _ballButtonOverlay = null!;
    private ScaleTransform _ballBadgeScale = null!;

    private AppConfig _config;
    private InputSnapshot _latestSnapshot;
    private long _lastAppliedSequence = -1;
    private long _lastAnimFrameTicks;
    private long _buttonPressCounter;
    private int _lastPanelFillAlpha = -1;
    private bool _animLoopSubscribed;
    private bool _handleReady;
    private bool _initialPositionApplied;

    // Snappy 18ms ball micro-glide + ghost state
    private Point _ballPrevPos = DirPos[5];
    private Point _ballTargetPos = DirPos[5];
    private Point _ballCurrentPos = DirPos[5];
    private long _ballMoveStartMs;
    private bool _ballGliding;

    // Ball-top active button badge state (rides inside _ballContainer so all 9 buttons move with the stick!)
    private string? _activeBallBadgeId;
    private long _ballBadgePopStartMs;
    private bool _ballBadgePopping;

    internal Point CurrentBallPosition => new(Canvas.GetLeft(_ballContainer), Canvas.GetTop(_ballContainer));
    internal Point TargetBallPosition => _ballTargetPos;
    internal string? ActiveBallBadgeId => _ballButtonOverlay.Visibility == Visibility.Visible ? _activeBallBadgeId : null;
    internal bool IsBallBadgeMountedInBallContainer => _ballContainer.Children.Contains(_ballButtonOverlay);
    internal int VisibleBallBadgeGlyphCount
    {
        get
        {
            int count = 0;
            foreach (var kv in _ballBadgeGlyphs)
            {
                if (kv.Value.Visibility == Visibility.Visible) count++;
            }
            return count;
        }
    }

    public OverlayWindow(InputStateEngine engine, ConfigStore configStore)
    {
        _ = configStore;
        InitializeComponent();

        _engine = engine;
        _drainSnapshotsAction = DrainPendingSnapshots;
        _config = _engine.GetConfig();
        _latestSnapshot = _engine.GetSnapshot();

        BuildVectorScene();

        SourceInitialized += (_, _) =>
        {
            _handleReady = true;
            WindowInterop.ApplyOverlayWindowStyles(this, _config.Appearance.ClickThrough);
        };

        ApplyConfig(_config, syncVisibility: false);
        ApplySnapshot(_latestSnapshot, isInitial: true);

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
        StopAnimLoop();
    }

    private void OnWindowVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            StopAnimLoop();
        }
        else if (NeedsAnimationLoop())
        {
            _trailVisual.InvalidateVisual();
            StartAnimLoop();
        }
    }

    private void OnEngineStateChanged(InputSnapshot snapshot)
    {
        bool schedule = false;
        lock (_pendingSnapshots)
        {
            _pendingSnapshots.Enqueue(snapshot);
            if (!_snapshotDrainPending)
            {
                _snapshotDrainPending = true;
                schedule = true;
            }
        }

        if (schedule)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, _drainSnapshotsAction);
        }
    }

    private void DrainPendingSnapshots()
    {
        while (true)
        {
            InputSnapshot next;
            lock (_pendingSnapshots)
            {
                if (_pendingSnapshots.Count == 0)
                {
                    _snapshotDrainPending = false;
                    return;
                }
                next = _pendingSnapshots.Dequeue();
            }

            ApplySnapshot(next, isInitial: false);
        }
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
        if (fillAlpha != _lastPanelFillAlpha)
        {
            _lastPanelFillAlpha = fillAlpha;
            _panelRect.Fill = CreateFrozenBrush(Color.FromArgb(fillAlpha, 232, 232, 234));
            _panelRect.Stroke = Brushes.Transparent;
        }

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
        UpdateBallButtonBadge(NowMs(), triggerPop: false);

        if (!app.ShowStickTrail) _trailVisual.InvalidateVisual();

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

        if (IsVisible && NeedsAnimationLoop())
        {
            _trailVisual.InvalidateVisual();
            StartAnimLoop();
        }
        else if (!NeedsAnimationLoop())
        {
            StopAnimLoop();
        }
    }

    private void ApplySnapshot(InputSnapshot snapshot, bool isInitial)
    {
        if (snapshot.Sequence < _lastAppliedSequence) return;
        _lastAppliedSequence = snapshot.Sequence;
        _latestSnapshot = snapshot;

        int dir = snapshot.Direction is >= 1 and <= 9 ? snapshot.Direction : 5;
        int prevDir = _trailTracker.CurrentDirection;
        long nowMs = NowMs();

        bool moved = _trailTracker.RecordDirection(dir, nowMs);
        Point targetPt = DirPos[dir];

        if (isInitial)
        {
            _ballPrevPos = targetPt;
            _ballTargetPos = targetPt;
            _ballCurrentPos = targetPt;
            _ballGliding = false;
            Canvas.SetLeft(_ballContainer, targetPt.X);
            Canvas.SetTop(_ballContainer, targetPt.Y);
            _ballGhostContainer.Visibility = Visibility.Collapsed;
        }
        else if (moved)
        {
            _ballPrevPos = DirPos[prevDir];
            _ballTargetPos = targetPt;
            _ballMoveStartMs = nowMs;
            _ballGliding = true;
            UpdateBallGlide(nowMs + 10);
        }

        var activeButtons = snapshot.ActiveButtons;
        bool newlyPressedAny = false;
        foreach (var spec in ButtonSpecs)
        {
            var vis = _buttonVisuals[spec.Id];
            bool isPressed = ContainsOrdinalIgnoreCase(activeButtons, spec.Id);
            bool wasPressed = vis.IsPressed;
            if (isPressed && !wasPressed)
            {
                vis.PressOrder = ++_buttonPressCounter;
                newlyPressedAny = true;
            }
            SetButtonPressed(vis, isPressed, nowMs, isInitial);
        }

        UpdateBallButtonBadge(nowMs, triggerPop: !isInitial && newlyPressedAny);

        if (IsVisible)
        {
            if (moved && _config.Appearance.ShowStickTrail)
            {
                _trailVisual.InvalidateVisual();
            }
            // Do NOT reset _lastAnimFrameTicks here so rapid sub-16ms inputs never starve OnRenderFrame!
            if (NeedsAnimationLoop())
            {
                StartAnimLoop();
            }
        }
    }

    /// <summary>
    /// Selects the currently active button to show directly on the moving stick ball-top:
    /// - Latest-pressed currently-held button wins (e.g. holding Dash then pressing S shows S;
    ///   releasing S while Dash is still held seamlessly returns to showing Dash on the moving ball!).
    /// - Simultaneous same-frame chord tie-breaks by ButtonSpec.TieBreakPriority.
    /// </summary>
    private void ShowOnlyBallBadgeGlyph(string? activeId)
    {
        foreach (var kv in _ballBadgeGlyphs)
        {
            Visibility desired = activeId is not null &&
                                 string.Equals(kv.Key, activeId, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (kv.Value.Visibility != desired)
            {
                kv.Value.Visibility = desired;
            }
        }
        _activeBallBadgeId = activeId;
    }

    private void UpdateBallButtonBadge(long nowMs, bool triggerPop)
    {
        if (!_config.Appearance.ShowDashOnBall)
        {
            ShowOnlyBallBadgeGlyph(null);
            _ballButtonOverlay.Visibility = Visibility.Collapsed;
            _ballBadgePopping = false;
            return;
        }

        ButtonVisuals? winner = null;
        foreach (var kv in _buttonVisuals)
        {
            var vis = kv.Value;
            if (!vis.IsPressed) continue;
            if (winner is null ||
                vis.PressOrder > winner.PressOrder ||
                (vis.PressOrder == winner.PressOrder && vis.Spec.TieBreakPriority > winner.Spec.TieBreakPriority))
            {
                winner = vis;
            }
        }

        if (winner is null)
        {
            ShowOnlyBallBadgeGlyph(null);
            _ballButtonOverlay.Visibility = Visibility.Collapsed;
            _ballBadgePopping = false;
            return;
        }

        string nextId = winner.Spec.Id;
        bool switched = !string.Equals(_activeBallBadgeId, nextId, StringComparison.OrdinalIgnoreCase);

        if (switched)
        {
            ShowOnlyBallBadgeGlyph(nextId);
        }

        _ballButtonOverlay.Visibility = Visibility.Visible;

        if (triggerPop && switched)
        {
            _ballBadgePopStartMs = nowMs;
            _ballBadgePopping = true;
            _ballBadgeScale.ScaleX = 1.09;
            _ballBadgeScale.ScaleY = 1.09;
        }
        else if (!_ballBadgePopping)
        {
            _ballBadgeScale.ScaleX = 1.0;
            _ballBadgeScale.ScaleY = 1.0;
        }
    }

    private void UpdateBallBadgePop(long nowMs)
    {
        double t = Math.Clamp((nowMs - _ballBadgePopStartMs) / BallBadgePopMs, 0.0, 1.0);
        if (t >= 1.0)
        {
            _ballBadgeScale.ScaleX = 1.0;
            _ballBadgeScale.ScaleY = 1.0;
            _ballBadgePopping = false;
            return;
        }

        double s = Lerp(1.09, 1.0, t);
        _ballBadgeScale.ScaleX = s;
        _ballBadgeScale.ScaleY = s;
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

    private bool NeedsAnimationLoop()
    {
        if (_ballGliding) return true;
        if (_ballBadgePopping) return true;
        if (_config.Appearance.ShowStickTrail && _trailTracker.HasSegments) return true;
        foreach (var kv in _buttonVisuals)
        {
            if (kv.Value.Animating) return true;
        }
        return false;
    }

    private void StartAnimLoop()
    {
        if (_animLoopSubscribed) return;
        CompositionTarget.Rendering += OnRenderFrame;
        _animLoopSubscribed = true;
    }

    private void StopAnimLoop()
    {
        if (!_animLoopSubscribed) return;
        CompositionTarget.Rendering -= OnRenderFrame;
        _animLoopSubscribed = false;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            StopAnimLoop();
            return;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        if (nowTicks - _lastAnimFrameTicks < MinFrameIntervalTicks)
        {
            return;
        }
        _lastAnimFrameTicks = nowTicks;
        long nowMs = nowTicks * 1000L / Stopwatch.Frequency;

        if (_ballGliding)
        {
            UpdateBallGlide(nowMs);
        }

        if (_ballBadgePopping)
        {
            UpdateBallBadgePop(nowMs);
        }

        if (_config.Appearance.ShowStickTrail && _trailTracker.HasSegments)
        {
            _trailTracker.Prune(nowMs, Math.Max(60, _config.Appearance.TrailDurationMs));
            _trailVisual.InvalidateVisual();
        }

        foreach (var kv in _buttonVisuals)
        {
            if (kv.Value.Animating)
            {
                UpdateButtonScale(kv.Value, nowMs);
            }
        }

        if (!NeedsAnimationLoop())
        {
            StopAnimLoop();
        }
    }

    private void UpdateBallGlide(long nowMs)
    {
        double t = Math.Clamp((nowMs - _ballMoveStartMs) / BallGlideDurationMs, 0.0, 1.0);
        if (t >= 1.0)
        {
            _ballCurrentPos = _ballTargetPos;
            _ballGliding = false;
            Canvas.SetLeft(_ballContainer, _ballTargetPos.X);
            Canvas.SetTop(_ballContainer, _ballTargetPos.Y);
            _ballGhostContainer.Visibility = Visibility.Collapsed;
            return;
        }

        double ease = 1.0 - (1.0 - t) * (1.0 - t);
        _ballCurrentPos = new Point(
            Lerp(_ballPrevPos.X, _ballTargetPos.X, ease),
            Lerp(_ballPrevPos.Y, _ballTargetPos.Y, ease));

        Canvas.SetLeft(_ballContainer, _ballCurrentPos.X);
        Canvas.SetTop(_ballContainer, _ballCurrentPos.Y);

        double ghostEase = ease * 0.45;
        Canvas.SetLeft(_ballGhostContainer, Lerp(_ballPrevPos.X, _ballTargetPos.X, ghostEase));
        Canvas.SetTop(_ballGhostContainer, Lerp(_ballPrevPos.Y, _ballTargetPos.Y, ghostEase));
        _ballGhostContainer.Opacity = (1.0 - t) * 0.36;
        _ballGhostContainer.Visibility = Visibility.Visible;
    }

    private static void SetButtonPressed(ButtonVisuals vis, bool pressed, long nowMs, bool isInitial)
    {
        if (vis.IsPressed == pressed) return;
        vis.IsPressed = pressed;

        SolidColorBrush brush = pressed ? vis.ActiveBrush : vis.BaseBrush;
        bool isDash = vis.Spec.Id == ActionIds.Dash;
        vis.TintCircle.Opacity = pressed ? (isDash ? 0.16 : 0.08) : 0.0;
        vis.RimCircle.Stroke = pressed ? (isDash ? DashActiveRimBrush : ActiveRimBrush) : IdleRimBrush;
        vis.RimCircle.StrokeThickness = pressed ? 1.9 : 1.5;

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

        if (isInitial)
        {
            double s = pressed ? ButtonPressedScale : 1.0;
            vis.CurrentScale = s;
            vis.ScaleTransform.ScaleX = s;
            vis.ScaleTransform.ScaleY = s;
            vis.Animating = false;
            return;
        }

        if (pressed)
        {
            vis.PressStartMs = nowMs;
            vis.AnimStartScale = vis.CurrentScale;
            vis.Animating = true;
            UpdateButtonScale(vis, nowMs + 14);
        }
        else
        {
            vis.ReleaseStartMs = nowMs;
            vis.CurrentScale = ButtonReleaseMinScale;
            vis.ScaleTransform.ScaleX = ButtonReleaseMinScale;
            vis.ScaleTransform.ScaleY = ButtonReleaseMinScale;
            vis.Animating = true;
        }
    }

    private static void UpdateButtonScale(ButtonVisuals vis, long nowMs)
    {
        if (vis.IsPressed)
        {
            double t = Math.Clamp((nowMs - vis.PressStartMs) / ButtonPressPopMs, 0.0, 1.0);
            double ease = 1.0 - (1.0 - t) * (1.0 - t);
            double s = Lerp(vis.AnimStartScale, ButtonPressedScale, ease);
            vis.CurrentScale = s;
            vis.ScaleTransform.ScaleX = s;
            vis.ScaleTransform.ScaleY = s;
            if (t >= 1.0) vis.Animating = false;
        }
        else
        {
            double t = Math.Clamp((nowMs - vis.ReleaseStartMs) / ButtonReleaseBounceMs, 0.0, 1.0);
            double ease = 1.0 - Math.Pow(1.0 - t, 2.2);
            double s = Lerp(ButtonReleaseMinScale, 1.0, ease);
            vis.CurrentScale = s;
            vis.ScaleTransform.ScaleX = s;
            vis.ScaleTransform.ScaleY = s;
            if (t >= 1.0) vis.Animating = false;
        }
    }

    private static readonly SolidColorBrush IdleRimBrush = CreateFrozenBrush(Color.FromArgb(135, 175, 180, 190));
    private static readonly SolidColorBrush ActiveRimBrush = CreateFrozenBrush(Color.FromArgb(220, 188, 194, 204));
    private static readonly SolidColorBrush DashActiveRimBrush = CreateFrozenBrush(Color.FromArgb(245, 240, 242, 248));

    private void BuildVectorScene()
    {
        StageCanvas.Children.Clear();
        _buttonVisuals.Clear();
        _ballBadgeGlyphs.Clear();
        _activeBallBadgeId = null;

        RadialGradientBrush dropShadowGrad = BuildFrozenRadialShadowBrush();
        FontFamily btnFont = new("Segoe UI");

        // 1. Outer soft borderless translucent frosted light-grey rounded panel
        _panelRect = new Rectangle
        {
            Width = LogicalWidth - 8,
            Height = LogicalHeight - 8,
            RadiusX = 16,
            RadiusY = 16,
            StrokeThickness = 0
        };
        Canvas.SetLeft(_panelRect, 4);
        Canvas.SetTop(_panelRect, 4);
        StageCanvas.Children.Add(_panelRect);

        // 2. Convex pillow-square 8-way restrictor gate (authentic GGST clean single light-grey outline)
        Geometry gateGeo = BuildGateGeometry();
        StageCanvas.Children.Add(new Path
        {
            Data = gateGeo,
            Fill = CreateFrozenBrush(Color.FromArgb(208, 126, 126, 130)),
            Stroke = CreateFrozenBrush(FromHex("#CECED2")),
            StrokeThickness = 2.6,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        });

        // 8 perimeter directional anchor dots + subtle center dot (5)
        Brush dotFill = CreateFrozenBrush(FromHex("#D2D2D6"));
        Brush dotStroke = CreateFrozenBrush(Color.FromArgb(130, 90, 90, 98));
        foreach (int d in new[] { 7, 8, 9, 4, 6, 1, 2, 3, 5 })
        {
            Point pt = DirPos[d];
            double r = d == 5 ? 4.3 : 4.8;
            var dot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Fill = dotFill,
                Stroke = dotStroke,
                StrokeThickness = 0.85,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(dot, pt.X - r);
            Canvas.SetTop(dot, pt.Y - r);
            StageCanvas.Children.Add(dot);
        }

        // 3. Zero-allocation pre-frozen multi-color polyline trail layer (head welded to live ball position)
        _trailVisual = new StickTrailVisual(this, _trailTracker)
        {
            Width = LogicalWidth,
            Height = LogicalHeight,
            IsHitTestVisible = false
        };
        StageCanvas.Children.Add(_trailVisual);

        // 4. Glossy 3D orange-red marble ball-top (+ motion-blur ghost + unified 9-button follower badge!)
        RadialGradientBrush ballGrad = BuildFrozenBallGradient();
        Brush ballRimStroke = CreateFrozenBrush(Color.FromArgb(215, 118, 22, 6));

        _ballGhostContainer = new Canvas { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        var ghostBall = new Ellipse
        {
            Width = 42,
            Height = 42,
            Fill = ballGrad,
            Stroke = ballRimStroke,
            StrokeThickness = 1.0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ghostBall, -21);
        Canvas.SetTop(ghostBall, -21);
        _ballGhostContainer.Children.Add(ghostBall);
        StageCanvas.Children.Add(_ballGhostContainer);

        _ballContainer = new Canvas { IsHitTestVisible = false };
        Canvas.SetLeft(_ballContainer, Gx);
        Canvas.SetTop(_ballContainer, Gy);

        var ballShadow = new Ellipse
        {
            Width = 48,
            Height = 48,
            Fill = dropShadowGrad,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ballShadow, -24);
        Canvas.SetTop(ballShadow, -22.5);
        _ballContainer.Children.Add(ballShadow);

        var ball = new Ellipse
        {
            Width = 42,
            Height = 42,
            Fill = ballGrad,
            Stroke = ballRimStroke,
            StrokeThickness = 1.2
        };
        Canvas.SetLeft(ball, -21);
        Canvas.SetTop(ball, -21);
        _ballContainer.Children.Add(ball);

        // Unified 9-button ball-top follower overlay: mounted INSIDE _ballContainer so ALL buttons move 1:1 with the stick!
        _ballBadgeScale = new ScaleTransform(1.0, 1.0, 0, 0);
        _ballButtonOverlay = new Canvas
        {
            RenderTransform = _ballBadgeScale,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };

        var badgeOuterRing = new Ellipse
        {
            Width = 45,
            Height = 45,
            Stroke = CreateFrozenBrush(Color.FromArgb(205, 16, 16, 20)),
            StrokeThickness = 3.2,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(badgeOuterRing, -22.5);
        Canvas.SetTop(badgeOuterRing, -22.5);
        _ballButtonOverlay.Children.Add(badgeOuterRing);

        var badgeDisc = new Ellipse
        {
            Width = 43.2,
            Height = 43.2,
            Fill = BuildFrozenStampDiscBrush(),
            Stroke = CreateFrozenBrush(Color.FromArgb(245, 224, 228, 236)),
            StrokeThickness = 2.2,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(badgeDisc, -21.6);
        Canvas.SetTop(badgeDisc, -21.6);
        _ballButtonOverlay.Children.Add(badgeDisc);

        // Pre-build all 9 button glyphs inside _ballButtonOverlay once at startup (zero runtime allocation!)
        foreach (var spec in ButtonSpecs)
        {
            SolidColorBrush glyphBrush = spec.Id == ActionIds.Dash
                ? Brushes.White
                : CreateFrozenBrush(spec.ActiveColor);

            UIElement glyphElement;
            if (spec.Kind == "text")
            {
                bool multi = (spec.Label?.Length ?? 0) > 1;
                var tb = new TextBlock
                {
                    Text = spec.Label,
                    Width = 44,
                    TextAlignment = TextAlignment.Center,
                    FontFamily = btnFont,
                    FontSize = multi ? 21.5 : 27.0,
                    FontWeight = FontWeights.Medium,
                    Foreground = glyphBrush,
                    Visibility = Visibility.Collapsed,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(tb, -22);
                Canvas.SetTop(tb, multi ? -14.8 : -18.8);
                glyphElement = tb;
            }
            else
            {
                var iconCanvas = new Canvas { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
                List<Shape> shapes = spec.Kind switch
                {
                    "dash" => CreateDashIconShapes(glyphBrush, 0, 0, 1.12),
                    "taunt" => CreateTauntIconShapes(glyphBrush, 0, 0, 0.96),
                    _ => CreateShieldIconShapes(glyphBrush, 0, 0, 0.96, Brushes.White)
                };
                foreach (var sh in shapes)
                {
                    iconCanvas.Children.Add(sh);
                }
                glyphElement = iconCanvas;
            }

            _ballButtonOverlay.Children.Add(glyphElement);
            _ballBadgeGlyphs[spec.Id] = glyphElement;
        }

        _ballContainer.Children.Add(_ballButtonOverlay);
        StageCanvas.Children.Add(_ballContainer);

        // 5. Right 9 GGST circular buttons with per-button ScaleTransform centered at (0,0)
        RadialGradientBrush btnGrad = BuildFrozenButtonGradient();

        foreach (var spec in ButtonSpecs)
        {
            SolidColorBrush baseColorBrush = CreateFrozenBrush(spec.BaseColor);
            SolidColorBrush activeColorBrush = CreateFrozenBrush(spec.ActiveColor);

            var scaleTx = new ScaleTransform(1.0, 1.0, 0, 0);
            var btnHost = new Canvas
            {
                RenderTransform = scaleTx,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(btnHost, spec.X);
            Canvas.SetTop(btnHost, spec.Y);

            var btnShadow = new Ellipse
            {
                Width = 46,
                Height = 46,
                Fill = dropShadowGrad,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(btnShadow, -23);
            Canvas.SetTop(btnShadow, -21.5);
            btnHost.Children.Add(btnShadow);

            var baseCircle = new Ellipse
            {
                Width = 41,
                Height = 41,
                Fill = btnGrad,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(baseCircle, -20.5);
            Canvas.SetTop(baseCircle, -20.5);
            btnHost.Children.Add(baseCircle);

            var tintCircle = new Ellipse
            {
                Width = 39.2,
                Height = 39.2,
                Fill = baseColorBrush,
                Opacity = 0,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(tintCircle, -19.6);
            Canvas.SetTop(tintCircle, -19.6);
            btnHost.Children.Add(tintCircle);

            var rimCircle = new Ellipse
            {
                Width = 41,
                Height = 41,
                Stroke = IdleRimBrush,
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(rimCircle, -20.5);
            Canvas.SetTop(rimCircle, -20.5);
            btnHost.Children.Add(rimCircle);

            TextBlock? labelText = null;
            if (spec.Kind == "text")
            {
                bool multi = (spec.Label?.Length ?? 0) > 1;
                labelText = new TextBlock
                {
                    Text = spec.Label,
                    Width = 42,
                    TextAlignment = TextAlignment.Center,
                    FontFamily = btnFont,
                    FontSize = multi ? 20.5 : 25.5,
                    FontWeight = FontWeights.Normal,
                    Foreground = baseColorBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(labelText, -21);
                Canvas.SetTop(labelText, multi ? -14.2 : -17.8);
                btnHost.Children.Add(labelText);
            }

            var visuals = new ButtonVisuals
            {
                Spec = spec,
                ScaleTransform = scaleTx,
                BaseBrush = baseColorBrush,
                ActiveBrush = activeColorBrush,
                RimCircle = rimCircle,
                TintCircle = tintCircle,
                LabelText = labelText
            };

            if (spec.Kind == "dash")
            {
                foreach (var sh in CreateDashIconShapes(baseColorBrush, 0, 0, 1.04))
                {
                    btnHost.Children.Add(sh);
                    visuals.IconShapes.Add(sh);
                }
            }
            else if (spec.Kind == "taunt")
            {
                foreach (var sh in CreateTauntIconShapes(baseColorBrush, 0, 0, 0.94))
                {
                    btnHost.Children.Add(sh);
                    visuals.IconShapes.Add(sh);
                }
            }
            else if (spec.Kind == "shield")
            {
                foreach (var sh in CreateShieldIconShapes(baseColorBrush, 0, 0, 0.94))
                {
                    btnHost.Children.Add(sh);
                    visuals.IconShapes.Add(sh);
                }
            }

            StageCanvas.Children.Add(btnHost);
            _buttonVisuals[spec.Id] = visuals;
        }
    }

    private static RadialGradientBrush BuildFrozenBallGradient()
    {
        var ballGrad = new RadialGradientBrush
        {
            Center = new Point(0.35, 0.30),
            GradientOrigin = new Point(0.30, 0.25),
            RadiusX = 0.68,
            RadiusY = 0.68
        };
        ballGrad.GradientStops.Add(new GradientStop(Colors.White, 0.0));
        ballGrad.GradientStops.Add(new GradientStop(FromHex("#FFAE78"), 0.16));
        ballGrad.GradientStops.Add(new GradientStop(FromHex("#E63810"), 0.44));
        ballGrad.GradientStops.Add(new GradientStop(FromHex("#A41904"), 0.80));
        ballGrad.GradientStops.Add(new GradientStop(FromHex("#CE3A18"), 1.0));
        ballGrad.Freeze();
        return ballGrad;
    }

    private static RadialGradientBrush BuildFrozenButtonGradient()
    {
        var btnGrad = new RadialGradientBrush
        {
            Center = new Point(0.42, 0.30),
            GradientOrigin = new Point(0.42, 0.30),
            RadiusX = 0.72,
            RadiusY = 0.72
        };
        btnGrad.GradientStops.Add(new GradientStop(FromHex("#34343B"), 0.0));
        btnGrad.GradientStops.Add(new GradientStop(FromHex("#1A1A1F"), 0.72));
        btnGrad.GradientStops.Add(new GradientStop(FromHex("#0F0F12"), 1.0));
        btnGrad.Freeze();
        return btnGrad;
    }

    private static RadialGradientBrush BuildFrozenStampDiscBrush()
    {
        var discBrush = new RadialGradientBrush
        {
            Center = new Point(0.4, 0.3),
            GradientOrigin = new Point(0.4, 0.3),
            RadiusX = 0.72,
            RadiusY = 0.72
        };
        discBrush.GradientStops.Add(new GradientStop(Color.FromArgb(240, 46, 46, 54), 0.0));
        discBrush.GradientStops.Add(new GradientStop(Color.FromArgb(242, 22, 22, 28), 0.78));
        discBrush.GradientStops.Add(new GradientStop(Color.FromArgb(245, 14, 14, 18), 1.0));
        discBrush.Freeze();
        return discBrush;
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
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(120, 0, 0, 0), 0.0));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(100, 0, 0, 0), 0.74));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(30, 0, 0, 0), 0.90));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0));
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
            MakeTransformedPath("M 2.5,-4.5 L -1.5,2", null, brush, 3.1, tg),
            MakeTransformedPath("M -6.5,-2 L -1.5,-5 L 2,-4 L 7.5,-2.5", null, brush, 2.2, tg),
            MakeTransformedPath("M -1.5,2 L 4.5,3.5 L 2.2,10", null, brush, 2.6, tg),
            MakeTransformedPath("M -1.5,2 L -6.5,6.8 L -9.5,10.2", null, brush, 2.5, tg),
            MakeTransformedPath("M -11,-3.5 L -7.5,-3.5", null, brush, 1.35, tg, 0.75),
            MakeTransformedPath("M -12,1.5 L -8.5,1.5", null, brush, 1.35, tg, 0.75),
        ];
    }

    private static List<Shape> CreateTauntIconShapes(Brush brush, double cx, double cy, double scale)
    {
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(scale, scale));
        tg.Children.Add(new TranslateTransform(cx, cy));
        tg.Freeze();

        var tongueLine = MakeTransformedPath("M 0,4.5 L 0,8.4", null, CreateFrozenBrush(FromHex("#151518")), 1.2, tg);
        tongueLine.Tag = "tongue-line";

        return
        [
            MakeTransformedPath("M 0,-14 A 14,14 0 1 1 -0.01,-14 Z", null, brush, 2.0, tg),
            MakeTransformedPath("M -5.2,-6.8 A 3.4,3.4 0 1 1 -5.21,-6.8 Z", null, brush, 1.8, tg),
            MakeTransformedPath("M -5.0,-4.5 A 1.3,1.3 0 1 1 -5.01,-4.5 Z", brush, null, 0, tg),
            MakeTransformedPath("M 5.4,-7.8 A 4.0,4.0 0 1 1 5.39,-7.8 Z", null, brush, 1.8, tg),
            MakeTransformedPath("M 5.1,-5.0 A 1.4,1.4 0 1 1 5.09,-5.0 Z", brush, null, 0, tg),
            MakeTransformedPath("M -6.2,3.2 Q 0,5.5 6.2,3.2", null, brush, 1.8, tg),
            MakeTransformedPath("M -3.2,4.3 L -3.2,8.2 Q 0,11.4 3.2,8.2 L 3.2,4.3 Z", brush, brush, 1.0, tg),
            tongueLine
        ];
    }

    private static List<Shape> CreateShieldIconShapes(Brush brush, double cx, double cy, double scale, Brush? strokeOverride = null)
    {
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(scale, scale));
        tg.Children.Add(new TranslateTransform(cx, cy));
        tg.Freeze();

        return
        [
            MakeTransformedPath(
                "M 0,-13 L 10.5,-9.5 L 10.5,-0.8 C 10.5,6.2 5.4,10.8 0,13.4 C -5.4,10.8 -10.5,6.2 -10.5,-0.8 L -10.5,-9.5 Z",
                brush, strokeOverride ?? brush, 1.2, tg)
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

    private static Color LerpColor(Color a, Color b, double t)
    {
        double k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromArgb(
            (byte)Math.Round(Lerp(a.A, b.A, k)),
            (byte)Math.Round(Lerp(a.R, b.R, k)),
            (byte)Math.Round(Lerp(a.G, b.G, k)),
            (byte)Math.Round(Lerp(a.B, b.B, k)));
    }

    private static Color FromHex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    internal static long NowMs() => Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency;

    /// <summary>
    /// Zero-allocation GGST multi-color gradient stick trail renderer:
    /// - Static 2D pre-frozen Pen/Brush LUT (32 color steps x 16 decay steps = 512 frozen Freezables)
    ///   allocates 0 bytes and 0 unfrozen DUCE composition handles per frame.
    /// - Welds the newest segment's head endpoint directly to the moving red ball (_ballCurrentPos).
    /// </summary>
    private sealed class StickTrailVisual : FrameworkElement
    {
        private const int ColorSteps = 32;
        private const int DecaySteps = 16;

        private static readonly Color StopCrimson = Color.FromRgb(250, 0, 34);
        private static readonly Color StopMagenta = Color.FromRgb(210, 0, 98);
        private static readonly Color StopPurple  = Color.FromRgb(138, 0, 172);
        private static readonly Color StopIndigo  = Color.FromRgb(48, 12, 240);
        private static readonly Color StopBlue    = Color.FromRgb(10, 30, 255);

        private static readonly (Pen[,] Pens, SolidColorBrush[,] Brushes, double[] DotRadii) Lut = BuildFrozenLut();

        private readonly OverlayWindow _owner;
        private readonly StickTrailTracker _tracker;
        private bool _enabled = true;
        private int _durationMs = 340;

        public StickTrailVisual(OverlayWindow owner, StickTrailTracker tracker)
        {
            _owner = owner;
            _tracker = tracker;
        }

        public void Configure(bool enabled, int durationMs)
        {
            _enabled = enabled;
            _durationMs = Math.Max(60, durationMs);
        }

        private static double GetNodeColorPosition(int hopsFromHead, int totalSegments)
        {
            if (totalSegments <= 1) return 0.0;
            return hopsFromHead switch
            {
                <= 0 => 0.0,
                1 => 0.34,
                2 => 0.66,
                3 => 0.86,
                _ => 1.0
            };
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (!_enabled || !_tracker.HasSegments) return;

            long nowMs = NowMs();
            var segments = _tracker.GetActiveSegments(nowMs, _durationMs);
            int n = segments.Count;
            if (n == 0) return;

            for (int i = 0; i < n; i++)
            {
                TrailSegment seg = segments[i];
                double timeAge = Math.Clamp((double)(nowMs - seg.CreatedAtMs) / _durationMs, 0.0, 1.0);

                int hopsTo = (n - 1) - i;
                int hopsFrom = hopsTo + 1;

                double chainTailPressure = n > 5 ? Math.Clamp((hopsTo - 3) / 6.0, 0.0, 0.85) : 0.0;
                double effectiveAge = Math.Max(timeAge, chainTailPressure);
                int decayIdx = Math.Clamp((int)Math.Round(effectiveAge * (DecaySteps - 1)), 0, DecaySteps - 1);

                Point pFrom = DirPos[seg.FromDir];
                Point pTo = (i == n - 1 && _owner._ballGliding)
                    ? _owner._ballCurrentPos
                    : DirPos[seg.ToDir];

                double colFrom = GetNodeColorPosition(hopsFrom, n);
                double colTo = GetNodeColorPosition(hopsTo, n);

                const int SubChords = 3;
                for (int sub = 0; sub < SubChords; sub++)
                {
                    double u0 = (double)sub / SubChords;
                    double u1 = (double)(sub + 1) / SubChords;
                    double uMid = (u0 + u1) * 0.5;

                    Point a = new(Lerp(pFrom.X, pTo.X, u0), Lerp(pFrom.Y, pTo.Y, u0));
                    Point b = new(Lerp(pFrom.X, pTo.X, u1), Lerp(pFrom.Y, pTo.Y, u1));

                    double colPos = Lerp(colFrom, colTo, uMid);
                    int colIdx = Math.Clamp((int)Math.Round(colPos * (ColorSteps - 1)), 0, ColorSteps - 1);

                    dc.DrawLine(Lut.Pens[colIdx, decayIdx], a, b);
                }

                if (i == 0)
                {
                    int tailColIdx = Math.Clamp((int)Math.Round(colFrom * (ColorSteps - 1)), 0, ColorSteps - 1);
                    double dotR = Lut.DotRadii[decayIdx];
                    dc.DrawEllipse(Lut.Brushes[tailColIdx, decayIdx], null, pFrom, dotR, dotR);
                }
            }
        }

        private static Color SampleSpectrum(double t)
        {
            double k = Math.Clamp(t, 0.0, 1.0);
            if (k < 0.30) return LerpColor(StopCrimson, StopMagenta, k / 0.30);
            if (k < 0.60) return LerpColor(StopMagenta, StopPurple, (k - 0.30) / 0.30);
            if (k < 0.84) return LerpColor(StopPurple, StopIndigo, (k - 0.60) / 0.24);
            return LerpColor(StopIndigo, StopBlue, (k - 0.84) / 0.16);
        }

        private static (Pen[,], SolidColorBrush[,], double[]) BuildFrozenLut()
        {
            var pens = new Pen[ColorSteps, DecaySteps];
            var brushes = new SolidColorBrush[ColorSteps, DecaySteps];
            var dotRadii = new double[DecaySteps];

            for (int d = 0; d < DecaySteps; d++)
            {
                double age = (double)d / (DecaySteps - 1);
                double width = age < 0.45
                    ? Lerp(12.8, 10.6, age / 0.45)
                    : Lerp(10.6, 2.8, (age - 0.45) / 0.55);
                double opacity = age < 0.68
                    ? 1.0
                    : Lerp(1.0, 0.10, (age - 0.68) / 0.32);
                byte alpha = (byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255);
                dotRadii[d] = Math.Max(width * 0.56, age < 0.70 ? 5.0 : width * 0.52);

                for (int c = 0; c < ColorSteps; c++)
                {
                    Color rgb = SampleSpectrum((double)c / (ColorSteps - 1));
                    var brush = new SolidColorBrush(Color.FromArgb(alpha, rgb.R, rgb.G, rgb.B));
                    brush.Freeze();

                    var pen = new Pen(brush, width)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    pen.Freeze();

                    brushes[c, d] = brush;
                    pens[c, d] = pen;
                }
            }

            return (pens, brushes, dotRadii);
        }
    }
}
