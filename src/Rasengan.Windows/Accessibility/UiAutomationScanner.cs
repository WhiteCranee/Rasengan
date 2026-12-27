using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Models;
using Rasengan.Core.Safety;
using Rasengan.Windows.Native;

namespace Rasengan.Windows.Accessibility;

/// <summary>
/// Deep cached Windows UI Automation scanner using native COM FindAll + CacheRequest
/// with anti-freeze timeout isolation (never hangs on frozen Electron/VS Code/Chrome trees),
/// live control Value/State/Focus extraction, duplicate-button sibling disambiguation,
/// visible alert extraction, elevated-window (UIPI) detection, Firefox ghost-menu filtering,
/// 4-tier button-first priority, full-tree target_text resolution, and tight magnetic snapping.
/// </summary>
public sealed class UiAutomationScanner : IUiAutomationScanner
{
    private const int DefaultScanTimeoutMs = 550;
    private static readonly uint CurrentPid = (uint)Environment.ProcessId;

    private static readonly System.Windows.Automation.Condition InteractiveCondition = new OrCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.SplitButton),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Slider),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Spinner),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Header));

    private static readonly CacheRequest ElementCacheRequest = CreateCacheRequest();

    private readonly object _cacheLock = new();
    private nint _cachedHwnd;
    private string _cachedTitle = string.Empty;
    private MonitorBounds? _cachedMonitor;
    private UiSnapshot? _cachedSnapshot;
    private List<RawUiCandidate> _cachedAllCandidates = [];
    private DateTimeOffset _cachedAtUtc = DateTimeOffset.MinValue;
    private int _activeTimedOutScans;

    public UiSnapshot ScanForegroundWindow(MonitorBounds monitor, int maxElements = 80, bool bypassCache = false)
    {
        nint hwnd = ResolveTargetWindowOnMonitor(monitor);
        if (hwnd == nint.Zero)
        {
            return UiSnapshot.Empty;
        }

        string title = ReadWindowTitle(hwnd);

        // Reuse very fresh UIA snapshot (<120ms) when same window + title + monitor is still active,
        // unless caller explicitly bypassed cache after a click/menu-opening action!
        if (!bypassCache)
        {
            lock (_cacheLock)
            {
                if (_cachedSnapshot is not null &&
                    _cachedHwnd == hwnd &&
                    _cachedMonitor == monitor &&
                    string.Equals(_cachedTitle, title, StringComparison.Ordinal) &&
                    (DateTimeOffset.UtcNow - _cachedAtUtc).TotalMilliseconds <= 120)
                {
                    return _cachedSnapshot;
                }
            }
        }

        (UiSnapshot snapshot, List<RawUiCandidate> allCandidates) = PerformFullScanWithTimeout(hwnd, title, monitor, maxElements, DefaultScanTimeoutMs);

        lock (_cacheLock)
        {
            _cachedHwnd = hwnd;
            _cachedTitle = title;
            _cachedMonitor = monitor;
            _cachedSnapshot = snapshot;
            _cachedAllCandidates = allCandidates;
            _cachedAtUtc = DateTimeOffset.UtcNow;
        }

        return snapshot;
    }

    public UiElementNode? FindElementByText(
        MonitorBounds monitor,
        string targetText,
        int? nearPhysicalX = null,
        int? nearPhysicalY = null)
    {
        if (string.IsNullOrWhiteSpace(targetText))
        {
            return null;
        }

        string needle = NormalizeLabel(targetText);
        if (needle.Length == 0)
        {
            return null;
        }

        List<RawUiCandidate> candidates = GetFreshOrLiveCandidates(monitor);
        if (candidates.Count == 0)
        {
            return null;
        }

        RawUiCandidate? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (RawUiCandidate c in candidates)
        {
            string hay = NormalizeLabel(c.FullName);
            string autoId = NormalizeLabel(c.AutomationId);

            double textScore = ScoreTextMatch(hay, autoId, needle);
            if (textScore <= 0)
            {
                continue;
            }

            // Interactive action controls (Button/MenuItem/Input/Tab/Link) beat passive list items
            double controlBonus = c.ControlType switch
            {
                "MenuItem" => 150,
                "Button" or "SplitButton" => 135,
                "Edit" or "ComboBox" => 125,
                "TabItem" or "CheckBox" or "RadioButton" => 110,
                "Hyperlink" => 95,
                _ => 40
            };

            double totalScore = textScore + controlBonus;

            if (nearPhysicalX.HasValue && nearPhysicalY.HasValue)
            {
                double dx = c.CenterX - nearPhysicalX.Value;
                double dy = c.CenterY - nearPhysicalY.Value;
                double dist = Math.Sqrt((dx * dx) + (dy * dy));

                // Guard against jumping across the screen on a weak partial match when caller gave an approximate location
                if (textScore < 950 && dist > 380)
                {
                    continue;
                }

                // Exact matches can still win across the monitor if unique, while nearby duplicates win overwhelmingly
                totalScore -= dist * 1.45;
            }

            if (totalScore > bestScore)
            {
                bestScore = totalScore;
                best = c;
            }
        }

        if (best is null)
        {
            return null;
        }

        RawUiCandidate matched = best.Value;
        (int nx, int ny) = CoordinateMapper.PhysicalToNormalized(monitor, matched.CenterX, matched.CenterY);
        return new UiElementNode(
            MarkId: 0,
            Name: matched.DisplayName,
            ControlType: matched.ControlType,
            AutomationId: matched.AutomationId,
            IsEnabled: true,
            IsPassword: matched.IsPassword,
            Left: matched.Left,
            Top: matched.Top,
            Width: matched.Width,
            Height: matched.Height,
            NormalizedX: nx,
            NormalizedY: ny);
    }

    public UiElementNode? FindNearestSmallControl(
        MonitorBounds monitor,
        int physicalX,
        int physicalY,
        int maxSnapRadiusPx = 22)
    {
        List<RawUiCandidate> candidates = GetFreshOrLiveCandidates(monitor);
        if (candidates.Count == 0)
        {
            return null;
        }

        // First: if (physicalX, physicalY) is ALREADY inside an interactive control's bounding box, do NOT warp it!
        foreach (RawUiCandidate c in candidates)
        {
            if (physicalX >= c.Left && physicalX <= c.Left + c.Width &&
                physicalY >= c.Top && physicalY <= c.Top + c.Height &&
                c.Width <= 420 && c.Height <= 140)
            {
                return null;
            }
        }

        // Second: if the raw click landed in tiny dead whitespace right next to a small icon/button (<= 72x72), snap dead-center!
        RawUiCandidate? closest = null;
        double closestDist = maxSnapRadiusPx + 0.001;

        foreach (RawUiCandidate c in candidates)
        {
            if (c.Width > 72 || c.Height > 72)
            {
                continue;
            }

            if (c.ControlType is not ("Button" or "MenuItem" or "SplitButton" or "CheckBox" or "RadioButton" or "Hyperlink" or "TabItem"))
            {
                continue;
            }

            double dx = c.CenterX - physicalX;
            double dy = c.CenterY - physicalY;
            double dist = Math.Sqrt((dx * dx) + (dy * dy));
            if (dist < closestDist)
            {
                closestDist = dist;
                closest = c;
            }
        }

        if (closest is null)
        {
            return null;
        }

        RawUiCandidate m = closest.Value;
        (int nx, int ny) = CoordinateMapper.PhysicalToNormalized(monitor, m.CenterX, m.CenterY);
        return new UiElementNode(
            MarkId: 0,
            Name: m.DisplayName,
            ControlType: m.ControlType,
            AutomationId: m.AutomationId,
            IsEnabled: true,
            IsPassword: m.IsPassword,
            Left: m.Left,
            Top: m.Top,
            Width: m.Width,
            Height: m.Height,
            NormalizedX: nx,
            NormalizedY: ny);
    }

    private List<RawUiCandidate> GetFreshOrLiveCandidates(MonitorBounds monitor)
    {
        nint hwnd = ResolveTargetWindowOnMonitor(monitor);
        if (hwnd == nint.Zero)
        {
            return [];
        }

        string title = ReadWindowTitle(hwnd);

        lock (_cacheLock)
        {
            if (_cachedAllCandidates.Count > 0 &&
                _cachedHwnd == hwnd &&
                _cachedMonitor == monitor &&
                string.Equals(_cachedTitle, title, StringComparison.Ordinal) &&
                (DateTimeOffset.UtcNow - _cachedAtUtc).TotalMilliseconds <= 450)
            {
                return _cachedAllCandidates;
            }
        }

        (UiSnapshot snapshot, List<RawUiCandidate> allCandidates) = PerformFullScanWithTimeout(hwnd, title, monitor, maxElements: 80, DefaultScanTimeoutMs);

        lock (_cacheLock)
        {
            _cachedHwnd = hwnd;
            _cachedTitle = title;
            _cachedMonitor = monitor;
            _cachedSnapshot = snapshot;
            _cachedAllCandidates = allCandidates;
            _cachedAtUtc = DateTimeOffset.UtcNow;
        }

        return allCandidates;
    }

    private (UiSnapshot Snapshot, List<RawUiCandidate> AllCandidates) PerformFullScanWithTimeout(
        nint hwnd,
        string title,
        MonitorBounds monitor,
        int maxElements,
        int timeoutMs)
    {
        string processName = ReadProcessName(hwnd);
        bool elevated = Win32Interop.IsWindowHigherElevation(hwnd);

        // Protect against piling up stuck COM threads if an app is completely frozen
        if (Volatile.Read(ref _activeTimedOutScans) >= 3)
        {
            var fallback = new UiSnapshot(
                title,
                processName,
                Array.Empty<UiElementNode>(),
                StateFingerprint: 0,
                WindowHandle: hwnd,
                IsForegroundElevated: elevated,
                IsReadable: false);
            return (fallback with { StateFingerprint = fallback.ComputeFingerprint() }, []);
        }

        (UiSnapshot Snapshot, List<RawUiCandidate> AllCandidates)? result = null;
        using var done = new ManualResetEventSlim(false);
        int timedOutFlag = 0;

        var worker = new Thread(() =>
        {
            try
            {
                result = PerformFullScan(hwnd, title, processName, elevated, monitor, maxElements);
            }
            catch
            {
            }
            finally
            {
                if (Volatile.Read(ref timedOutFlag) == 1)
                {
                    Interlocked.Decrement(ref _activeTimedOutScans);
                }

                try
                {
                    done.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        })
        {
            IsBackground = true,
            Name = "Rasengan-UIA-Scan"
        };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();

        if (done.Wait(timeoutMs) && result.HasValue)
        {
            return result.Value;
        }

        Volatile.Write(ref timedOutFlag, 1);
        Interlocked.Increment(ref _activeTimedOutScans);

        var unreadable = new UiSnapshot(
            title,
            processName,
            Array.Empty<UiElementNode>(),
            StateFingerprint: 0,
            WindowHandle: hwnd,
            IsForegroundElevated: elevated,
            IsReadable: false);
        return (unreadable with { StateFingerprint = unreadable.ComputeFingerprint() }, []);
    }

    private static (UiSnapshot Snapshot, List<RawUiCandidate> AllCandidates) PerformFullScan(
        nint hwnd,
        string title,
        string processName,
        bool isElevated,
        MonitorBounds monitor,
        int maxElements)
    {
        var elements = new List<UiElementNode>(Math.Min(maxElements, 96));
        var allCandidates = new List<RawUiCandidate>(256);
        var contextAnchors = new List<UiTextAnchor>(128);
        var visibleAlerts = new List<string>(6);
        bool readable = false;

        try
        {
            AutomationElement? root = AutomationElement.FromHandle(hwnd);
            if (root is null)
            {
                return (
                    new UiSnapshot(title, processName, elements, 0, hwnd, isElevated, IsReadable: false),
                    allCandidates);
            }

            var seenCenters = new HashSet<(int, int)>();
            using (ElementCacheRequest.Activate())
            {
                // Scan same-process open popup/dropdown HWNDs first (context menus, ComboBox popups, Chromium dropdowns)
                List<nint> popupHwnds = FindSameProcessPopupWindows(hwnd, monitor);
                foreach (nint popupHwnd in popupHwnds)
                {
                    try
                    {
                        AutomationElement? popupRoot = AutomationElement.FromHandle(popupHwnd);
                        if (popupRoot is not null)
                        {
                            AutomationElementCollection popupFound = popupRoot.FindAll(TreeScope.Descendants, InteractiveCondition);
                            CollectPrioritizedElements(popupFound, monitor, maxElements, elements, allCandidates, contextAnchors, visibleAlerts, seenCenters);
                        }
                    }
                    catch
                    {
                    }
                }

                AutomationElementCollection found = root.FindAll(TreeScope.Descendants, InteractiveCondition);
                CollectPrioritizedElements(found, monitor, maxElements, elements, allCandidates, contextAnchors, visibleAlerts, seenCenters);
                readable = true;
            }
        }
        catch
        {
            // Foreground window may close or be elevated; fall back gracefully to coordinate grid vision.
            readable = false;
        }

        List<UiElementNode> disambiguated = elements.Count >= 2
            ? UiDisambiguator.AttachDuplicateContextLabels(elements, contextAnchors)
            : elements;

        var snapshot = new UiSnapshot(
            title,
            processName,
            disambiguated,
            StateFingerprint: 0,
            WindowHandle: hwnd,
            IsForegroundElevated: isElevated,
            IsReadable: readable,
            VisibleAlerts: visibleAlerts.Count > 0 ? visibleAlerts : null);
        ulong fp = snapshot.ComputeFingerprint();
        return (snapshot with { StateFingerprint = fp }, allCandidates);
    }

    private static void CollectPrioritizedElements(
        AutomationElementCollection found,
        MonitorBounds monitor,
        int maxElements,
        List<UiElementNode> results,
        List<RawUiCandidate> allLiveCandidates,
        List<UiTextAnchor> contextAnchors,
        List<string> visibleAlerts,
        HashSet<(int, int)> seenCenters)
    {
        int monRight = monitor.Left + monitor.Width;
        int monBottom = monitor.Top + monitor.Height;
        int chromeBoundaryY = monitor.Top + 115;

        // 4-tier priority so top browser toolbars AND spammy timeline links NEVER starve action buttons or open menus:
        // Tier 0: visible open popup MenuItems + text inputs/combos (Delete, Pin, search/composer boxes)
        // Tier 1: page/app action controls below top browser chrome (Button, SplitButton, CheckBox, RadioButton, TabItem, Slider, Spinner)
        // Tier 2: page/app links & list/tree items below top browser chrome (Hyperlink, ListItem, TreeItem)
        // Tier 3: top browser toolbar/tab chrome (Y <= monitor.Top + 115)
        var tier0MenuItems = new List<RawUiCandidate>();
        var tier0Inputs = new List<RawUiCandidate>();
        var tier1ActionControls = new List<RawUiCandidate>();
        var tier2ContentLinks = new List<RawUiCandidate>();
        var tier3ChromeControls = new List<RawUiCandidate>();
        var offscreenMenuRects = new List<Rect>();
        var visibleMenuRects = new List<Rect>();
        var seenAlerts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int limit = Math.Min(found.Count, 2400);
        for (int i = 0; i < limit; i++)
        {
            try
            {
                AutomationElement el = found[i];
                AutomationElement.AutomationElementInformation info = el.Cached;
                ControlType? ct = info.ControlType;

                // Track closed/offscreen vs visible Menu containers to strip Firefox/Gecko ghost context-menu items
                if (ct == ControlType.Menu)
                {
                    Rect mr = info.BoundingRectangle;
                    if (!mr.IsEmpty && !double.IsNaN(mr.Width) && !double.IsNaN(mr.Height) && mr.Width >= 20 && mr.Height >= 20)
                    {
                        if (info.IsOffscreen)
                        {
                            offscreenMenuRects.Add(mr);
                        }
                        else if (info.IsEnabled)
                        {
                            visibleMenuRects.Add(mr);
                        }
                    }

                    continue;
                }

                if (info.IsOffscreen)
                {
                    continue;
                }

                Rect rect = info.BoundingRectangle;
                if (rect.IsEmpty || double.IsNaN(rect.Width) || double.IsNaN(rect.Height) || rect.Width < 4 || rect.Height < 4)
                {
                    continue;
                }

                int left = (int)Math.Round(rect.Left);
                int top = (int)Math.Round(rect.Top);
                int width = (int)Math.Round(rect.Width);
                int height = (int)Math.Round(rect.Height);
                int cx = left + (width / 2);
                int cy = top + (height / 2);

                if (cx < monitor.Left || cx >= monRight || cy < monitor.Top || cy >= monBottom)
                {
                    continue;
                }

                string fullName = (info.Name ?? string.Empty).Trim();

                // Passive Text & Header nodes feed duplicate-button disambiguation AND visible alert detection without cluttering #marks!
                if (ct == ControlType.Text || ct == ControlType.Header)
                {
                    if (fullName.Length > 0)
                    {
                        if (contextAnchors.Count < 400 && fullName.Length < 180)
                        {
                            contextAnchors.Add(new UiTextAnchor(fullName, left, top, left + width, top + height));
                        }

                        if (visibleAlerts.Count < 6 &&
                            fullName.Length >= 4 &&
                            fullName.Length <= 240 &&
                            PopupAndAlertWatcher.IsAlarmingText(fullName) &&
                            seenAlerts.Add(fullName))
                        {
                            visibleAlerts.Add(fullName);
                        }
                    }

                    continue;
                }

                if (!info.IsEnabled || width < 8 || height < 8)
                {
                    continue;
                }

                string autoId = (info.AutomationId ?? string.Empty).Trim();

                // Skip hidden Win32 top-left window "System" menu icon (22x22 at corner) so it doesn't waste #1
                if (ct == ControlType.MenuItem &&
                    string.Equals(fullName, "System", StringComparison.OrdinalIgnoreCase) &&
                    width <= 28 && height <= 28 &&
                    left <= monitor.Left + 8 && top <= monitor.Top + 8)
                {
                    continue;
                }

                // Deduplicate overlapping nested controls within a 10px bucket
                if (!seenCenters.Add((cx / 10, cy / 10)))
                {
                    continue;
                }

                bool isMenu = ct == ControlType.MenuItem;
                bool isInput = ct == ControlType.Edit || ct == ControlType.ComboBox;

                if (!isMenu && !isInput && fullName.Length == 0 && autoId.Length == 0)
                {
                    continue;
                }

                string typeLabel = ct?.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.Ordinal) ?? "Control";
                string rawDisplay = fullName.Length > 0 ? fullName : (autoId.Length > 0 ? autoId : typeLabel);
                string displayName = rawDisplay.Length > 36
                    ? string.Concat(rawDisplay.AsSpan(0, 35), "…")
                    : rawDisplay;

                string? valuePreview = ExtractCachedValuePreview(el, info.IsPassword);
                string? stateLabel = ExtractCachedState(el, ct);
                bool isFocused = info.HasKeyboardFocus;

                var candidate = new RawUiCandidate(
                    FullName: rawDisplay,
                    DisplayName: displayName,
                    ControlType: typeLabel,
                    AutomationId: autoId,
                    IsPassword: info.IsPassword,
                    Left: left,
                    Top: top,
                    Width: width,
                    Height: height,
                    CenterX: cx,
                    CenterY: cy,
                    ValuePreview: valuePreview,
                    State: stateLabel,
                    IsFocused: isFocused);

                if (isMenu)
                {
                    tier0MenuItems.Add(candidate);
                }
                else if (isInput)
                {
                    tier0Inputs.Add(candidate);
                }
                else if (cy > chromeBoundaryY)
                {
                    bool isActionControl = ct == ControlType.Button ||
                                           ct == ControlType.SplitButton ||
                                           ct == ControlType.CheckBox ||
                                           ct == ControlType.RadioButton ||
                                           ct == ControlType.TabItem ||
                                           ct == ControlType.Slider ||
                                           ct == ControlType.Spinner;
                    if (isActionControl)
                    {
                        tier1ActionControls.Add(candidate);
                    }
                    else
                    {
                        tier2ContentLinks.Add(candidate);
                    }
                }
                else
                {
                    tier3ChromeControls.Add(candidate);
                }
            }
            catch
            {
            }
        }

        // Filter out ghost MenuItems lying inside an offscreen closed Menu container (unless covered by an open visible Menu)
        IEnumerable<RawUiCandidate> liveMenuItems = offscreenMenuRects.Count == 0
            ? tier0MenuItems
            : tier0MenuItems.Where(c =>
            {
                bool insideOffscreen = offscreenMenuRects.Any(r => c.CenterX >= r.Left && c.CenterX <= r.Right && c.CenterY >= r.Top && c.CenterY <= r.Bottom);
                if (!insideOffscreen)
                {
                    return true;
                }

                return visibleMenuRects.Any(r => c.CenterX >= r.Left && c.CenterX <= r.Right && c.CenterY >= r.Top && c.CenterY <= r.Bottom);
            });

        IEnumerable<RawUiCandidate> ordered = liveMenuItems
            .Concat(tier0Inputs)
            .Concat(tier1ActionControls)
            .Concat(tier2ContentLinks)
            .Concat(tier3ChromeControls);

        int nextMarkId = results.Count + 1;
        foreach (RawUiCandidate c in ordered)
        {
            allLiveCandidates.Add(c);

            if (results.Count < maxElements)
            {
                (int nx, int ny) = CoordinateMapper.PhysicalToNormalized(monitor, c.CenterX, c.CenterY);
                results.Add(new UiElementNode(
                    MarkId: nextMarkId++,
                    Name: c.DisplayName,
                    ControlType: c.ControlType,
                    AutomationId: c.AutomationId,
                    IsEnabled: true,
                    IsPassword: c.IsPassword,
                    Left: c.Left,
                    Top: c.Top,
                    Width: c.Width,
                    Height: c.Height,
                    NormalizedX: nx,
                    NormalizedY: ny,
                    ValuePreview: c.ValuePreview,
                    State: c.State,
                    IsFocused: c.IsFocused));
            }
        }
    }

    private static string? ExtractCachedValuePreview(AutomationElement el, bool isPassword)
    {
        if (isPassword)
        {
            return "(password)";
        }

        try
        {
            object? raw = el.GetCachedPropertyValue(ValuePattern.ValueProperty, ignoreDefaultValue: true);
            if (raw is string val && !string.IsNullOrWhiteSpace(val))
            {
                string singleLine = val.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (singleLine.Length == 0)
                {
                    return null;
                }

                return singleLine.Length > 48
                    ? string.Concat(singleLine.AsSpan(0, 47), "…")
                    : singleLine;
            }
        }
        catch
        {
        }

        return null;
    }

    private static string? ExtractCachedState(AutomationElement el, ControlType? ct)
    {
        string? toggleStr = null;
        bool isSelected = false;
        string? expandStr = null;

        try
        {
            object? rawToggle = el.GetCachedPropertyValue(TogglePattern.ToggleStateProperty, ignoreDefaultValue: true);
            if (rawToggle is ToggleState ts)
            {
                toggleStr = ts switch
                {
                    ToggleState.On => "on",
                    ToggleState.Off => "off",
                    ToggleState.Indeterminate => "mixed",
                    _ => null
                };
            }
        }
        catch
        {
        }

        try
        {
            object? rawSel = el.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, ignoreDefaultValue: true);
            if (rawSel is bool sel && sel)
            {
                isSelected = true;
            }
        }
        catch
        {
        }

        if (ct == ControlType.ComboBox || ct == ControlType.MenuItem || ct == ControlType.TreeItem || ct == ControlType.Button)
        {
            try
            {
                object? rawExp = el.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, ignoreDefaultValue: true);
                if (rawExp is ExpandCollapseState ecs)
                {
                    expandStr = ecs switch
                    {
                        ExpandCollapseState.Expanded or ExpandCollapseState.PartiallyExpanded => "expanded",
                        ExpandCollapseState.Collapsed => "collapsed",
                        _ => null
                    };
                }
            }
            catch
            {
            }
        }

        var parts = new List<string>(3);
        if (toggleStr is not null) parts.Add(toggleStr);
        if (isSelected) parts.Add("selected");
        if (expandStr is not null) parts.Add(expandStr);
        return parts.Count > 0 ? string.Join(' ', parts) : null;
    }

    private static List<nint> FindSameProcessPopupWindows(nint mainHwnd, MonitorBounds monitor)
    {
        var popups = new List<nint>(4);
        _ = Win32Interop.GetWindowThreadProcessId(mainHwnd, out uint mainPid);
        if (mainPid == 0 || mainPid == CurrentPid)
        {
            return popups;
        }

        Win32Interop.EnumWindows((hWnd, lParam) =>
        {
            if (popups.Count >= 4)
            {
                return false;
            }

            if (hWnd == mainHwnd || !Win32Interop.IsWindowVisible(hWnd) || Win32Interop.IsIconic(hWnd))
            {
                return true;
            }

            _ = Win32Interop.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid != mainPid)
            {
                return true;
            }

            var cls = new StringBuilder(64);
            if (Win32Interop.GetClassName(hWnd, cls, cls.Capacity) > 0)
            {
                string className = cls.ToString();
                if (className is "tooltips_class32" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW")
                {
                    return true;
                }
            }

            if (!Win32Interop.GetWindowRect(hWnd, out Win32Interop.RECT rc))
            {
                return true;
            }

            int w = rc.Right - rc.Left;
            int h = rc.Bottom - rc.Top;
            if (w < 30 || h < 20)
            {
                return true;
            }

            // Must intersect the active monitor and look like a popup/menu/dropdown (smaller than or distinct from main window)
            int overlapLeft = Math.Max(rc.Left, monitor.Left);
            int overlapTop = Math.Max(rc.Top, monitor.Top);
            int overlapRight = Math.Min(rc.Right, monitor.Left + monitor.Width);
            int overlapBottom = Math.Min(rc.Bottom, monitor.Top + monitor.Height);
            if (overlapRight - overlapLeft >= 24 && overlapBottom - overlapTop >= 18)
            {
                popups.Add(hWnd);
            }

            return true;
        }, nint.Zero);

        return popups;
    }

    private static nint ResolveTargetWindowOnMonitor(MonitorBounds monitor)
    {
        nint fg = Win32Interop.GetForegroundWindow();
        if (IsUsableWindowOnMonitor(fg, monitor))
        {
            return fg;
        }

        // If user clicked on another monitor (e.g. IDE on Monitor 2) or clicked the Windows taskbar,
        // automatically inspect the topmost visible app window on the active target monitor!
        (double fx, double fy)[] probes =
        [
            (0.50, 0.50),
            (0.35, 0.45),
            (0.65, 0.55)
        ];

        foreach ((double fx, double fy) in probes)
        {
            var pt = new Win32Interop.POINT
            {
                X = monitor.Left + (int)(monitor.Width * fx),
                Y = monitor.Top + (int)(monitor.Height * fy)
            };

            nint hit = Win32Interop.WindowFromPoint(pt);
            if (hit == nint.Zero)
            {
                continue;
            }

            nint root = Win32Interop.GetAncestor(hit, Win32Interop.GA_ROOT);
            if (root == nint.Zero)
            {
                root = hit;
            }

            if (IsUsableWindowOnMonitor(root, monitor))
            {
                return root;
            }
        }

        return nint.Zero;
    }

    private static bool IsUsableWindowOnMonitor(nint hwnd, MonitorBounds monitor)
    {
        if (hwnd == nint.Zero || !Win32Interop.IsWindowVisible(hwnd) || Win32Interop.IsIconic(hwnd))
        {
            return false;
        }

        _ = Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == CurrentPid)
        {
            return false;
        }

        // Ignore desktop shell / taskbar so we inspect the actual visible application window
        var cls = new StringBuilder(64);
        if (Win32Interop.GetClassName(hwnd, cls, cls.Capacity) > 0)
        {
            string className = cls.ToString();
            if (className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW")
            {
                return false;
            }
        }

        if (!Win32Interop.GetWindowRect(hwnd, out Win32Interop.RECT rc))
        {
            return true;
        }

        int overlapLeft = Math.Max(rc.Left, monitor.Left);
        int overlapTop = Math.Max(rc.Top, monitor.Top);
        int overlapRight = Math.Min(rc.Right, monitor.Left + monitor.Width);
        int overlapBottom = Math.Min(rc.Bottom, monitor.Top + monitor.Height);
        return overlapRight - overlapLeft >= 120 && overlapBottom - overlapTop >= 80;
    }

    private static double ScoreTextMatch(string hay, string autoId, string needle)
    {
        if (hay.Length > 0)
        {
            if (string.Equals(hay, needle, StringComparison.Ordinal))
            {
                return 1050;
            }

            if (hay.StartsWith(needle + " ", StringComparison.Ordinal) ||
                hay.EndsWith(" " + needle, StringComparison.Ordinal) ||
                hay.Contains(" " + needle + " ", StringComparison.Ordinal))
            {
                return 800;
            }

            if (hay.StartsWith(needle, StringComparison.Ordinal))
            {
                return 700;
            }

            if (needle.Length >= 3 && hay.Contains(needle, StringComparison.Ordinal))
            {
                // Prefer tighter labels (e.g. "Delete post" over a 180-char tweet body containing "delete")
                double lengthPenalty = Math.Min(220, Math.Max(0, hay.Length - needle.Length) * 2.5);
                return Math.Max(220, 560 - lengthPenalty);
            }
        }

        if (autoId.Length > 0 && needle.Length >= 3)
        {
            if (string.Equals(autoId, needle, StringComparison.Ordinal))
            {
                return 760;
            }

            if (autoId.Contains(needle, StringComparison.Ordinal))
            {
                return 420;
            }
        }

        return 0;
    }

    private static string NormalizeLabel(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(s.Length);
        bool prevSpace = true;
        foreach (char raw in s)
        {
            char c = char.ToLowerInvariant(raw);
            if (char.IsLetterOrDigit(c) || c is '@' or '#' or '+' or '-' or '.')
            {
                sb.Append(c);
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    private static CacheRequest CreateCacheRequest()
    {
        var cr = new CacheRequest
        {
            TreeScope = TreeScope.Element,
            AutomationElementMode = AutomationElementMode.None
        };
        cr.Add(AutomationElement.NameProperty);
        cr.Add(AutomationElement.ControlTypeProperty);
        cr.Add(AutomationElement.BoundingRectangleProperty);
        cr.Add(AutomationElement.IsOffscreenProperty);
        cr.Add(AutomationElement.IsEnabledProperty);
        cr.Add(AutomationElement.IsPasswordProperty);
        cr.Add(AutomationElement.AutomationIdProperty);
        cr.Add(AutomationElement.HasKeyboardFocusProperty);
        cr.Add(ValuePattern.ValueProperty);
        cr.Add(TogglePattern.ToggleStateProperty);
        cr.Add(SelectionItemPattern.IsSelectedProperty);
        cr.Add(ExpandCollapsePattern.ExpandCollapseStateProperty);
        return cr;
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        int len = Win32Interop.GetWindowTextLength(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(len + 2);
        _ = Win32Interop.GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ReadProcessName(nint hwnd)
    {
        try
        {
            _ = Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0)
            {
                return string.Empty;
            }

            using Process proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    private readonly record struct RawUiCandidate(
        string FullName,
        string DisplayName,
        string ControlType,
        string AutomationId,
        bool IsPassword,
        int Left,
        int Top,
        int Width,
        int Height,
        int CenterX,
        int CenterY,
        string? ValuePreview = null,
        string? State = null,
        bool IsFocused = false);
}
