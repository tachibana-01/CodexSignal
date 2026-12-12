using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CodexSignal.Preferences;

namespace CodexSignal.Windows;

internal sealed class ComposerOverlay(Func<nint>? foregroundWindow = null) : IDisposable
{
    private readonly Func<nint> _foregroundWindow = foregroundWindow ?? Native.GetForegroundWindow;
    private ComposerTarget? _target;
    private StripState? _state;
    private StripLayout? _layout;
    private ProductSettings _preferences = new();
    private OverlayColors _colors = OverlayColors.Light;
    private HwndSource? _visual, _hit, _panel, _tip;
    private Native.MouseProc? _mouseCallback;
    private nint _mouseHook;
    private Int32Rect _stripBounds, _panelBounds;
    private bool _mousePressed;
    private long _nextThemeSample;
    private bool HasInput => IsSurfaceVisible(_hit);
    internal bool NeedsPromptGeometry => (_detailNearStrip && _panel is { IsDisposed: false, RootVisual: StatisticsCard }) ||
        (!HasInput && _target is { } target && HostPointerIssue(target) is null) ||
        (_hoveredField >= 0 && Environment.TickCount64 - _hoverSince < 500);
    private string? _surfaceIssue, _inputIssue;
    private string? _hoverText;
    private int _hoveredField = -1;
    private long _hoverSince;
    private DetailScope _scope;
    private int _detailAnchorX;
    private bool _detailNearStrip;

    internal event Action<UsageScope>? ScopeRequested;
    private bool IsScopeMenu => _panel is { IsDisposed: false, RootVisual: StripScopeMenu };
    internal bool IsVisible => IsSurfaceVisible(_visual);
    internal Int32Rect? PaintedBounds => IsVisible ? _stripBounds : null;
    internal string? SurfaceIssue => _surfaceIssue;
    internal string Diagnostics => $" theme={(_colors == OverlayColors.Dark ? "dark" : "light")}" +
        $" fields={_layout?.Parts.Count(part => part.Icon != StripIcon.None) ?? 0}" +
        $" placeholders={_layout?.Parts.Count(part => part.Text == "—") ?? 0}" +
        $" panel={_panel is not null && !IsScopeMenu} tooltip={_tip is not null} hit={HasInput}" +
        $" modeMenu={IsScopeMenu} usageScope={_preferences.Scope}" +
        (_surfaceIssue is not null ? $" surface={_surfaceIssue}" : "") +
        (!HasInput && _inputIssue is not null ? $" input={_inputIssue} rowVerified={_target?.InteractionVerified}" : "") +
        (IsVisible ? $" strip={_stripBounds.X},{_stripBounds.Y},{_stripBounds.Width},{_stripBounds.Height}" : "") +
        (_panel is null || IsScopeMenu ? "" : $" scope={_scope}");

    internal void Present(ComposerTarget target, StripState state, ProductSettings preferences, bool allowHit)
    {
        var previous = _target;
        var previousState = _state;
        bool settingsChanged = _preferences != preferences;
        if (previous?.Window.Handle != target.Window.Handle || _visual is { IsDisposed: true })
            Hide();

        bool geometryChanged = previous?.Window != target.Window || previous.Gap != target.Gap ||
            previous.ComposerTop != target.ComposerTop;
        bool limitsChanged = previous?.VerifiedFootprint != target.VerifiedFootprint;
        bool bindingChanged = previousState?.SessionId != state.SessionId || previousState?.Mode != state.Mode;
        if (_panel is not null && (bindingChanged || settingsChanged || geometryChanged ||
            (previous?.EditorFocused == true && !target.EditorFocused))) ClosePanel();

        _target = target;
        _state = state;
        _preferences = preferences;
        var previousColors = _colors;
        long now = Environment.TickCount64;
        if (settingsChanged || geometryChanged || now >= _nextThemeSample)
        {
            _colors = preferences.Theme switch
            {
                ThemePreference.Light => OverlayColors.Light,
                ThemePreference.Dark => OverlayColors.Dark,
                _ => ReadColors(target) ?? _colors
            };
            _nextThemeSample = now + 1000;
        }
        bool changed = settingsChanged || geometryChanged || limitsChanged || previousState != state ||
            _colors != previousColors || _layout is null;
        if (settingsChanged || geometryChanged || bindingChanged || previousColors != _colors) ResetHover();
        if (changed || !IsVisible)
        {
            if (!RenderStrip()) return;
        }
        else if (!target.CanPaint(_stripBounds))
        {
            WithholdDrawing("StripObstructed");
            return;
        }

        string? gate = !allowHit ? "AwaitingPlacement" : !target.CanInteract(_stripBounds) ?
            FootprintInputIssue(target) : HostPointerIssue(target);
        if (gate is not null) SuspendInteraction(gate);
        else
        {
            try
            {
                if (_hit is { IsDisposed: true } || _hit?.Handle == nint.Zero) DisposeSurface(ref _hit);
                _hit ??= Surface("CodexSignal input", target.Window.Handle, hitOnly: true, hook: HitMessage);
                if (!Native.Place(_hit.Handle, _visual!.Handle, _stripBounds)) RecoverInteraction("InputPlacementRetry");
                else _inputIssue = null;
            }
            catch (Exception error) when (IsSurfaceError(error)) { RecoverInteraction("InputUnavailable"); }
        }

        if (IsScopeMenu && previousColors != _colors) ClosePanel();
        else if (_panel?.RootVisual is StatisticsCard && (changed || previous?.Model != target.Model ||
            (_detailNearStrip && !target.CanOpenNearStrip))) RenderPanel();
    }

    internal void Pulse()
    {
        try { UpdateInteraction(); }
        catch (Exception error) when (IsSurfaceError(error)) { RecoverInteraction("InputUnavailable"); }
    }

    private void UpdateInteraction()
    {
        if (_target is null) return;
        if (_visual is { } visual && IsSurfaceVisible(visual) && !Native.IsSeated(visual.Handle, _target.Window.Handle))
        {
            // Nonactivating host popups can be inserted while focus and geometry stay unchanged.
            SuspendInteraction("NativeDrawingOrder");
            if (!Native.Place(visual.Handle, _target.Window.Handle, _stripBounds)) WithholdDrawing("NativeOrder");
            return;
        }
        if (!HasInput) return;
        string? inputGate = HostPointerIssue(_target) ?? (!InputStackIntact() ? "NativeInputOrder" : null);
        if (inputGate is not null)
        {
            SuspendInteraction(inputGate);
            return;
        }
        if (_hit is null || !Native.GetCursorPos(out Native.Pixel cursor)) return;
        if (_panel is not null && _mouseHook == 0)
        {
            bool pressed = Native.IsPressed(1) || Native.IsPressed(2) || Native.IsPressed(4);
            if (pressed && !_mousePressed && !Contains(_stripBounds, cursor) && !Contains(_panelBounds, cursor))
                ClosePanel();
            _mousePressed = pressed;
        }

        if (_panel is not null || _layout is null || !Contains(_stripBounds, cursor) ||
            Native.RootAt(new Point(cursor.X, cursor.Y)) != _hit.Handle)
        {
            ResetHover();
            return;
        }

        double scale = _target.Window.Dpi / 96.0;
        double left = (cursor.X - _stripBounds.X) / scale;
        int field = _layout.FieldAt(left);
        string text = field < _layout.Parts.Length ? _layout.Parts[field].Tooltip : StripLayout.DisclosureTooltip(_preferences.Scope);
        if (field != _hoveredField)
        {
            _hoveredField = field;
            Drawing?.Highlight(field);
            if (_tip is null) _hoverSince = Environment.TickCount64;
        }
        // Delay the initial hint only. Sliding across fields and live counters
        // should update the existing non-activating window without a blank frame.
        if (_preferences.ShowTooltips && text != _hoverText &&
            (_tip is not null || Environment.TickCount64 - _hoverSince >= 500))
        {
            _hoverText = text;
            ShowTooltip(text);
        }
    }

    internal void Hide()
    {
        StopOutsideClickObserver();
        DisposeSurface(ref _panel);
        ResetHover();
        DisposeSurface(ref _hit);
        DisposeSurface(ref _visual);
        _target = null;
        _state = null;
        _layout = null;
        _mousePressed = false;
        _surfaceIssue = null;
        _inputIssue = null;
    }

    internal void SuspendInteraction(string reason = "AwaitingVerification")
    {
        _inputIssue = reason;
        if (HasInput) Native.ShowWindow(_hit!.Handle, 0);
        ClosePanel();
        ResetHover();
    }

    public void Dispose() => Hide();

    private string? HostPointerIssue(ComposerTarget target) =>
        _foregroundWindow() != target.Window.Handle ? "Background" :
        Native.HostPointerIssue(target.Window.Handle, _visual?.Handle ?? 0, _hit?.Handle ?? 0, _panel?.Handle ?? 0, _tip?.Handle ?? 0);

    private static string FootprintInputIssue(ComposerTarget target) =>
        target.InteractionVerified ? "PointerObstructed" : "RowNotVerified";

    private bool InputStackIntact() => _visual is { } visual && _hit is { } hit &&
        Native.IsSeated(hit.Handle, visual.Handle) &&
        (_panel is null || Native.IsSeated(_panel.Handle, hit.Handle)) &&
        (_tip is null || Native.IsSeated(_tip.Handle, hit.Handle));

    private StripDrawing? Drawing => _visual is { IsDisposed: false, RootVisual: StripDrawing drawing } ? drawing : null;

    internal bool WithholdDrawing(string reason)
    {
        _surfaceIssue = reason;
        SuspendInteraction(reason);
        if (_visual is { } visual && IsSurfaceVisible(visual)) Native.ShowWindow(visual.Handle, 0);
        return false;
    }

    private static bool IsSurfaceError(Exception error) =>
        error is InvalidOperationException or System.ComponentModel.Win32Exception or COMException;

    private void RecoverInteraction(string reason)
    {
        SuspendInteraction(reason);
        _surfaceIssue = reason;
        if (_target is null || _visual is not { IsDisposed: false } visual ||
            !_target.Window.IsCurrent() || !_target.CanPaint(_stripBounds) ||
            !Native.IsDrawingSafe(visual.Handle, _target.Window.Handle, _stripBounds))
            WithholdDrawing("DrawingNeedsRecheck");
    }

    private bool RenderStrip()
    {
        if (_target is null || _state is null) return false;
        Rect gap = _target.Gap;
        // Counters can grow while a local check verifies an earlier, narrower drawing.
        // Lay out current values inside that exact proof until the full row is verified again.
        if (_target.VerifiedFootprint is { } footprint) gap.Intersect(footprint);
        if (gap.IsEmpty || gap.Width <= 0 || gap.Height <= 0) return WithholdDrawing("StripDoesNotFit");
        double scale = _target.Window.Dpi / 96.0;
        int left = (int)Math.Ceiling(gap.Left);
        int top = (int)Math.Ceiling(gap.Top);
        int available = (int)Math.Floor(gap.Right) - left;
        int height = (int)Math.Floor(gap.Bottom) - top;
        _layout = StripLayout.Measure(_state, available / scale, scale, _preferences);
        if (_layout is null || height <= 0) return WithholdDrawing("StripDoesNotFit");

        int width = (int)Math.Ceiling(_layout.Width * scale);
        if (width > available) return WithholdDrawing("StripDoesNotFit");
        var bounds = new Int32Rect(left + (available - width) / 2, top, width, height);
        _stripBounds = bounds;
        if (!_target.CanPaint(bounds)) return WithholdDrawing("StripObstructed");
        _visual ??= Surface("CodexSignal status", _target.Window.Handle, passThrough: true);
        double? remaining = _state.IsConfirmedBlank ? 1 : _state.DisplaySnapshot?.ContextRemaining;
        if (Drawing is not { } drawing)
        {
            drawing = new StripDrawing(_layout, _colors, scale, _panel is not null && !IsScopeMenu, remaining);
        }
        else drawing.Update(_layout, _colors, scale, remaining);
        drawing.Width = width / scale;
        drawing.Height = height / scale;
        if (_visual.RootVisual != drawing) _visual.RootVisual = drawing;
        drawing.Highlight(_hoveredField);
        if (!Native.Place(_visual.Handle, _target.Window.Handle, bounds)) return WithholdDrawing("NativeOrder");
        _surfaceIssue = null;
        return true;
    }

    private nint HitMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message is not (0x0084 or 0x0020 or Native.LeftButtonUp or Native.RightButtonUp))
            return NoActivate(hwnd, message, wParam, lParam, ref handled);
        string? inputGate = _target is null || !HasInput ? "AwaitingVerification" :
            HostPointerIssue(_target) ?? (!InputStackIntact() ? "NativeInputOrder" : null);
        if (inputGate is not null)
        {
            if (message == 0x0084) // WM_NCHITTEST while a focus, capture or stacking change is being dispatched
            {
                if (_hit is { } input && input.Handle == hwnd && IsSurfaceVisible(input))
                {
                    // HTTRANSPARENT only guarantees forwarding within one GUI thread.
                    // Withdraw this HWND now so Windows can hit-test the host's own thread.
                    Native.ShowWindow(hwnd, 0);
                    input.Dispatcher.BeginInvoke(() =>
                    {
                        if (_hit == input && !IsSurfaceVisible(input)) SuspendInteraction(inputGate);
                    });
                }
                handled = true;
                return -1; // HTTRANSPARENT
            }
            return NoActivate(hwnd, message, wParam, lParam, ref handled);
        }
        if (message == 0x0020) // WM_SETCURSOR, over the verified click surface only
        {
            System.Windows.Forms.Cursor.Current = System.Windows.Forms.Cursors.Hand;
            handled = true;
            return 1;
        }
        if (message is Native.LeftButtonUp or Native.RightButtonUp && HasInput &&
            _hit?.Handle == hwnd && _target is not null && WindowStamp.Foreground() == _target.Window)
        {
            handled = true;
            try
            {
                ResetHover();
                bool menu = IsScopeMenu;
                if (message == Native.RightButtonUp)
                {
                    ClosePanel();
                    if (!menu) OpenScopeMenu();
                }
                else if (_panel is null || menu)
                {
                    if (menu) ClosePanel();
                    RenderPanel();
                }
                else ClosePanel();
            }
            catch (Exception error) when (IsSurfaceError(error))
            {
                RecoverInteraction("PopupUnavailable");
            }
            return 0;
        }
        return NoActivate(hwnd, message, wParam, lParam, ref handled);
    }

    private void RenderPanel(bool preserveScroll = true)
    {
        try { RenderPanelContent(preserveScroll); }
        catch (Exception error) when (IsSurfaceError(error)) { RecoverInteraction("PanelUnavailable"); }
    }

    private void RenderPanelContent(bool preserveScroll)
    {
        if (_target is null || _state is null) return;
        bool hasData = _state.DisplaySnapshot is not null;
        if (_panel is null)
        {
            _detailAnchorX = PopupPlacement.DetailsAnchorX(_stripBounds, _layout?.ChevronLeft, _target.Window.Dpi / 96.0);
            _detailNearStrip = _target.CanOpenNearStrip && Environment.TickCount64 - _target.SampledAt <= 650;
        }
        // A growing counter can move the chevron. Keep this opening's anchor, yielding
        // the editor once if a draft or a composition becomes active underneath the card.
        else _detailNearStrip &= _target.CanOpenNearStrip;
        if (_panel is null || (!hasData && _scope is DetailScope.Request or DetailScope.Timing))
            _scope = _preferences.Scope == UsageScope.Turn ? DetailScope.Turn : DetailScope.Session;
        var previous = _panel?.RootVisual as StatisticsCard;
        double offset = preserveScroll ? previous?.Scroll.VerticalOffset ?? 0 : 0;
        // Keep the actual buttons alive across token updates, including a mouse-down/up pair.
        var content = previous?.Palette == _colors && previous.HasPicker == hasData
            ? previous : new StatisticsCard(_colors, hasData, _scope, SelectScope);
        content.ShowScope(_state, _target.Model, _scope);
        if (!TryPlacePopup(content, PopupPlacement.DetailsWidthDip, out Int32Rect bounds, isDetails: true))
        {
            ClosePanel();
            return;
        }
        _panelBounds = bounds;
        bool create = _panel is null;
        // Placement owns both the native origin and size. A content-sized HWND would
        // resize itself at its old top-left when WPF processes the next layout pass.
        _panel ??= Surface("CodexSignal statistics", _target.Window.Handle, initialBounds: bounds);
        if (previous != content) _panel.RootVisual = content;
        content.Scroll.ScrollToVerticalOffset(offset);
        if (!Native.Place(_panel.Handle, _hit?.Handle ?? _visual!.Handle, bounds))
        {
            ClosePanel();
            return;
        }
        if (create)
        {
            StartOutsideClickObserver();
            Drawing?.SetExpanded(true);
        }
    }

    private void OpenScopeMenu()
    {
        if (_target is null || !Native.GetCursorPos(out var cursor)) return;
        var content = new StripScopeMenu(_preferences.Scope, _colors, ChangeUsageScope);
        if (!TryPlacePopup(content, 176, out var bounds, menuAnchorX: cursor.X)) return;
        _panel = Surface("CodexSignal scope", _target.Window.Handle);
        _panel.RootVisual = content;
        _panelBounds = bounds;
        if (Native.Place(_panel.Handle, _hit?.Handle ?? _visual!.Handle, bounds)) StartOutsideClickObserver();
        else ClosePanel();
    }

    private void ChangeUsageScope(UsageScope scope)
    {
        if (_panel?.RootVisual is not StripScopeMenu menu || !HasInput || _target is null ||
            HostPointerIssue(_target) is not null || WindowStamp.Foreground() != _target.Window) return;
        try
        {
            if (scope != _preferences.Scope) ScopeRequested?.Invoke(scope);
            if (_panel?.RootVisual == menu) ClosePanel();
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or
            System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            menu.ShowSaveError();
        }
    }

    private void SelectScope(DetailScope scope)
    {
        if (_scope == scope || !HasInput || _panel is null || _target is null ||
            HostPointerIssue(_target) is not null || WindowStamp.Foreground() != _target.Window) return;
        _scope = scope;
        RenderPanel(preserveScroll: false);
    }

    private void ShowTooltip(string description)
    {
        try { ShowTooltipContent(description); }
        catch (Exception error) when (IsSurfaceError(error))
        {
            ResetHover();
            _surfaceIssue = "TooltipUnavailable";
        }
    }

    private void ShowTooltipContent(string description)
    {
        if (_target is null || !HasInput || HostPointerIssue(_target) is not null)
        {
            ResetHover();
            return;
        }
        var content = StatisticsCard.Tooltip(description, _colors);
        content.Measure(new Size(320, double.PositiveInfinity));
        if (!TryPlacePopup(content, content.DesiredSize.Width, out Int32Rect bounds))
        {
            ResetHover();
            return;
        }
        _tip ??= Surface("CodexSignal tooltip", _target.Window.Handle, passThrough: true, initialBounds: bounds);
        _tip.RootVisual = content;
        if (!Native.Place(_tip.Handle, _hit?.Handle ?? _visual!.Handle, bounds)) ResetHover();
    }

    private bool TryPlacePopup(FrameworkElement content, double desiredWidth, out Int32Rect bounds, bool isDetails = false,
        int? menuAnchorX = null)
    {
        bounds = Int32Rect.Empty;
        if (_target is null) return false;
        Rect limits = _target.Window.Client;
        double scale = _target.Window.Dpi / 96.0;
        int? preferredLeft = null;
        if (isDetails || menuAnchorX.HasValue)
        {
            int anchor = menuAnchorX ?? _detailAnchorX;
            var workArea = System.Windows.Forms.Screen.GetWorkingArea(
                new System.Drawing.Point(anchor, _stripBounds.Y + _stripBounds.Height / 2));
            limits.Intersect(new Rect(workArea.X, workArea.Y, workArea.Width, workArea.Height));
            preferredLeft = anchor;
        }
        double anchorTop = menuAnchorX.HasValue || (isDetails && _detailNearStrip) ? _stripBounds.Y : _target.ComposerTop;
        if (!PopupPlacement.TryCalculate(limits, anchorTop, desiredWidth, scale,
                _stripBounds, preferredLeft, out var placement)) return false;

        double widthDip = placement.Width / scale;
        if (isDetails || menuAnchorX.HasValue) content.Width = widthDip;
        bool scrollable = isDetails && placement.MaximumHeight >= 80 * scale;
        // Changing ScrollViewer.Content schedules its template and ancestor measure for
        // the next dispatcher layout. Flush that change before asking for the natural height.
        if (isDetails)
        {
            content.MaxHeight = scrollable ? placement.MaximumHeight / scale : double.PositiveInfinity;
            content.UpdateLayout();
        }
        content.Measure(new Size(widthDip, double.PositiveInfinity));
        int height = (int)Math.Ceiling(content.DesiredSize.Height * scale);
        if (scrollable) height = Math.Min(height, placement.MaximumHeight);
        if (height <= 0 || height > placement.MaximumHeight) return false;

        bounds = placement.BoundsForHeight(height);
        return true;
    }

    private static bool Contains(Int32Rect bounds, Native.Pixel point) =>
        point.X >= bounds.X && point.X < bounds.X + bounds.Width &&
        point.Y >= bounds.Y && point.Y < bounds.Y + bounds.Height;

    private static bool IsSurfaceVisible(HwndSource? surface) =>
        surface is { IsDisposed: false } && Native.IsWindowVisible(surface.Handle);

    private OverlayColors? ReadColors(ComposerTarget target)
    {
        Rect gap = target.Gap;
        Point[] samples = [new(gap.Left + 1, gap.Top + 1), new(gap.Right - 2, gap.Bottom - 2),
            new(gap.Left + gap.Width / 2, gap.Top + 1)];
        foreach (Point point in samples)
        {
            nint window = Native.RootAt(point);
            // The unpainted hit layer can cover the entire gap at narrow widths. Its top and
            // bottom padding are transparent, so the screen still shows the Composer there.
            bool transparentEdge = window != 0 && (window == _hit?.Handle || window == _visual?.Handle) &&
                Math.Abs(point.Y - (_stripBounds.Y + _stripBounds.Height / 2.0)) > 9 * target.Window.Dpi / 96.0;
            if ((window != target.Window.Handle && !transparentEdge) || Native.ReadScreenColor(point) is not uint color)
                continue;
            double luma = 0.2126 * (color & 255) + 0.7152 * ((color >> 8) & 255) + 0.0722 * ((color >> 16) & 255);
            return luma < 128 ? OverlayColors.Dark : OverlayColors.Light;
        }
        return null;
    }

    private void ClosePanel()
    {
        if (_panel is null) return;
        StopOutsideClickObserver();
        DisposeSurface(ref _panel);
        Drawing?.SetExpanded(false);
    }

    private nint ObserveOutsideClick(int code, nint message, nint data)
    {
        if (code == 0 && (int)message is 0x0201 or 0x0204 or 0x0207 or 0x020B && _panel is { } panel)
        {
            // The native structure starts with POINT. No input is intercepted or retained.
            var point = Marshal.PtrToStructure<Native.Pixel>(data);
            if (!Contains(_stripBounds, point) && !Contains(_panelBounds, point))
                panel.Dispatcher.BeginInvoke(() =>
                {
                    if (_panel != panel) return;
                    try
                    {
                        ClosePanel();
                    }
                    catch (Exception error) when (IsSurfaceError(error))
                    {
                        RecoverInteraction("PopupUnavailable");
                    }
                });
        }
        return Native.CallNextHookEx(0, code, message, data);
    }

    private void StartOutsideClickObserver()
    {
        _mouseCallback ??= ObserveOutsideClick;
        _mouseHook = Native.ObserveMouse(_mouseCallback);
    }

    private void StopOutsideClickObserver()
    {
        if (_mouseHook == 0) return;
        Native.UnhookWindowsHookEx(_mouseHook);
        _mouseHook = 0;
    }

    private void ResetHover()
    {
        DisposeSurface(ref _tip);
        _hoverText = null;
        if (_hoveredField >= 0)
        {
            _hoveredField = -1;
            Drawing?.Highlight(-1);
        }
    }

    private static HwndSource Surface(string name, nint owner, bool hitOnly = false, bool passThrough = false,
        HwndSourceHook? hook = null, Int32Rect? initialBounds = null)
    {
        var parameters = new HwndSourceParameters(name)
        {
            ParentWindow = owner, WindowStyle = Native.Popup,
            ExtendedWindowStyle = Native.NoActivate | Native.ToolWindow | (hitOnly ? Native.NoRedirectionBitmap : 0) |
                (passThrough ? Native.TransparentInput : 0),
            UsesPerPixelOpacity = !hitOnly, HwndSourceHook = hook ?? NoActivate
        };
        if (initialBounds is { } bounds)
        {
            parameters.SetPosition(bounds.X, bounds.Y);
            parameters.SetSize(bounds.Width, bounds.Height);
        }
        var source = new HwndSource(parameters);
        // Placement is the sole owner of the native bounds. WPF may resize an
        // automatically sized HWND when a drawing changes by even one pixel.
        source.SizeToContent = SizeToContent.Manual;
        if (!hitOnly) source.CompositionTarget.BackgroundColor = Colors.Transparent;
        return source;
    }

    private static nint NoActivate(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != Native.MouseActivate) return 0;
        handled = true;
        return Native.MaNoActivate;
    }

    private static void DisposeSurface(ref HwndSource? surface)
    {
        HwndSource? retiring = surface;
        surface = null;
        if (retiring is null || retiring.IsDisposed) return;
        nint handle = retiring.Handle;
        try { retiring.Dispose(); }
        catch (Exception error) when (IsSurfaceError(error))
        {
            if (HwndSource.FromHwnd(handle) == retiring) Native.ShowWindow(handle, 0);
        }
    }
}
