using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Condition = System.Windows.Automation.Condition;

namespace CodexSignal.Windows;

internal sealed record WindowStamp(nint Handle, uint ProcessId, Rect Client, uint Dpi)
{
    internal static WindowStamp? Foreground() => ForWindow(Native.GetForegroundWindow());

    internal static WindowStamp? ForWindow(nint hwnd)
    {
        if (hwnd == 0 || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd) ||
            Native.GetAncestor(hwnd, 2) != hwnd || Native.GetWindow(hwnd, 4) != 0 ||
            DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0 ||
            !Native.TryGetClientBounds(hwnd, out Rect client) || !IntersectsScreen(client)) return null;
        uint dpi = Native.GetDpiForWindow(hwnd);
        Native.GetWindowThreadProcessId(hwnd, out uint processId);
        return dpi > 0 && processId > 0 ? new(hwnd, processId, client, dpi) : null;
    }

    internal bool IsCurrent() => this == ForWindow(Handle);

    internal static bool IntersectsScreen(Rect rect)
    {
        if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) return false;
        var bounds = new ScreenRect((int)Math.Floor(rect.Left), (int)Math.Floor(rect.Top),
            (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
        return MonitorFromRect(in bounds, 0) != 0;
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(in ScreenRect rect, uint flags);
}

internal sealed record ComposerTarget(WindowStamp Window, Rect Gap, double ComposerTop, string Model,
    string? WindowTitle, bool IsBlankComposer, bool EditorFocused,
    AutomationElement? Document, AutomationElement Composer, ComposerAnchor Permission, ComposerAnchor ModelPicker)
{
    internal bool CanOpenNearStrip { get; init; }
    internal long SampledAt { get; } = Environment.TickCount64;
    internal bool InteractionVerified { get; init; } = true;
    internal bool GapExposed { get; init; } = true;
    internal IReadOnlyList<Rect> Obstructions { get; init; } = [];
    internal IReadOnlyList<Rect> PointerObstructions { get; init; } = [];
    internal Rect? VerifiedFootprint { get; init; }

    internal bool CanPaint(Int32Rect bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return false;
        var strip = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        return Gap.Contains(strip) && (VerifiedFootprint is not { } limit || limit.Contains(strip)) &&
            !Obstructions.Any(block => Overlaps(block, strip));
    }

    internal bool CanInteract(Int32Rect bounds) =>
        InteractionVerified && CanPaint(bounds) &&
        !PointerObstructions.Any(block => Overlaps(block, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height)));

    internal static bool Overlaps(Rect a, Rect b) => !a.IsEmpty && a.Width > 0 && a.Height > 0 &&
        !b.IsEmpty && b.Width > 0 && b.Height > 0 && a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
}

internal readonly record struct ComposerProbe(ComposerTarget? Target, string? Reason, bool Incomplete = false);
internal sealed record WindowSelectionScope(bool Verified, int ChatGptWindows, IReadOnlyList<string> OtherWorkTitles)
{
    internal static readonly WindowSelectionScope Unknown = new(false, 0, []);
    internal ComposerTarget? Sample { get; init; }
    internal Func<bool>? RecheckPeers { get; init; }
}
internal enum PeerRole { Unresolved, ChatGpt, RequiresWorkComposer }
internal sealed record ComposerAnchor(AutomationElement Element, Rect Bounds)
{
    internal bool HasMoved()
    {
        var live = Element.Current;
        return live.IsOffscreen || live.BoundingRectangle != Bounds;
    }
}

// Based on the measured control relationships in the project's ComposerGeometry probe.
internal static partial class ComposerLocator
{
    // Host accessibility names are independent of the language selected for CodexSignal.
    private static readonly string[] PermissionLabels = ["更改权限", "變更權限", "権限を変更", "Change permissions"];
    private static readonly string[] ChatGptLabels = ["切换模式，当前模式：ChatGPT",
        "切換模式，目前模式：ChatGPT", "モード切り替え、現在のモード: ChatGPT",
        "Switch mode, current mode: ChatGPT", "Switch modes, current mode: ChatGPT"];
    private static readonly string[] WorkLabels = ["切换模式，当前模式：Work", "切换模式，当前模式：工作",
        "切換模式，目前模式：Work", "切換模式，目前模式：工作", "モード切り替え、現在のモード: Work",
        "Switch mode, current mode: Work", "Switch modes, current mode: Work"];
    private static readonly Condition PeerMode = new OrCondition(ButtonLabels(ChatGptLabels), ButtonLabels(WorkLabels));
    private static readonly Condition PermissionControl = ButtonLabels(PermissionLabels);
    private static readonly string[] ConsumerModelLabels = ["选择 ChatGPT 模型", "選取 ChatGPT 模型",
        "ChatGPT モデルを選択", "Select ChatGPT model", "Choose ChatGPT model"];
    private static readonly Condition ConsumerModelControl = ButtonLabels(ConsumerModelLabels);
    private static readonly Condition WebDocument = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
        new PropertyCondition(AutomationElement.AutomationIdProperty, "RootWebArea"));
    private static readonly Condition PeerMarkers = new OrCondition(WebDocument, PeerMode, PermissionControl);
    private static readonly Condition PeerControls = new OrCondition(PeerMarkers, ConsumerModelControl);
    private static readonly Condition Editor = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
    private static readonly TreeWalker NativeAncestor = new(new NotCondition(new PropertyCondition(AutomationElement.NativeWindowHandleProperty, 0)));
    private static readonly ControlType[] ObstructingTypes =
    [
        ControlType.Button, ControlType.ComboBox, ControlType.Edit, ControlType.Hyperlink, ControlType.CheckBox,
        ControlType.Menu, ControlType.MenuItem, ControlType.ToolTip, ControlType.RadioButton, ControlType.Slider, ControlType.TabItem
    ];
    private static readonly Condition GeometryElements = new AndCondition(
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new OrCondition(ObstructingTypes.Concat([ControlType.Image, ControlType.Text, ControlType.Document])
            .Select(type => (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, type)).ToArray()));
    private static readonly Condition Button = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
    private static readonly ControlType[] NearObstructingTypes = ObstructingTypes.Concat(
        [ControlType.Image, ControlType.List, ControlType.ListItem, ControlType.TreeItem, ControlType.DataItem, ControlType.ToolBar]).ToArray();
    private static readonly Condition NearComposerObjects = new OrCondition(NearObstructingTypes
        .Select(type => (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, type))
        .Append(new PropertyCondition(AutomationElement.IsKeyboardFocusableProperty, true)).ToArray());

    internal static ComposerProbe Read(WindowStamp stamp)
    {
        string stage = "Window";
        for (int attempt = 0; ; attempt++)
        {
            try { return ReadCore(stamp, ref stage); }
            catch (Exception error) when (IsProviderError(error))
            {
                // Chromium can replace a UIA node while the window and composer stay in place.
                // A fresh pass must independently verify all geometry and occlusion again.
                if (attempt == 0 && IsUnavailable(error) && stamp.IsCurrent()) continue;
                return new ComposerProbe(null, $"ProviderError stage={stage} type={error.GetType().Name} hresult={error.HResult:X8}",
                    Incomplete: stage != "Window");
            }
        }
    }

    private static ComposerProbe ReadCore(WindowStamp stamp, ref string stage)
    {
        static ComposerProbe Reject(string reason, bool incomplete = false) => new(null, reason, incomplete);

        stage = "Window";
        if (!stamp.IsCurrent()) return Reject("WindowStampChanged");
        if (!IsChromiumWindow(stamp.Handle)) return Reject("WindowClass");
        using var process = Process.GetProcessById((int)stamp.ProcessId);
        if (!PackagePath().IsMatch(process.MainModule?.FileName ?? "")) return Reject("ProcessImage");

        // The desktop mode control can report ChatGPT in a window still rendering a Codex composer.
        // Scope the permission, model and editor to one actual composer instead.
        stage = "WindowProvider";
        var root = AutomationElement.FromHandle(stamp.Handle);
        stage = "GeometryTree";
        var visible = ReadVisibleElements(root, stamp.Client);
        stage = "ComposerAnchors";
        double scale = stamp.Dpi / 96.0;
        var anchors = FindComposer(visible, scale, out string anchorVeto, out bool competingComposers);
        if (anchors is null)
        {
            if (!competingComposers && IsChatOnlyView(root, visible) && stamp.IsCurrent()) return Reject("ChatOnlyView");
            return Reject(anchorVeto, incomplete: !competingComposers);
        }
        Rect editor = anchors.Editor.Cached.BoundingRectangle;

        stage = "ObstructionCheck";
        Rect left = anchors.Permission.Bounds;
        Rect right = anchors.ModelPicker.Bounds;
        double top = Math.Max(left.Top, right.Top);
        double bottom = Math.Min(left.Bottom, right.Bottom);
        double padding = Math.Ceiling(6 * scale);
        if (right.Left - left.Right <= 2 * padding || bottom <= top) return Reject("GapTooSmall");
        var gap = new Rect(left.Right + padding, top, right.Left - left.Right - 2 * padding, bottom - top);
        if (!stamp.Client.Contains(gap) || !WindowStamp.IntersectsScreen(gap)) return Reject("GapOutsideClientOrScreen");
        stage = "PointHitTest";
        var clearance = ReadClearance(stamp, root.Current.ProcessId, anchors.Composer, visible, editor, gap, gap);

        stage = "ComposerPlacement";
        var (document, title, blank) = ReadChatView(visible, editor);
        double composerTop = editor.Top;
        Rect composerBounds = Rect.Empty;
        try
        {
            composerBounds = anchors.Composer.Current.BoundingRectangle;
            double outerTop = composerBounds.Top;
            if (double.IsFinite(outerTop) && outerTop >= stamp.Client.Top) composerTop = Math.Min(composerTop, outerTop);
        }
        catch (Exception error) when (IsUnavailable(error)) { }
        double nearBottom = Math.Ceiling(gap.Top) - PopupPlacement.ClearancePixels(scale);
        bool canOpenNear = clearance.Interactive && CanOpenNearStrip(root, anchors, visible, composerBounds, editor, gap, composerTop, nearBottom);
        return stamp.IsCurrent()
            ? new ComposerProbe(new ComposerTarget(stamp, gap, composerTop, anchors.Model, title, blank,
                anchors.Editor.Cached.HasKeyboardFocus, document, anchors.Composer, anchors.Permission, anchors.ModelPicker)
                { CanOpenNearStrip = canOpenNear, InteractionVerified = clearance.Interactive && Native.GetForegroundWindow() == stamp.Handle,
                  Obstructions = clearance.InHost, PointerObstructions = clearance.NativeCovers, GapExposed = clearance.Exposed }, null)
            : Reject("WindowStampChanged");
    }

    private sealed record Clearance(List<Rect> InHost, List<Rect> NativeCovers, bool Interactive, bool Exposed);

    private static AutomationElement[] ReadVisibleElements(AutomationElement root, Rect client)
    {
        var cache = new CacheRequest { TreeFilter = Condition.TrueCondition };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.HasKeyboardFocusProperty);
        cache.Add(AutomationElement.ProcessIdProperty);
        AutomationElementCollection elements;
        using (cache.Activate()) elements = root.FindAll(TreeScope.Descendants, GeometryElements);
        return elements.Cast<AutomationElement>().Where(element => element.Cached.ProcessId != Environment.ProcessId &&
            !element.Cached.IsOffscreen && client.IntersectsWith(element.Cached.BoundingRectangle)).ToArray();
    }

    private static Clearance ReadClearance(WindowStamp stamp, int rootProcess, AutomationElement composer,
        AutomationElement[] visible, Rect editor, Rect gap, Rect samples)
    {
        var inHost = new List<Rect>();
        var covers = new List<Rect>();
        bool interactive = Native.GetForegroundWindow() == stamp.Handle;
        foreach (var element in visible)
        {
            var type = element.Cached.ControlType;
            Rect bounds = element.Cached.BoundingRectangle;
            // A Menu is an open menu surface. MenuItem also describes permanently mounted
            // commands in the host's title bar. Native owned popups are checked by the surface.
            if (type == ControlType.Menu && ComposerTarget.Overlaps(bounds, stamp.Client))
                interactive = false;
            if (!ComposerTarget.Overlaps(bounds, gap)) continue;
            if (ObstructingTypes.Contains(type) ||
                (type == ControlType.Text && composer.Equals(TreeWalker.RawViewWalker.GetParent(element))) ||
                (type == ControlType.Image && bounds.Width <= 100 * stamp.Dpi / 96.0 && InComposerRow(bounds, editor, stamp.Dpi / 96.0)))
                RecordObstacle(element, bounds);
        }

        bool exposed = false;
        foreach (double fraction in new[] { 0.1, 0.5, 0.9 })
        {
            var point = new Point(samples.Left + fraction * samples.Width, samples.Top + samples.Height / 2);
            nint hwnd = Native.RootAt(point);
            Native.GetWindowThreadProcessId(hwnd, out uint owner);
            if (owner == Environment.ProcessId && Native.GetWindow(hwnd, 4) == stamp.Handle) { exposed = true; continue; }
            if (hwnd != stamp.Handle)
            {
                // External HWNDs (including an Electron-owned popup) clip the visual natively.
                // A shadow in the permission/model margin cannot invalidate the composer anchors.
                if (hwnd != 0 && Native.TryGetClientBounds(hwnd, out var bounds)) covers.Add(bounds);
                else interactive = false;
                continue;
            }
            exposed = true;
            var hit = AutomationElement.FromPoint(point);
            var view = hit.Current;
            if (view.ProcessId == Environment.ProcessId) continue;
            if (view.ProcessId != rootProcess) interactive = false;
            if (view.ControlType != ControlType.Group && view.ControlType != ControlType.Pane && view.ControlType != ControlType.Document)
            {
                if (view.BoundingRectangle.Contains(point)) RecordObstacle(hit, view.BoundingRectangle);
                else interactive = false;
            }
        }
        return new(inHost, covers, interactive, exposed);

        void RecordObstacle(AutomationElement element, Rect bounds)
        {
            // Chrome exposes native popup descendants in the main window's UIA tree. A nonzero
            // native ancestor identifies an independent z-ordered surface even for virtual children.
            var native = NativeAncestor.Normalize(element);
            nint hwnd = native?.Current.NativeWindowHandle ?? 0;
            nint nativeRoot = hwnd == 0 ? 0 : Native.GetAncestor(hwnd, 2);
            var sink = nativeRoot != 0 && nativeRoot != stamp.Handle ? covers : inHost;
            if (!sink.Contains(bounds)) sink.Add(bounds);
        }
    }

    private static bool CanOpenNearStrip(AutomationElement root, ComposerAnchors anchors, AutomationElement[] visible,
        Rect composer, Rect editorBounds, Rect gap, double composerTop, double nearBottom)
    {
        if (composer.IsEmpty || !composer.Contains(editorBounds) || composerTop >= nearBottom ||
            composer.Left > gap.Left || composer.Right < gap.Right) return false;
        var editor = anchors.Editor;
        try
        {
            var current = editor.Current;
            if (current.IsOffscreen || current.BoundingRectangle != editorBounds ||
                !editor.TryGetCurrentPattern(TextPattern.Pattern, out object pattern) || pattern is not TextPattern text)
                return false;
            // Comparing endpoints checks for zero content without retrieving the draft.
            if (!HasZeroLength(text)) return false;

            var band = new Rect(composer.Left, composerTop, composer.Width, nearBottom - composerTop);
            if (visible.Any(element => NearObstructingTypes.Contains(element.Cached.ControlType) &&
                OverlapsBand(element.Cached.BoundingRectangle, band) && !editor.Equals(element))) return false;

            // Include focusable custom attachment and suggestion controls in the verified composer subtree.
            var cache = new CacheRequest { TreeFilter = Condition.TrueCondition };
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            AutomationElementCollection descendants;
            using (cache.Activate()) descendants = anchors.Composer.FindAll(TreeScope.Descendants, NearComposerObjects);
            if (descendants.Cast<AutomationElement>().Any(element => !element.Cached.IsOffscreen &&
                OverlapsBand(element.Cached.BoundingRectangle, band) && !editor.Equals(element))) return false;

            var focused = AutomationElement.FocusedElement;
            return focused is not null && HasIdleEditorInput(root, editor, focused) && HasZeroLength(text) &&
                focused.Equals(AutomationElement.FocusedElement);
        }
        catch (Exception error) when (IsProviderError(error))
        {
            return false;
        }
    }

    private static bool HasZeroLength(TextPattern text)
    {
        var range = text.DocumentRange;
        return range.CompareEndpoints(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End) == 0;
    }

    private static bool HasIdleEditorInput(AutomationElement root, AutomationElement editor, AutomationElement focused)
    {
        if (editor.Equals(focused))
            return editor.Current.HasKeyboardFocus && ComposerTextEdit.FocusedEditorHasNoComposition(editor.GetRuntimeId());
        if (editor.Current.HasKeyboardFocus || !focused.Current.HasKeyboardFocus || focused.Current.IsOffscreen) return false;

        // Require a positively identified focus outside the editor's subtree, within this exact window.
        AutomationElement? element = focused;
        for (int depth = 0; element is not null && depth < 32; depth++)
        {
            if (editor.Equals(element)) return false;
            if (root.Equals(element)) return true;
            element = TreeWalker.RawViewWalker.GetParent(element);
        }
        return false;
    }

    private static bool OverlapsBand(Rect bounds, Rect band) => !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0 &&
        bounds.Left < band.Right && bounds.Right > band.Left && bounds.Top < band.Bottom && bounds.Bottom > band.Top;

    internal static ComposerProbe TryRevalidatePlacement(ComposerTarget previous, Int32Rect? previouslyPainted = null)
    {
        var stamp = previous.Window;
        if (!stamp.IsCurrent()) return new(null, "WindowStampChanged");
        try
        {
            var composer = previous.Composer;
            var document = new TreeWalker(WebDocument).Normalize(composer);
            if (document is null || previous.Document is null) return new(null, "LocalDocumentUnavailable", true);
            if (!document.Equals(previous.Document) || document.Current.IsOffscreen || composer.Current.IsOffscreen)
                return new(null, "LocalComposerDetached");
            var ancestor = new TreeWalker(new PropertyCondition(AutomationElement.NativeWindowHandleProperty,
                unchecked((int)(long)stamp.Handle))).Normalize(document);
            if (ancestor is null || ancestor.Current.NativeWindowHandle != unchecked((int)(long)stamp.Handle))
                return new(null, "LocalWindowMismatch");
            if (previous.Permission.HasMoved() || previous.ModelPicker.HasMoved()) return new(null, "LocalAnchorsMoved");

            var local = ReadVisibleElements(composer, stamp.Client);
            var anchors = FindComposer(local, stamp.Dpi / 96.0, out var veto, out bool competing);
            if (anchors is null) return new(null, veto, Incomplete: !competing);
            if (!anchors.Composer.Equals(composer) || !anchors.Permission.Element.Equals(previous.Permission.Element) ||
                !anchors.ModelPicker.Element.Equals(previous.ModelPicker.Element) ||
                anchors.Permission.Bounds != previous.Permission.Bounds || anchors.ModelPicker.Bounds != previous.ModelPicker.Bounds)
                return new(null, "LocalAnchorsChanged");
            Rect editor = anchors.Editor.Cached.BoundingRectangle;
            Rect body = composer.Current.BoundingRectangle;
            if (!body.Contains(previous.Gap) || !body.Contains(editor) || !document.Current.BoundingRectangle.Contains(body))
                return new(null, "LocalComposerBoundsChanged");

            Rect sample = previouslyPainted is { Width: > 0, Height: > 0 } footprint
                ? new Rect(footprint.X, footprint.Y, footprint.Width, footprint.Height) : previous.VerifiedFootprint ?? previous.Gap;
            if (!previous.Gap.Contains(sample)) return new(null, "LocalFootprintChanged");
            if (previous.VerifiedFootprint is { } earlier && !earlier.Contains(sample))
                return new(null, "LocalFootprintNeedsFullScan", true);
            var clearance = ReadClearance(stamp, AutomationElement.FromHandle(stamp.Handle).Current.ProcessId, composer, local,
                editor, previous.Gap, sample);
            if (!stamp.IsCurrent() || previous.Permission.HasMoved() || previous.ModelPicker.HasMoved())
                return new(null, "LocalAnchorsMoved");
            // Local proof can add obstructions but cannot disprove a prior portal/obstacle outside
            // the composer subtree. The next full pass can independently clear those exclusions.
            return new(previous with
            {
                WindowTitle = document.Current.Name, IsBlankComposer = false, Document = document,
                ComposerTop = Math.Min(editor.Top, body.Top), Model = anchors.Model,
                EditorFocused = anchors.Editor.Cached.HasKeyboardFocus, CanOpenNearStrip = false,
                InteractionVerified = false, GapExposed = clearance.Exposed, VerifiedFootprint = sample,
                Obstructions = previous.Obstructions.Concat(clearance.InHost).Distinct().ToArray(),
                PointerObstructions = clearance.NativeCovers
            }, null);
        }
        catch (Exception error) when (IsProviderError(error))
        {
            return new(null, $"LocalProviderUnavailable type={error.GetType().Name}", true);
        }
    }

    internal static bool StillMatchesDiscovery(ComposerTarget target)
    {
        try { return StillShowsChat(target) && !target.Permission.HasMoved() && !target.ModelPicker.HasMoved(); }
        catch (Exception error) when (IsProviderError(error)) { return false; }
    }

    internal static WindowSelectionScope ReadSelectionScope(ComposerTarget target, WindowSelectionScope? previous = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!target.Window.IsCurrent()) return WindowSelectionScope.Unknown;
            if (previous is { Verified: true, RecheckPeers: { } recheck } && ReferenceEquals(previous.Sample, target))
            {
                try { if (recheck() && target.Window.IsCurrent()) return previous; }
                catch (Exception error) when (IsProviderError(error)) { /* Reacquire replaced elements below. */ }
            }
            var scope = ReadPeerScope(target.Window, cancellationToken);
            return scope.Verified && target.Window.IsCurrent() ? scope with { Sample = target } : WindowSelectionScope.Unknown;
        }
        catch (Exception error) when (IsProviderError(error))
        {
            return WindowSelectionScope.Unknown;
        }
    }

    internal static bool StillShowsSelectionScope(ComposerTarget target, WindowSelectionScope scope)
    {
        try { return scope.Verified && scope.RecheckPeers?.Invoke() == true && StillShowsChat(target); }
        catch (Exception error) when (IsProviderError(error)) { return false; }
    }

    internal static bool StillShowsChat(ComposerTarget target)
    {
        try
        {
            if (target.WindowTitle is null || target.Document is not { } document || !target.Window.IsCurrent())
                return false;
            // Match the live document's native ancestor, even when another window of the
            // same Desktop process is active or both documents happen to share a title.
            if (!BelongsTo(document, target.Window.Handle)) return false;
            var view = document.Current;
            return !view.IsOffscreen && view.Name == target.WindowTitle;
        }
        catch (Exception error) when (error is ElementNotAvailableException or ArgumentException or InvalidOperationException or COMException)
        {
            return false;
        }
    }

    private static bool BelongsTo(AutomationElement document, nint window)
    {
        var ancestor = new TreeWalker(new PropertyCondition(AutomationElement.NativeWindowHandleProperty,
            unchecked((int)(long)window))).Normalize(document);
        return ancestor?.Current.NativeWindowHandle == unchecked((int)(long)window);
    }

    private static ComposerAnchors? FindComposer(AutomationElement[] visible, double scale, out string veto, out bool competingComposers)
    {
        var editors = visible.Where(element => element.Cached.ControlType == ControlType.Edit &&
            HasClass(element, "ProseMirror", StringComparer.OrdinalIgnoreCase));
        var row = new CacheRequest { TreeFilter = Condition.TrueCondition };
        row.Add(AutomationElement.NameProperty);
        row.Add(AutomationElement.ClassNameProperty);
        row.Add(AutomationElement.BoundingRectangleProperty);
        row.Add(AutomationElement.ProcessIdProperty);
        row.Add(AutomationElement.IsOffscreenProperty);
        var walker = TreeWalker.RawViewWalker;
        veto = "ComposerEditorMissing";
        competingComposers = false;
        ComposerAnchors? result = null;
        foreach (var editor in editors)
        {
            var composer = walker.GetParent(editor);
            if (composer is null)
            {
                veto = "ComposerParentMissing";
                continue;
            }

            Rect editorBounds = editor.Cached.BoundingRectangle;
            AutomationElementCollection candidates;
            using (row.Activate()) candidates = composer.FindAll(TreeScope.Children, Button);
            var buttons = candidates.Cast<AutomationElement>().Where(button => !button.Cached.IsOffscreen &&
                    button.Cached.ProcessId != Environment.ProcessId && HasClass(button, "h-token-button-composer") &&
                    InComposerRow(button.Cached.BoundingRectangle, editorBounds, scale))
                .Select(button => (Anchor: new ComposerAnchor(button, button.Cached.BoundingRectangle),
                    Name: button.Cached.Name)).ToArray();
            var permission = buttons.Where(button => PermissionLabels.Contains(button.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
            var model = buttons.Where(button => ModelName().IsMatch(button.Name)).ToArray();
            if (permission.Length != 1 || model.Length != 1)
            {
                veto = $"ComposerButtonsUnresolved permission={permission.Length} model={model.Length}";
                continue;
            }
            if (result is not null)
            {
                veto = "MultipleComposerMatches";
                competingComposers = true;
                return null;
            }

            result = new ComposerAnchors(composer, editor, permission[0].Anchor, model[0].Anchor, model[0].Name);
        }
        return result;
    }

    private static (AutomationElement? Document, string? Title, bool Blank) ReadChatView(
        AutomationElement[] visible, Rect editor)
    {
        try
        {
            var documents = visible.Where(element => element.Cached.ControlType == ControlType.Document &&
                element.Cached.BoundingRectangle.Contains(editor) && element.Current.AutomationId == "RootWebArea").Take(2).ToArray();
            if (documents.Length != 1) return (null, null, false);

            AutomationElement document = documents[0];
            string title = document.Current.Name;
            bool blank = (title is "ChatGPT" or "Codex") &&
                !visible.Any(element => element.Cached.ControlType == ControlType.Button && HasClass(element, "conversation-header-control"));
            return (document, title, blank);
        }
        catch (Exception error) when (IsProviderError(error))
        {
            return (null, null, false);
        }
    }

    private static bool IsChatOnlyView(AutomationElement root, AutomationElement[] visible)
    {
        // A mode label can still read ChatGPT during a Work conversation. Wait until the
        // consumer's own model picker mounts alongside its editor before relinquishing a followed HWND.
        foreach (var editor in visible.Where(element => element.Cached.ControlType == ControlType.Edit &&
                     HasClass(element, "ProseMirror", StringComparer.OrdinalIgnoreCase)))
        {
            var parent = TreeWalker.RawViewWalker.GetParent(editor);
            var picker = parent?.FindFirst(TreeScope.Children, ConsumerModelControl);
            if (picker is null || picker.Current.IsOffscreen) continue;
            var markers = ReadPeerMarkers(root);
            var docs = markers.Where(element => element.Cached.ControlType == ControlType.Document).ToArray();
            var buttons = markers.Where(element => element.Cached.ControlType == ControlType.Button);
            return ClassifyPeer(docs.Length, buttons.Select(button => button.Cached.Name).ToArray()) == PeerRole.ChatGpt &&
                docs[0].Current.BoundingRectangle.Contains(editor.Cached.BoundingRectangle);
        }
        return false;
    }

    private static HashSet<nint>? FindPeers(WindowStamp stamp)
    {
        var peers = new HashSet<nint>();
        return Native.EnumWindows((hwnd, _) =>
            {
                if (hwnd == stamp.Handle || !Native.IsWindowVisible(hwnd) || Native.GetWindow(hwnd, 4) != 0) return true;
                Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == stamp.ProcessId && IsChromiumWindow(hwnd)) peers.Add(hwnd);
                return true;
            }, 0) ? peers : null;
    }

    internal static WindowSelectionScope ReadPeerScope(WindowStamp stamp, CancellationToken cancellationToken = default)
    {
        var windows = FindPeers(stamp);
        if (windows is null) return WindowSelectionScope.Unknown;
        int chatWindows = 0;
        var titles = new List<string>();
        var views = new List<PeerView>();
        var transients = new List<(nint Window, AutomationElement Root)>();
        foreach (nint hwnd in windows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = AutomationElement.FromHandle(hwnd);
            bool named = Native.GetWindowTextLength(hwnd) != 0;
            var markers = ReadPeerMarkers(root, PeerControls);
            if (named && markers.Length == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A background renderer may initially expose only the native shell.
                var cache = new CacheRequest { TreeFilter = Condition.TrueCondition };
                cache.Add(AutomationElement.ControlTypeProperty);
                using (cache.Activate()) _ = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                cancellationToken.ThrowIfCancellationRequested();
                markers = ReadPeerMarkers(root, PeerControls);
            }
            if (!named && markers.Length == 0)
            {
                transients.Add((hwnd, root));
                continue;
            }
            var documents = markers.Where(element => element.Cached.ControlType == ControlType.Document).ToArray();
            var buttons = markers.Where(element => element.Cached.ControlType == ControlType.Button &&
                !ConsumerModelLabels.Contains(element.Cached.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
            var role = ClassifyPeer(documents.Length, buttons.Select(button => button.Cached.Name).ToArray());
            if (role == PeerRole.Unresolved) return WindowSelectionScope.Unknown;
            var document = documents[0];
            string title = document.Cached.Name;
            if (role == PeerRole.ChatGpt)
            {
                chatWindows++;
                var picker = markers.FirstOrDefault(element => element.Cached.ControlType == ControlType.Button &&
                    ConsumerModelLabels.Contains(element.Cached.Name, StringComparer.OrdinalIgnoreCase));
                views.Add(new(hwnd, root, document, title, buttons[0], picker, null));
                continue;
            }

            // The mode button also says ChatGPT in Work windows on some builds.
            // Prove the peer's own editor, permission and model belong to one composer in this exact document.
            var permission = buttons.Single(button => PermissionLabels.Contains(button.Cached.Name, StringComparer.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(title) || title is "ChatGPT" or "Codex" ||
                ReadPeerComposer(document, permission, hwnd) is not { } composer || !permission.Equals(composer.Permission.Element) ||
                document.Current.Name != title)
                return WindowSelectionScope.Unknown;
            titles.Add(title);
            views.Add(new(hwnd, root, document, title, null, null, composer));
        }
        if (FindPeers(stamp) is not { } end || !windows.SetEquals(end)) return WindowSelectionScope.Unknown;
        return new(true, chatWindows, titles)
        {
            RecheckPeers = () => views.All(StillShowsPeer) && transients.All(peer =>
                Native.GetWindowTextLength(peer.Window) == 0 && peer.Root.FindFirst(TreeScope.Descendants, PeerMarkers) is null) &&
                FindPeers(stamp) is { } now && windows.SetEquals(now)
        };
    }

    internal static PeerRole ClassifyPeer(int documentCount, IReadOnlyList<string> markerButtons)
    {
        if (documentCount != 1) return PeerRole.Unresolved;
        int permissions = markerButtons.Count(name => PermissionLabels.Contains(name, StringComparer.OrdinalIgnoreCase));
        if (permissions == 1 && markerButtons.Count <= 2) return PeerRole.RequiresWorkComposer;
        return permissions == 0 && markerButtons.Count == 1 && ChatGptLabels.Contains(markerButtons[0], StringComparer.OrdinalIgnoreCase)
            ? PeerRole.ChatGpt : PeerRole.Unresolved;
    }

    private sealed record PeerView(nint Window, AutomationElement Root, AutomationElement Document, string Title,
        AutomationElement? ChatMode, AutomationElement? ConsumerPicker, ComposerAnchors? Work);

    private static bool StillShowsPeer(PeerView peer)
    {
        if (peer.Document.Current.Name != peer.Title || !BelongsTo(peer.Document, peer.Window)) return false;
        if (peer.Work is { } work)
            return !work.Editor.Current.IsOffscreen && !work.Permission.Element.Current.IsOffscreen &&
                PermissionLabels.Contains(work.Permission.Element.Current.Name, StringComparer.OrdinalIgnoreCase) &&
                !work.ModelPicker.Element.Current.IsOffscreen && ModelName().IsMatch(work.ModelPicker.Element.Current.Name);
        // Mode alone can remain ChatGPT on a Work surface. Check its actual consumer
        // picker while mounted. Older renderers need the full permission search.
        if (peer.ChatMode is not { } mode || !ChatGptLabels.Contains(mode.Current.Name, StringComparer.OrdinalIgnoreCase))
            return false;
        if (peer.ConsumerPicker is { } picker && !picker.Current.IsOffscreen &&
            ConsumerModelLabels.Contains(picker.Current.Name, StringComparer.OrdinalIgnoreCase) &&
            TreeWalker.RawViewWalker.GetParent(picker) is { } composer &&
            new TreeWalker(WebDocument).Normalize(composer)?.Equals(peer.Document) == true)
            return composer.FindFirst(TreeScope.Children, PermissionControl) is null;
        return peer.Root.FindFirst(TreeScope.Descendants, PermissionControl) is null;
    }

    private static AutomationElement[] ReadPeerMarkers(AutomationElement root, Condition? controls = null)
    {
        var cache = new CacheRequest { TreeFilter = Condition.TrueCondition };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.NameProperty);
        using (cache.Activate()) return root.FindAll(TreeScope.Descendants, controls ?? PeerMarkers).Cast<AutomationElement>().ToArray();
    }

    private static ComposerAnchors? ReadPeerComposer(AutomationElement document, AutomationElement permission, nint hwnd)
    {
        // The full inventory found exactly one permission control. FindComposer requires
        // that control and the editor to share a parent, so no other subtree qualifies.
        var composer = TreeWalker.RawViewWalker.GetParent(permission);
        if (composer is null || new TreeWalker(WebDocument).Normalize(composer)?.Equals(document) != true) return null;
        var cache = new CacheRequest { TreeFilter = Condition.TrueCondition };
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        AutomationElementCollection editors;
        using (cache.Activate()) editors = composer.FindAll(TreeScope.Children, Editor);
        var visible = editors.Cast<AutomationElement>().Where(element => !element.Cached.IsOffscreen).ToArray();
        return FindComposer(visible, Native.GetDpiForWindow(hwnd) / 96.0, out _, out _);
    }

    internal static bool IsChromiumWindow(nint hwnd)
    {
        var className = new StringBuilder(64);
        return Native.GetClassName(hwnd, className, className.Capacity) != 0 &&
            className.ToString() == "Chrome_WidgetWin_1";
    }

    private static Condition ButtonLabels(string[] labels) => new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new OrCondition(labels.Select(label => new PropertyCondition(AutomationElement.NameProperty, label,
            PropertyConditionFlags.IgnoreCase)).Cast<Condition>().ToArray()));

    private static bool InComposerRow(Rect button, Rect editor, double scale) =>
        button.Right > editor.Left && button.Left < editor.Right &&
        button.Top >= editor.Bottom - scale && button.Top - editor.Bottom <= 40 * scale;

    private static bool HasClass(AutomationElement element, string token, StringComparer? comparer = null) =>
        element.Cached.ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(token, comparer ?? StringComparer.Ordinal);

    private static bool IsProviderError(Exception error) =>
        error is ElementNotAvailableException or ArgumentException or InvalidOperationException or COMException or System.ComponentModel.Win32Exception;

    private static bool IsUnavailable(Exception error) => error is ElementNotAvailableException ||
        (error is COMException && error.HResult == unchecked((int)0x80040201)); // UIA_E_ELEMENTNOTAVAILABLE

    private sealed record ComposerAnchors(AutomationElement Composer, AutomationElement Editor, ComposerAnchor Permission,
        ComposerAnchor ModelPicker, string Model);

    [GeneratedRegex(@"\\WindowsApps\\OpenAI\.Codex_[^\\]+\\app\\(?:ChatGPT|Codex)\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PackagePath();

    [GeneratedRegex(@"^GPT-\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModelName();
}
