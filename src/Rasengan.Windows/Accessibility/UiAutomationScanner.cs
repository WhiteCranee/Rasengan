using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Models;
using Rasengan.Windows.Native;

namespace Rasengan.Windows.Accessibility;

/// <summary>
/// Deep cached Windows UI Automation scanner using native COM FindAll + CacheRequest
/// so interactive inputs, buttons, and links deep inside Firefox/Chrome/Edge web DOMs are extracted quickly.
/// </summary>
public sealed class UiAutomationScanner : IUiAutomationScanner
{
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
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.SplitButton));

    private static readonly CacheRequest ElementCacheRequest = CreateCacheRequest();

    private readonly object _cacheLock = new();
    private nint _cachedHwnd;
    private string _cachedTitle = string.Empty;
    private UiSnapshot? _cachedSnapshot;
    private DateTimeOffset _cachedAtUtc = DateTimeOffset.MinValue;

    public UiSnapshot ScanForegroundWindow(MonitorBounds monitor, int maxElements = 60, bool bypassCache = false)
    {
        nint hwnd = Win32Interop.GetForegroundWindow();
        if (hwnd == nint.Zero)
        {
            return UiSnapshot.Empty;
        }

        // Never inspect our own overlay/orb process if temporarily focused (e.g. Settings open)
        _ = Win32Interop.GetWindowThreadProcessId(hwnd, out uint fgPid);
        if (fgPid == (uint)Environment.ProcessId)
        {
            return UiSnapshot.Empty;
        }

        string title = ReadWindowTitle(hwnd);

        // Reuse very fresh UIA snapshot (<120ms) when same window + title is still active,
        // unless caller explicitly bypassed cache after a click/menu-opening action!
        if (!bypassCache)
        {
            lock (_cacheLock)
            {
                if (_cachedSnapshot is not null &&
                    _cachedHwnd == hwnd &&
                    string.Equals(_cachedTitle, title, StringComparison.Ordinal) &&
                    (DateTimeOffset.UtcNow - _cachedAtUtc).TotalMilliseconds <= 120)
                {
                    return _cachedSnapshot;
                }
            }
        }

        string processName = ReadProcessName(hwnd);
        var elements = new List<UiElementNode>(Math.Min(maxElements, 64));

        try
        {
            AutomationElement? root = AutomationElement.FromHandle(hwnd);
            if (root is null)
            {
                return new UiSnapshot(title, processName, elements);
            }

            using (ElementCacheRequest.Activate())
            {
                AutomationElementCollection found = root.FindAll(TreeScope.Descendants, InteractiveCondition);
                CollectPrioritizedElements(found, monitor, maxElements, elements);
            }
        }
        catch
        {
            // Foreground window may close or be elevated; fall back gracefully to coordinate grid vision.
        }

        var snapshot = new UiSnapshot(title, processName, elements);
        ulong fp = snapshot.ComputeFingerprint();
        snapshot = snapshot with { StateFingerprint = fp };

        lock (_cacheLock)
        {
            _cachedHwnd = hwnd;
            _cachedTitle = title;
            _cachedSnapshot = snapshot;
            _cachedAtUtc = DateTimeOffset.UtcNow;
        }

        return snapshot;
    }

    private static void CollectPrioritizedElements(
        AutomationElementCollection found,
        MonitorBounds monitor,
        int maxElements,
        List<UiElementNode> results)
    {
        int monRight = monitor.Left + monitor.Width;
        int monBottom = monitor.Top + monitor.Height;
        int chromeBoundaryY = monitor.Top + 115;

        // 3-tier priority so top browser toolbars/tabs never starve popup MenuItems or webpage buttons:
        // Tier 0: visible open popup MenuItems + text inputs/combos (Delete, Pin, search/composer boxes)
        // Tier 1: page/app content controls below top browser chrome (Y > monitor.Top + 115)
        // Tier 2: top browser toolbar/tab chrome (Y <= monitor.Top + 115)
        var tier0MenuItems = new List<RawUiCandidate>();
        var tier0Inputs = new List<RawUiCandidate>();
        var tier1ContentControls = new List<RawUiCandidate>();
        var tier2ChromeControls = new List<RawUiCandidate>();
        var offscreenMenuRects = new List<Rect>();
        var visibleMenuRects = new List<Rect>();
        var seenCenters = new HashSet<(int, int)>();

        int limit = Math.Min(found.Count, 850);
        for (int i = 0; i < limit; i++)
        {
            try
            {
                AutomationElement.AutomationElementInformation info = found[i].Cached;
                ControlType? ct = info.ControlType;

                // Track closed/offscreen vs visible Menu containers so we strip Firefox/Gecko ghost context-menu items
                // (Gecko keeps closed right-click MenuItems with IsOffscreen=false while marking their parent Menu IsOffscreen=true!)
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

                if (info.IsOffscreen || !info.IsEnabled)
                {
                    continue;
                }

                Rect rect = info.BoundingRectangle;
                if (rect.IsEmpty || double.IsNaN(rect.Width) || double.IsNaN(rect.Height) || rect.Width < 8 || rect.Height < 8)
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

                string name = (info.Name ?? string.Empty).Trim();
                string autoId = (info.AutomationId ?? string.Empty).Trim();

                // Skip hidden Win32 top-left window "System" menu icon (22x22 at corner) so it doesn't waste #1
                if (ct == ControlType.MenuItem &&
                    string.Equals(name, "System", StringComparison.OrdinalIgnoreCase) &&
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

                if (!isMenu && !isInput && name.Length == 0 && autoId.Length == 0)
                {
                    continue;
                }

                if (name.Length > 36)
                {
                    name = string.Concat(name.AsSpan(0, 35), "…");
                }

                string typeLabel = ct?.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.Ordinal) ?? "Control";
                var candidate = new RawUiCandidate(
                    Name: name.Length > 0 ? name : (autoId.Length > 0 ? autoId : typeLabel),
                    ControlType: typeLabel,
                    AutomationId: autoId,
                    IsPassword: info.IsPassword,
                    Left: left,
                    Top: top,
                    Width: width,
                    Height: height,
                    CenterX: cx,
                    CenterY: cy);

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
                    tier1ContentControls.Add(candidate);
                }
                else
                {
                    tier2ChromeControls.Add(candidate);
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

        int nextMarkId = 1;
        foreach (RawUiCandidate c in liveMenuItems.Concat(tier0Inputs).Concat(tier1ContentControls).Concat(tier2ChromeControls))
        {
            if (results.Count >= maxElements)
            {
                break;
            }

            (int nx, int ny) = CoordinateMapper.PhysicalToNormalized(monitor, c.CenterX, c.CenterY);
            results.Add(new UiElementNode(
                MarkId: nextMarkId++,
                Name: c.Name,
                ControlType: c.ControlType,
                AutomationId: c.AutomationId,
                IsEnabled: true,
                IsPassword: c.IsPassword,
                Left: c.Left,
                Top: c.Top,
                Width: c.Width,
                Height: c.Height,
                NormalizedX: nx,
                NormalizedY: ny));
        }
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
        string Name,
        string ControlType,
        string AutomationId,
        bool IsPassword,
        int Left,
        int Top,
        int Width,
        int Height,
        int CenterX,
        int CenterY);
}
