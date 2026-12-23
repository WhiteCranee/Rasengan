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

    public UiSnapshot ScanForegroundWindow(MonitorBounds monitor, int maxElements = 32)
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

        // Reuse fresh UIA snapshot (<350ms) when the same window + title is still active (0ms scan!)
        lock (_cacheLock)
        {
            if (_cachedSnapshot is not null &&
                _cachedHwnd == hwnd &&
                string.Equals(_cachedTitle, title, StringComparison.Ordinal) &&
                (DateTimeOffset.UtcNow - _cachedAtUtc).TotalMilliseconds <= 350)
            {
                return _cachedSnapshot;
            }
        }

        string processName = ReadProcessName(hwnd);
        var elements = new List<UiElementNode>(Math.Min(maxElements, 48));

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

        // Prioritize inputs/search boxes & page content first so browser chrome buttons don't starve web DOM inputs!
        var inputs = new List<RawUiCandidate>();
        var others = new List<RawUiCandidate>();
        var seenCenters = new HashSet<(int, int)>();

        int limit = Math.Min(found.Count, 550);
        for (int i = 0; i < limit; i++)
        {
            try
            {
                AutomationElement.AutomationElementInformation info = found[i].Cached;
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

                // Deduplicate overlapping nested controls within a 10px bucket
                if (!seenCenters.Add((cx / 10, cy / 10)))
                {
                    continue;
                }

                ControlType? ct = info.ControlType;
                string name = (info.Name ?? string.Empty).Trim();
                string autoId = (info.AutomationId ?? string.Empty).Trim();
                bool isInput = ct == ControlType.Edit || ct == ControlType.ComboBox;

                if (!isInput && name.Length == 0 && autoId.Length == 0)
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

                if (isInput)
                {
                    inputs.Add(candidate);
                }
                else
                {
                    others.Add(candidate);
                }
            }
            catch
            {
            }
        }

        int nextMarkId = 1;
        foreach (RawUiCandidate c in inputs.Concat(others))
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
