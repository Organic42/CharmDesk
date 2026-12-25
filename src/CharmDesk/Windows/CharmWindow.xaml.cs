using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CharmDesk.Core;
using CharmDesk.Core.Interaction;
using CharmDesk.Core.Models;
using CharmDesk.Native;
using CharmDesk.Persistence;
using CharmDesk.Tray;

namespace CharmDesk.Windows;

/// <summary>
/// The desktop overlay window for a single active charm: transparent, borderless, topmost,
/// and click-through everywhere except the small circular regions covering the charm sprite
/// and its anchor handle - so it never blocks clicks on the desktop or apps beneath it.
/// </summary>
public partial class CharmWindow : Window
{
    private const double AttachPointFractionY = 0.11;
    private const double AnchorHitRadius = 14;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTCLIENT = 1;
    private const int HTTRANSPARENT = -1;

    private readonly CharmPackage _package;
    private readonly SettingsManager _settingsManager;
    private AppSettings Settings => _settingsManager.Current;

    private readonly PhysicsEngine _engine;
    private readonly InteractionSystem _interaction;

    private bool _isRendering;
    private readonly Stopwatch _clock = new();
    private double _lastTick;

    /// <summary>Ticks once a second to keep a live ClockFace charm's readout current. Kept
    /// entirely separate from the 60fps physics timer above: it has to keep running even while
    /// the charm is at rest and that timer has stopped, and a once-a-second string update is
    /// cheap enough to just always run rather than coupling it to render/idle state.</summary>
    private DispatcherTimer? _clockTimer;

    private IntPtr _hwnd = IntPtr.Zero;
    private double _localAnchorX;
    private double _localAnchorY;
    private double _displayWidth = 96;
    private double _displayHeight = 96;
    private double _attachOffsetPixels;

    /// <summary>The ScaleFactor() a full LoadCharmImage() was last run with - lets
    /// ApplySettingsChanged skip re-reading and re-decoding the charm's PNG from disk when a
    /// settings change has nothing to do with size (e.g. toggling the 24-hour clock).</summary>
    private double _lastScaleFactor = -1;

    private bool _anchorDragging;
    private double _anchorDragStartScreenX;
    private double _anchorDragStartLeft;

    private Point _mouseDownPos;
    private int _mouseDownClickCount;

    private double _dpiScale = 1.0;

    private DispatcherTimer? _idleTimer;
    private readonly Random _idleRng = new();

    private PathFigure? _stringFigure;
    private QuadraticBezierSegment? _stringSegment;

    private readonly TrayIconManager _tray;

    public CharmWindow(CharmPackage package, SettingsManager settingsManager, TrayIconManager tray)
    {
        _package = package;
        _settingsManager = settingsManager;
        _tray = tray;

        var physics = new CharmPhysicsSettings
        {
            StringLength = Math.Max(20, package.Manifest.Physics.StringLength * ScaleFactor()),
            Gravity = package.Manifest.Physics.Gravity,
            Damping = package.Manifest.Physics.Damping,
            Stiffness = package.Manifest.Physics.Stiffness,
            Mass = package.Manifest.Physics.Mass,
        };
        _engine = new PhysicsEngine(physics)
        {
            Intensity = Settings.PhysicsIntensity,
            Enabled = Settings.EnablePhysics,
        };
        _interaction = new InteractionSystem(_engine,
            new DefaultCharmBehavior(package.Manifest.ReactionStyle));
        _interaction.HoverChanged += hovering => EnsureTimerRunning();

        InitializeComponent();
        // Set here rather than in XAML because it differs per render mode, and it can only be
        // changed before the window's HWND exists - InitializeComponent doesn't create one yet.
        // Layered mode needs it (it *is* the layered-window path); DWM mode must not have it,
        // since AllowsTransparency would force the very UpdateLayeredWindow presentation that
        // mode exists to bypass.
        AllowsTransparency = !App.UseDwmTransparency;
        Topmost = Settings.AlwaysOnTop;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
    }

    private double ScaleFactor() =>
        Math.Clamp(_package.Manifest.DisplayScale * Settings.CharmScale, 0.3, 3.0);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.ApplyOverlayWindowStyles(_hwnd, layered: !App.UseDwmTransparency);

        var src = HwndSource.FromHwnd(_hwnd);
        src?.AddHook(WndProc);

        if (App.UseDwmTransparency && src is not null)
        {
            // Both halves are required: the HwndSource must stop painting an opaque backdrop,
            // and DWM must be told to treat the whole client area as frame. Without the first,
            // the window renders solid black; without the second, DWM has no reason to blend it.
            src.CompositionTarget.BackgroundColor = Colors.Transparent;
            if (!NativeMethods.ExtendFrameIntoClientArea(_hwnd))
                Logger.Log("CharmWindow: DwmExtendFrameIntoClientArea failed - falling back to an opaque window.");
        }

        // Deliberately NOT WS_EX_TRANSPARENT. That style excludes the window from hit-testing
        // before WM_NCHITTEST is ever sent, which is precisely what makes it unusable here: with
        // it set, the only way back to an interactive charm is something outside the normal input
        // path (previously a WH_MOUSE_LL hook) noticing the cursor and clearing the style again.
        // Click-through is answered per-message in WndProc instead - see the WM_NCHITTEST block.
        NativeMethods.SetClickThrough(_hwnd, false);

        LoadCharmImage();
        LayoutAndPosition();

        Closed += (_, _) =>
        {
            StopRendering();
            _idleTimer?.Stop();
            _clockTimer?.Stop();
            _relayoutTimer?.Stop();
        };
    }

    private DispatcherTimer? _relayoutTimer;

    /// <summary>Re-hangs the charm once a display change has settled. Windows sends several of these
    /// messages while a monitor is being plugged in, removed or rescaled, and the first ones arrive
    /// before the new screen layout can be read, so this waits for a quiet moment.</summary>
    private void ScheduleRelayout()
    {
        if (_relayoutTimer is null)
        {
            _relayoutTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _relayoutTimer.Tick += (_, _) => { _relayoutTimer!.Stop(); LayoutAndPosition(); };
        }
        _relayoutTimer.Stop();
        _relayoutTimer.Start();
    }

    /// <summary>
    /// The fine-grained half of hit-testing: which points inside the window's region actually
    /// belong to the charm. The window region (see UpdateClickableRegion) is what makes the rest
    /// of the desktop clickable; this only has to sort out the small area the region still covers,
    /// trimming the padding around the sprite down to its real circular hit area.
    ///
    /// Note HTTRANSPARENT alone would not be enough to pass a click to another application -
    /// Windows only forwards it to windows on the same thread - which is exactly why the region
    /// does that job instead.
    /// </summary>
    private int HitTestScreenPoint(int screenX, int screenY)
    {
        // Never hand back HTTRANSPARENT mid-interaction: a grab that wanders outside the charm's
        // hit radius (or off the window entirely) must keep receiving input until the button is
        // released, or the charm would be dropped the moment it is flung.
        if (_anchorDragging || _interaction.IsGrabbing) return HTCLIENT;

        // Measured against the window's real pixel rect rather than Window.Left/Top. Those are
        // WPF device-independent units, and on a machine driving monitors at different scale
        // factors they do not convert to screen pixels by a single divide - so the hit region
        // would sit somewhere other than the drawn charm, exactly the "the charm ignores me"
        // symptom, and only on the mixed-DPI setups that laptops with an external display hit.
        double localX, localY;
        if (NativeMethods.TryGetWindowRect(_hwnd, out var rect))
        {
            localX = (screenX - rect.Left) / _dpiScale;
            localY = (screenY - rect.Top) / _dpiScale;
        }
        else
        {
            localX = screenX / _dpiScale - Left;
            localY = screenY / _dpiScale - Top;
        }

        var over = _interaction.HitTest(localX, localY) || AnchorHitTest(new Point(localX, localY));
        return over ? HTCLIENT : HTTRANSPARENT;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DPICHANGED)
        {
            LayoutAndPosition();
            ScheduleRelayout(); // WPF resizes the window itself after this message; have the last word
        }
        else if (msg == WM_DISPLAYCHANGE)
        {
            // Without this, unplugging a monitor or changing resolution could strand the charm
            // somewhere off-screen until CharmDesk was restarted.
            ScheduleRelayout();
        }

        // Answering this ourselves does two jobs at once.
        //
        // It is what makes the window click-through (HTTRANSPARENT everywhere but the charm), and
        // in DWM mode it is also load-bearing for input working at all: extending the frame across
        // the client area makes Windows classify hits as *non-client*, so a click would arrive as
        // WM_NCLBUTTONDOWN and WPF - which only routes client-area input to content - would never
        // see it. Returning HTCLIENT over the charm fixes that, and is safe precisely because this
        // window has no frame worth preserving (WindowStyle=None, NoResize, no caption/borders).
        //
        // Applied in both render modes on purpose: layered mode would otherwise fall back to
        // per-pixel-alpha hit-testing, which ties input to the surface behaviour that misbehaves
        // on the affected machines. One input path, same on every GPU.
        if (msg == WM_NCHITTEST)
        {
            // Screen coords are packed as two *signed* 16-bit halves; a monitor left of or above
            // the primary one has negative coordinates, so these must be sign-extended rather
            // than masked, or the charm becomes unreachable on those displays.
            var packed = lParam.ToInt32();
            var screenX = unchecked((short)(packed & 0xFFFF));
            var screenY = unchecked((short)((packed >> 16) & 0xFFFF));

            handled = true;
            return new IntPtr(HitTestScreenPoint(screenX, screenY));
        }

        return IntPtr.Zero;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        RootCanvas.MouseMove += OnMouseMove;
        RootCanvas.MouseLeftButtonDown += OnMouseDown;
        RootCanvas.MouseLeftButtonUp += OnMouseUp;
        RootCanvas.MouseRightButtonDown += OnMouseRightButtonDown;
        RootCanvas.MouseWheel += OnMouseWheel;
        RootCanvas.MouseLeave += (_, _) => _interaction.OnMouseLeave();
        RootCanvas.LostMouseCapture += (_, _) =>
        {
            _anchorDragging = false;
            if (_interaction.IsGrabbing) _interaction.EndGrab();
            RootCanvas.Background = null;
        };

        // A tiny arrival nudge so the charm doesn't look like a static image on launch.
        _engine.Nudge(0.22);
        RenderFrame();
        EnsureTimerRunning();
        ScheduleIdleFlourish();
    }

    /// <summary>An occasional small nudge so the charm never looks like a static image over a
    /// long idle stretch. Reschedules itself on a randomized interval - deliberately a separate,
    /// rarely-firing timer rather than folding into the render loop, so it costs essentially
    /// nothing while the charm is just hanging there (a Tick every 20-40s, doing a couple of
    /// field checks, is negligible compared to running the 60fps render timer continuously).</summary>
    private void ScheduleIdleFlourish()
    {
        _idleTimer ??= new DispatcherTimer();
        _idleTimer.Stop();
        _idleTimer.Tick -= OnIdleFlourishTick;
        _idleTimer.Tick += OnIdleFlourishTick;
        _idleTimer.Interval = TimeSpan.FromSeconds(20 + _idleRng.NextDouble() * 20);
        _idleTimer.Start();
    }

    private void OnIdleFlourishTick(object? sender, EventArgs e)
    {
        if (IsVisible && _engine.IsAtRest && !_interaction.IsGrabbing && !_anchorDragging)
        {
            _engine.Nudge((_idleRng.NextDouble() - 0.5) * 0.09);
            EnsureTimerRunning();
        }
        ScheduleIdleFlourish();
    }

    // Baseline (96) * the Settings window's max Charm Scale (2.5) = 240 DIP, so 512px covers the
    // largest this charm can ever be drawn even at 2x display scaling, with headroom to spare.
    // Decoding the full source instead - Timekeeper's art is 1024x1258 - meant every rebuild of
    // this window's Image element (and, per the CacheMode note below, every frame while the
    // window is a layered/software-rendered surface) was pushing far more pixels through the
    // render pipeline than anything on screen could show.
    private void LoadCharmImage()
    {
        var scale = ScaleFactor();
        const double baseline = 96.0;
        var displayWidth = baseline * scale;

        // Decode exactly to the size we are going to display it at, eliminating
        // per-frame software rescaling costs and removing the need for BitmapCache.
        var bmp = ImageLoader.TryLoadForDisplay(
            _package.ImagePath, "CharmWindow.LoadCharmImage", (int)Math.Max(1, displayWidth), out var nativeWidth);
        CharmImage.Source = bmp;

        var hasValidImage = bmp is { PixelWidth: > 0 } && nativeWidth > 0;
        // The clockFace region below is authored in the source image's own pixel coordinates, so
        // it must scale against the source's true width - nativeWidth - not bmp.PixelWidth, which
        // now reflects the exact display size above and would misplace the overlay.
        var pixelWidth = hasValidImage ? nativeWidth : 1;
        var aspect = hasValidImage ? (double)bmp!.PixelHeight / bmp.PixelWidth : 1.0;

        _displayWidth = displayWidth;
        _displayHeight = _displayWidth * aspect;
        _lastScaleFactor = scale;
        CharmVisual.Width = _displayWidth;
        CharmVisual.Height = _displayHeight;
        CharmImage.Width = _displayWidth;
        CharmImage.Height = _displayHeight;
        _attachOffsetPixels = _displayHeight * AttachPointFractionY;

        _interaction.HitRadius = Math.Max(_displayWidth, _displayHeight) * 0.7;

        // ClockFace coordinates are authored in the charm's native source-image pixels, so they
        // scale by the same factor the image itself was just scaled by - stays correctly
        // positioned at any DisplayScale/Charm Scale without the manifest needing to know either.
        // Skip it entirely when the image failed to load: pixelWidth's fallback of 1 would
        // otherwise turn a ~0.2x scale factor into ~100x, placing the clock text tens of
        // thousands of pixels outside the window instead of just not rendering.
        if (hasValidImage)
            SetupClockFace(_displayWidth / pixelWidth);
        else
            HideClockFace();
    }

    /// <summary>Positions and starts (or stops) the live digital time readout for charms whose
    /// manifest declares a ClockFace. A no-op that leaves the text collapsed for every ordinary
    /// static-image charm. Each line sits in its own Viewbox, which scales the text to fill
    /// whatever box it's given - so a new/wider font never overflows the screen bezel the way a
    /// hand-picked FontSize ratio would (that's exactly what broke switching fonts once already).</summary>
    private void SetupClockFace(double pixelScale)
    {
        var digital = _package.Manifest.ClockFace?.Digital;
        if (digital is null)
        {
            HideClockFace();
            return;
        }

        // A small horizontal inset so text never touches the inner bezel edge.
        var boxLeft = digital.X * pixelScale + digital.Width * pixelScale * 0.06;
        var boxTop = digital.Y * pixelScale;
        var boxWidth = digital.Width * pixelScale * 0.88;
        var boxHeight = digital.Height * pixelScale;

        ClockTimeText.Foreground = ParseBrush(digital.TimeColor);
        ClockTimeBox.Visibility = Visibility.Visible;

        ClockDateBox.Visibility = digital.ShowDate ? Visibility.Visible : Visibility.Collapsed;
        if (digital.ShowDate)
        {
            // Balanced top/gap/bottom margins around the two lines rather than an even split,
            // which left a lot of dead space below the date line.
            Canvas.SetLeft(ClockTimeBox, boxLeft);
            Canvas.SetTop(ClockTimeBox, boxTop + boxHeight * 0.08);
            ClockTimeBox.Width = boxWidth;
            ClockTimeBox.Height = boxHeight * 0.42;

            Canvas.SetLeft(ClockDateBox, boxLeft);
            Canvas.SetTop(ClockDateBox, boxTop + boxHeight * 0.56);
            ClockDateBox.Width = boxWidth;
            ClockDateBox.Height = boxHeight * 0.30;
            ClockDateText.Foreground = ParseBrush(digital.DateColor);
        }
        else
        {
            Canvas.SetLeft(ClockTimeBox, boxLeft);
            Canvas.SetTop(ClockTimeBox, boxTop + boxHeight * 0.25);
            ClockTimeBox.Width = boxWidth;
            ClockTimeBox.Height = boxHeight * 0.5;
        }

        UpdateClockText();
        _clockTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick -= OnClockTick;
        _clockTimer.Tick += OnClockTick;
        _clockTimer.Start();
    }

    /// <summary>Collapses both clock-text lines and stops the tick timer - shared by "this charm
    /// has no ClockFace" and "the charm image failed to load, so there's no valid scale to
    /// position the text with".</summary>
    private void HideClockFace()
    {
        ClockTimeBox.Visibility = Visibility.Collapsed;
        ClockDateBox.Visibility = Visibility.Collapsed;
        _clockTimer?.Stop();
    }

    private void OnClockTick(object? sender, EventArgs e) => UpdateClockText();

    private void UpdateClockText()
    {
        var now = DateTime.Now;
        // Invariant on purpose: the clock's pixel font only has Latin letters, and several cultures
        // have no AM/PM text at all, which would make the 12-hour clock ambiguous.
        ClockTimeText.Text = now.ToString(Settings.Use24HourClock ? "HH:mm" : "h:mm tt", CultureInfo.InvariantCulture);
        // ClockDateBox (the Viewbox) is what SetupClockFace actually toggles for ShowDate -
        // ClockDateText's own Visibility is never set and stays at its XAML default of Visible,
        // so checking that instead would never skip this regardless of ShowDate.
        if (ClockDateBox.Visibility == Visibility.Visible)
            ClockDateText.Text = now.ToString("ddd d", CultureInfo.InvariantCulture).ToUpperInvariant();
    }

    private static SolidColorBrush ParseBrush(string hex)
    {
        try { return ColorConverter.ConvertFromString(hex) is Color color ? new SolidColorBrush(color) : Brushes.White; }
        catch (Exception ex) when (ex is FormatException or NotSupportedException) { return Brushes.White; }
    }

    /// <summary>Sizes the overlay to fit the full swing arc and places it over the configured
    /// monitor so the local anchor point lands at the saved top-edge fraction.</summary>
    private void LayoutAndPosition()
    {
        var screen = MonitorHelper.FindByDeviceName(Settings.MonitorDeviceName) ?? MonitorHelper.PrimaryScreen;
        var dpiScale = _hwnd == IntPtr.Zero ? 1.0 : MonitorHelper.GetDpiScale(_hwnd);
        _dpiScale = dpiScale;
        var boundsDip = MonitorHelper.BoundsToDip(screen.Bounds, dpiScale);

        var maxRadius = _engine.Settings.StringLength * 1.4;
        var windowWidth = 2 * maxRadius + _displayWidth + 40;
        var windowHeight = Settings.AnchorTopMargin + maxRadius + _displayHeight + 60;

        Width = windowWidth;
        Height = windowHeight;

        _localAnchorX = windowWidth / 2;
        _localAnchorY = Settings.AnchorTopMargin + 6;
        _engine.AnchorX = _localAnchorX;
        _engine.AnchorY = _localAnchorY;

        var desiredAnchorScreenX = boundsDip.Left + boundsDip.Width * Settings.AnchorXFraction;
        var left = desiredAnchorScreenX - _localAnchorX;
        var minLeft = boundsDip.Left - maxRadius;
        var maxLeft = boundsDip.Left + boundsDip.Width - windowWidth + maxRadius;
        Left = Math.Clamp(left, Math.Min(minLeft, maxLeft), Math.Max(minLeft, maxLeft));
        Top = boundsDip.Top;

        Canvas.SetLeft(AnchorDot, _localAnchorX - AnchorDot.Width / 2);
        Canvas.SetTop(AnchorDot, _localAnchorY - AnchorDot.Height / 2);

        RenderFrame();
    }

    // ---- Input ---------------------------------------------------------

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(RootCanvas);

        if (_anchorDragging)
        {
            UpdateAnchorDrag();
            return;
        }

        _interaction.OnMouseMove(pos.X, pos.Y);

        if (!_interaction.IsGrabbing)
        {
            // Cursor only - click-through is decided per hit test in WndProc now, so there is no
            // window style to keep in sync here. Reaching this handler at all already means
            // WM_NCHITTEST claimed the point.
            var shouldCapture = _interaction.IsHovering || AnchorHitTest(pos);
            Cursor = shouldCapture ? Cursors.Hand : Cursors.Arrow;
        }
    }

    private static readonly Brush DragCaptureBrush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(RootCanvas);
        _mouseDownPos = pos;
        _mouseDownClickCount = e.ClickCount;

        if (AnchorHitTest(pos))
        {
            _anchorDragging = true;
            RootCanvas.Background = DragCaptureBrush;
            RootCanvas.CaptureMouse();
            _anchorDragStartScreenX = PointToScreenX(e);
            _anchorDragStartLeft = Left;
            e.Handled = true;
            return;
        }

        // Capture only if the grab actually started - capturing without one would never be released.
        if (_interaction.TryBeginGrab(pos.X, pos.Y))
        {
            RootCanvas.Background = DragCaptureBrush;
            RootCanvas.CaptureMouse();
            EnsureTimerRunning();
            e.Handled = true;
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        RootCanvas.Background = null;

        if (_anchorDragging)
        {
            _anchorDragging = false;
            RootCanvas.ReleaseMouseCapture();
            PersistAnchorPosition();
            return;
        }

        if (_interaction.IsGrabbing)
        {
            var pos = e.GetPosition(RootCanvas);
            var moved = (pos - _mouseDownPos).Length;
            RootCanvas.ReleaseMouseCapture();
            _interaction.EndGrab();
            if (moved < 6)
                _interaction.RegisterClick(_mouseDownClickCount);
            EnsureTimerRunning();
        }
    }

    private void OnMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(RootCanvas);
        var isOverCharm = _interaction.HitTest(pos.X, pos.Y) || AnchorHitTest(pos) || (e.OriginalSource is DependencyObject dep && (CharmVisual == dep || CharmVisual.IsAncestorOf(dep)));
        if (!isOverCharm)
            return;

        // Cancel any in-progress grab before handing off to the menu - Show() below pumps its
        // own modal loop, so we'd otherwise never see the matching mouse-up.
        if (_interaction.IsGrabbing)
        {
            RootCanvas.ReleaseMouseCapture();
            _interaction.EndGrab();
            RootCanvas.Background = null;
        }

        var screenPoint = PointToScreen(e.GetPosition(this));
        _tray.ShowContextMenu(new System.Drawing.Point((int)screenPoint.X, (int)screenPoint.Y));
        e.Handled = true;
    }

    /// <summary>Scroll-to-resize while hovering the charm - only reachable once the window is
    /// already non-transparent, i.e. the cursor is confirmed over the charm.</summary>
    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(RootCanvas);
        if (!_interaction.HitTest(pos.X, pos.Y)) return;

        var step = 0.06 * Math.Sign(e.Delta);
        Settings.CharmScale = Math.Clamp(Settings.CharmScale + step, 0.4, 2.5);
        _settingsManager.Save();
        ApplySettingsChanged();
        e.Handled = true;
    }

    private double PointToScreenX(MouseButtonEventArgs e) => PointToScreen(e.GetPosition(this)).X;

    private bool AnchorHitTest(Point local)
    {
        var dx = local.X - _localAnchorX;
        var dy = local.Y - _localAnchorY;
        return dx * dx + dy * dy <= AnchorHitRadius * AnchorHitRadius;
    }

    private void UpdateAnchorDrag()
    {
        var screenX = PointToScreen(Mouse.GetPosition(this)).X;
        var screen = MonitorHelper.FindByDeviceName(Settings.MonitorDeviceName) ?? MonitorHelper.PrimaryScreen;
        var dpiScale = MonitorHelper.GetDpiScale(_hwnd);
        // PointToScreen gives real pixels but Left is in scaled units, so at 150% scaling the charm
        // used to slide half as far again as the cursor did.
        var dx = (screenX - _anchorDragStartScreenX) / dpiScale;
        var boundsDip = MonitorHelper.BoundsToDip(screen.Bounds, dpiScale);

        var newLeft = _anchorDragStartLeft + dx;
        var min = boundsDip.Left - (_engine.Settings.StringLength * 1.4);
        var max = boundsDip.Left + boundsDip.Width - Width + (_engine.Settings.StringLength * 1.4);
        Left = Math.Clamp(newLeft, Math.Min(min, max), Math.Max(min, max));
    }

    private void PersistAnchorPosition()
    {
        var screen = MonitorHelper.FindByDeviceName(Settings.MonitorDeviceName) ?? MonitorHelper.PrimaryScreen;
        var dpiScale = MonitorHelper.GetDpiScale(_hwnd);
        var boundsDip = MonitorHelper.BoundsToDip(screen.Bounds, dpiScale);

        var anchorScreenX = Left + _localAnchorX;
        var fraction = boundsDip.Width > 0 ? (anchorScreenX - boundsDip.Left) / boundsDip.Width : Settings.AnchorXFraction;
        Settings.AnchorXFraction = Math.Clamp(fraction, 0.0, 1.0);
        _settingsManager.Save();
    }



    // ---- Render loop -----------------------------------------------------

    private void EnsureTimerRunning()
    {
        if (!_isRendering)
        {
            _clock.Restart();
            _lastTick = 0;
            CompositionTarget.Rendering += OnTick;
            _isRendering = true;
        }
    }

    private void StopRendering()
    {
        if (_isRendering)
        {
            CompositionTarget.Rendering -= OnTick;
            _isRendering = false;
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        var dt = now - _lastTick;
        _lastTick = now;

        _engine.Step(dt);

        if (_engine.IsAtRest && !_interaction.IsGrabbing && !_anchorDragging)
        {
            // Snap before this last render, so the frame that actually lands on screen shows
            // the clean rest pose rather than whatever sub-threshold residual Step() left behind.
            _engine.SnapToRest();
            RenderFrame();
            StopRendering();
        }
        else
        {
            RenderFrame();
        }
    }

    private void RenderFrame()
    {
        var bobX = _engine.BobX;
        var bobY = _engine.BobY;
        var attachY = bobY - _displayHeight / 2 + _attachOffsetPixels;

        Canvas.SetLeft(CharmVisual, bobX - _displayWidth / 2);
        Canvas.SetTop(CharmVisual, bobY - _displayHeight / 2);
        SpinTransform.Angle = _engine.Spin * 180.0 / Math.PI;

        var start = new Point(_localAnchorX, _localAnchorY);
        var end = new Point(bobX, attachY);
        var mid = new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2);

        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        var sag = Math.Clamp(_engine.ThetaVelocity * _engine.Radius * 0.02, -14, 14);
        var control = len > 0.001
            ? new Point(mid.X + (-dy / len) * sag, mid.Y + (dx / len) * sag)
            : mid;

        // The string geometry is rebuilt every rendered frame while the charm is moving (up to
        // 60 times/sec) - reusing one PathFigure/Segment/Geometry set and just moving its points
        // avoids allocating three new objects per frame for the GC to clean up later.
        if (_stringSegment is null)
        {
            _stringSegment = new QuadraticBezierSegment(control, end, true);
            _stringFigure = new PathFigure(start, new PathSegment[] { _stringSegment }, false);
            StringPath.Data = new PathGeometry(new[] { _stringFigure });
        }
        else
        {
            _stringFigure!.StartPoint = start;
            _stringSegment.Point1 = control;
            _stringSegment.Point2 = end;
        }

        UpdateClickableRegion(bobX, bobY, start, control, end);
    }

    /// <summary>
    /// Reshapes the window to just the parts that are actually drawn - the charm, its anchor, and
    /// a thin band following the string - so every other pixel of this full-height overlay stops
    /// belonging to the window and clicks there land on whatever is underneath.
    ///
    /// Rebuilt as the charm swings, but only when the shape has actually moved by a whole pixel:
    /// at rest that is never, and mid-swing it is a handful of small rectangles, which keeps this
    /// far cheaper than it looks and stops it from becoming per-frame churn the compositor has to
    /// keep up with.
    /// </summary>
    private void UpdateClickableRegion(double bobX, double bobY, Point start, Point control, Point end)
    {
        if (_hwnd == IntPtr.Zero) return;

        var s = _dpiScale;
        // Rotation happens about the charm's centre, so the drawn sprite can reach beyond its
        // upright box by up to half the difference between its diagonal and its side. Padding by
        // the diagonal keeps the region covering the art at every spin angle.
        var half = Math.Sqrt(_displayWidth * _displayWidth + _displayHeight * _displayHeight) / 2 + 2;

        var parts = new List<NativeMethods.RECT>(StringRegionSamples + 2)
        {
            Rect(bobX - half, bobY - half, bobX + half, bobY + half, s),
            Rect(_localAnchorX - AnchorHitRadius, _localAnchorY - AnchorHitRadius,
                 _localAnchorX + AnchorHitRadius, _localAnchorY + AnchorHitRadius, s),
        };

        // The string is a quadratic bezier; sampling it into small squares traces it closely enough
        // at its 1.3px stroke width, without the region having to describe a curve.
        //
        // The sample COUNT has to scale with how long the string currently is. At a fixed count the
        // spacing grows with the string, and once the centres are further apart than a square is
        // wide the squares stop touching - the region becomes a dotted chain that clips the string
        // into dashes with a hard edge at every gap. Grabbing stretches the string well past its
        // resting length, which is exactly when the gaps got widest and the artefact most visible.
        // Stepping by bandHalf keeps consecutive squares overlapping by half their width at any
        // length; the Manhattan span is a cheap over-estimate of the curve length, which errs
        // toward more samples rather than fewer.
        const double bandHalf = 3;
        var span = Math.Abs(end.X - start.X) + Math.Abs(end.Y - start.Y);
        var samples = (int)Math.Clamp(Math.Ceiling(span / bandHalf), StringRegionSamples, 240);
        for (var i = 0; i <= samples; i++)
        {
            var t = (double)i / samples;
            var mt = 1 - t;
            var px = mt * mt * start.X + 2 * mt * t * control.X + t * t * end.X;
            var py = mt * mt * start.Y + 2 * mt * t * control.Y + t * t * end.Y;
            parts.Add(Rect(px - bandHalf, py - bandHalf, px + bandHalf, py + bandHalf, s));
        }

        // Hash every rect, not just the first and last: the string's sag is driven by swing
        // velocity, so the curve can change shape while both endpoints round to the same pixel.
        // Sampling only the ends let those frames keep a stale region that no longer follows the
        // string being drawn through it.
        var hash = new HashCode();
        foreach (var part in parts)
        {
            hash.Add(part.Left);
            hash.Add(part.Top);
            hash.Add(part.Right);
            hash.Add(part.Bottom);
        }
        var signature = hash.ToHashCode();
        if (signature == _regionSignature) return;
        _regionSignature = signature;

        NativeMethods.SetClickableRegion(_hwnd, parts);
    }

    /// <summary>Floor on the string's region samples - the actual count scales with its current
    /// length (see UpdateClickableRegion). Only reached when the charm is hanging almost straight
    /// down at a small scale, where the string is short enough that this many already overlap.</summary>
    private const int StringRegionSamples = 14;
    private int _regionSignature;

    private static NativeMethods.RECT Rect(double l, double t, double r, double b, double scale) => new()
    {
        Left = (int)Math.Floor(l * scale),
        Top = (int)Math.Floor(t * scale),
        Right = (int)Math.Ceiling(r * scale),
        Bottom = (int)Math.Ceiling(b * scale),
    };

    // ---- Public control surface (tray menu) ------------------------------

    public string CharmId => _package.Manifest.Id;

    public void ShowCharm()
    {
        Show();
        EnsureTimerRunning();
        ScheduleIdleFlourish();
        _clockTimer?.Start();
    }

    public void HideCharm()
    {
        StopRendering();
        _idleTimer?.Stop();
        _clockTimer?.Stop();
        Hide();
    }

    public void ApplySettingsChanged()
    {
        _engine.Intensity = Settings.PhysicsIntensity;
        _engine.Enabled = Settings.EnablePhysics;
        Topmost = Settings.AlwaysOnTop;

        // Scale affects both the sprite size and the resting string length, so both the
        // image and the window's swing-arc bounds need to be recomputed.
        var newScale = ScaleFactor();
        _engine.Settings.StringLength = Math.Max(20, _package.Manifest.Physics.StringLength * newScale);

        // LoadCharmImage does a real disk read + bitmap decode (plus a clock-face layout/color
        // reparse for ClockFace charms) - this fires on every settings change, including ones
        // with nothing to do with size (24-hour clock, physics intensity, ...), so only pay for it
        // when the scale actually changed. A live clock's display format can still depend on
        // Settings even when scale didn't change, so keep that one cheap update either way.
        if (Math.Abs(newScale - _lastScaleFactor) > 0.0001)
            LoadCharmImage();
        else if (_package.Manifest.ClockFace is not null)
            UpdateClockText();

        LayoutAndPosition();

        EnsureTimerRunning();
    }

    public void ResetPosition()
    {
        Settings.AnchorXFraction = 0.92;
        _settingsManager.Save();
        LayoutAndPosition();
        _engine.Nudge(0.2);
        EnsureTimerRunning();
    }
}
