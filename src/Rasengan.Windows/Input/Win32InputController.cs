using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Models;
using Rasengan.Windows.Native;

namespace Rasengan.Windows.Input;

/// <summary>
/// Ultra-performant Dual-Cursor Win32 Input Engine:
/// - Maintains Mistral's own independent (AgentX, AgentY) cursor state separate from the user's physical OS mouse.
/// - MoveMouseAsync moves ONLY Mistral's independent cursor (0 ms lag, 0 hardware cursor interference).
/// - ScrollAsync dispatches WM_MOUSEWHEEL / WM_MOUSEHWHEEL directly to the window under Mistral's cursor (0 cursor steal).
/// - ClickAsync guards against interrupting an active user click/drag, executes a single atomic SendInput micro-click
///   with 1 ms timer precision, and immediately restores the user's OS cursor with live physical motion delta compensation.
/// - TypeTextAsync batches contiguous Unicode characters into a single kernel SendInput call (< 1 ms).
/// </summary>
public sealed class Win32InputController : IInputController
{
    private static readonly uint CurrentPid = (uint)Environment.ProcessId;

    private static readonly Dictionary<string, ushort> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["lctrl"] = 0xA2, ["rctrl"] = 0xA3,
        ["alt"] = 0x12, ["menu"] = 0x12, ["lalt"] = 0xA4, ["ralt"] = 0xA5,
        ["shift"] = 0x10, ["lshift"] = 0xA0, ["rshift"] = 0xA1,
        ["win"] = 0x5B, ["lwin"] = 0x5B, ["windows"] = 0x5B, ["meta"] = 0x5B, ["super"] = 0x5B, ["cmd"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D,
        ["tab"] = 0x09,
        ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["space"] = 0x20, ["spacebar"] = 0x20,
        ["backspace"] = 0x08, ["back"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E,
        ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["printscreen"] = 0x2C, ["prtsc"] = 0x2C,
        ["capslock"] = 0x14,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["plus"] = 0xBB, ["="] = 0xBB, ["-"] = 0xBD, ["minus"] = 0xBD,
        ["/"] = 0xBF, ["."] = 0xBE, [","] = 0xBC, [";"] = 0xBA, ["["] = 0xDB, ["]"] = 0xDD
    };

    private static readonly HashSet<ushort> ExtendedKeys =
    [
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28,
        0x2D, 0x2E, 0x5B, 0x5C, 0xA3, 0xA5
    ];

    private readonly SemaphoreSlim _hardwareClickLock = new(1, 1);
    private int _agentX;
    private int _agentY;

    /// <summary>
    /// Raised whenever Mistral's independent cursor moves so OverlayWindow renders it at zero lag
    /// without ever touching the user's physical OS mouse cursor.
    /// </summary>
    public event Action<int, int, bool>? AgentCursorMoved;

    public (int X, int Y) AgentCursorPosition => (Volatile.Read(ref _agentX), Volatile.Read(ref _agentY));

    public Task MoveMouseAsync(int physicalX, int physicalY, bool smoothGlide, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        UpdateMistralCursor(physicalX, physicalY);
        return Task.CompletedTask;
    }

    public async Task ClickAsync(
        int physicalX,
        int physicalY,
        MouseButtonKind button,
        int clickCount,
        bool smoothGlide,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Instantly snap Mistral's dedicated independent cursor (zero lag, zero OS cursor steal)
        UpdateMistralCursor(physicalX, physicalY);

        (uint downFlag, uint upFlag) = button switch
        {
            MouseButtonKind.Right => (Win32Interop.MOUSEEVENTF_RIGHTDOWN, Win32Interop.MOUSEEVENTF_RIGHTUP),
            MouseButtonKind.Middle => (Win32Interop.MOUSEEVENTF_MIDDLEDOWN, Win32Interop.MOUSEEVENTF_MIDDLEUP),
            _ => (Win32Interop.MOUSEEVENTF_LEFTDOWN, Win32Interop.MOUSEEVENTF_LEFTUP)
        };

        int count = Math.Clamp(clickCount, 1, 3);

        await _hardwareClickLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Never interrupt an active user click or drag — wait briefly if user is physically holding a mouse button
            await WaitUntilUserReleasesMouseButtonsAsync(maxWaitMs: 350, ct).ConfigureAwait(false);

            Win32Interop.timeBeginPeriod(1);
            try
            {
                bool hasUserPos = Win32Interop.GetCursorPos(out Win32Interop.POINT userStart);
                (int absX, int absY) = ToVirtualAbsolute(physicalX, physicalY);

                // Atomic single-call MOVE + DOWN + UP for tap 1 (sub-millisecond injection)
                SendAtomicMoveAndTap(absX, absY, downFlag, upFlag);
                bool hasLanded = Win32Interop.GetCursorPos(out Win32Interop.POINT landed);

                for (int i = 1; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(18, ct).ConfigureAwait(false);
                    SendAtomicMoveAndTap(absX, absY, downFlag, upFlag);
                    hasLanded = Win32Interop.GetCursorPos(out landed);
                }

                // Exact 8 ms settle so WPF/Chromium/Firefox message loops process WM_*BUTTONUP inside target bounds
                await Task.Delay(8, ct).ConfigureAwait(false);

                if (hasUserPos)
                {
                    RestoreUserCursorWithMotionCompensation(userStart, hasLanded ? landed : new Win32Interop.POINT { X = physicalX, Y = physicalY });
                }
            }
            finally
            {
                Win32Interop.timeEndPeriod(1);
            }
        }
        finally
        {
            _hardwareClickLock.Release();
        }
    }

    public async Task DragAsync(
        int startX,
        int startY,
        int endX,
        int endY,
        bool smoothGlide,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        UpdateMistralCursor(startX, startY);

        await _hardwareClickLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitUntilUserReleasesMouseButtonsAsync(maxWaitMs: 350, ct).ConfigureAwait(false);

            Win32Interop.timeBeginPeriod(1);
            bool hasUserPos = Win32Interop.GetCursorPos(out Win32Interop.POINT userStart);
            try
            {
                (int sAbsX, int sAbsY) = ToVirtualAbsolute(startX, startY);
                SendMouseBatch(
                [
                    MakeMoveInput(sAbsX, sAbsY),
                    MakeButtonInput(Win32Interop.MOUSEEVENTF_LEFTDOWN)
                ]);

                await Task.Delay(14, ct).ConfigureAwait(false);

                const int steps = 5;
                for (int i = 1; i <= steps; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    double t = i / (double)steps;
                    int x = (int)Math.Round(startX + ((endX - startX) * t));
                    int y = (int)Math.Round(startY + ((endY - startY) * t));
                    UpdateMistralCursor(x, y);
                    (int ax, int ay) = ToVirtualAbsolute(x, y);
                    SendMouseBatch([MakeMoveInput(ax, ay)]);
                    await Task.Delay(5, ct).ConfigureAwait(false);
                }

                SendMouseBatch([MakeButtonInput(Win32Interop.MOUSEEVENTF_LEFTUP)]);
                await Task.Delay(8, ct).ConfigureAwait(false);
            }
            finally
            {
                SendMouseBatch([MakeButtonInput(Win32Interop.MOUSEEVENTF_LEFTUP)]);
                if (hasUserPos)
                {
                    Win32Interop.SetCursorPos(userStart.X, userStart.Y);
                }

                Win32Interop.timeEndPeriod(1);
            }
        }
        finally
        {
            _hardwareClickLock.Release();
        }
    }

    public async Task TypeTextAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        // Batch contiguous Unicode characters into ONE kernel SendInput call (< 1 ms instead of N × 15.6 ms!)
        var batch = new List<Win32Interop.INPUT>(Math.Min(text.Length * 2, 128));

        void FlushUnicodeBatch()
        {
            if (batch.Count == 0)
            {
                return;
            }

            Win32Interop.INPUT[] arr = batch.ToArray();
            Win32Interop.SendInput((uint)arr.Length, arr, Marshal.SizeOf<Win32Interop.INPUT>());
            batch.Clear();
        }

        Win32Interop.timeBeginPeriod(1);
        try
        {
            for (int i = 0; i < text.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                char ch = text[i];

                if (ch == '\r')
                {
                    continue;
                }

                if (ch == '\n')
                {
                    FlushUnicodeBatch();
                    await Task.Delay(4, ct).ConfigureAwait(false);
                    SendVirtualKeyTap(0x0D);
                    await Task.Delay(4, ct).ConfigureAwait(false);
                    continue;
                }

                if (ch == '\t')
                {
                    FlushUnicodeBatch();
                    await Task.Delay(3, ct).ConfigureAwait(false);
                    SendVirtualKeyTap(0x09);
                    await Task.Delay(3, ct).ConfigureAwait(false);
                    continue;
                }

                batch.Add(new Win32Interop.INPUT
                {
                    type = Win32Interop.INPUT_KEYBOARD,
                    U = new Win32Interop.InputUnion
                    {
                        ki = new Win32Interop.KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = ch,
                            dwFlags = Win32Interop.KEYEVENTF_UNICODE,
                            dwExtraInfo = Win32Interop.SyntheticInputMarker
                        }
                    }
                });
                batch.Add(new Win32Interop.INPUT
                {
                    type = Win32Interop.INPUT_KEYBOARD,
                    U = new Win32Interop.InputUnion
                    {
                        ki = new Win32Interop.KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = ch,
                            dwFlags = Win32Interop.KEYEVENTF_UNICODE | Win32Interop.KEYEVENTF_KEYUP,
                            dwExtraInfo = Win32Interop.SyntheticInputMarker
                        }
                    }
                });

                if (batch.Count >= 96)
                {
                    FlushUnicodeBatch();
                }
            }

            FlushUnicodeBatch();
        }
        finally
        {
            Win32Interop.timeEndPeriod(1);
        }
    }

    public async Task PressHotkeyAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        var vks = new List<ushort>(keys.Count);
        foreach (string key in keys)
        {
            if (TryResolveVirtualKey(key, out ushort vk))
            {
                vks.Add(vk);
            }
        }

        if (vks.Count == 0)
        {
            return;
        }

        var modifiers = new List<ushort>();
        var regulars = new List<ushort>();
        foreach (ushort vk in vks)
        {
            if (IsModifierKey(vk))
            {
                if (!modifiers.Contains(vk)) modifiers.Add(vk);
            }
            else
            {
                regulars.Add(vk);
            }
        }

        Win32Interop.timeBeginPeriod(1);
        try
        {
            foreach (ushort mod in modifiers)
            {
                ct.ThrowIfCancellationRequested();
                SendVirtualKey(mod, keyUp: false);
                await Task.Delay(4, ct).ConfigureAwait(false);
            }

            if (regulars.Count == 0)
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
            else
            {
                foreach (ushort reg in regulars)
                {
                    ct.ThrowIfCancellationRequested();
                    SendVirtualKeyTap(reg);
                    if (regulars.Count > 1)
                    {
                        await Task.Delay(8, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            for (int i = modifiers.Count - 1; i >= 0; i--)
            {
                SendVirtualKey(modifiers[i], keyUp: true);
            }

            Win32Interop.timeEndPeriod(1);
        }
    }

    public async Task ScrollAsync(int physicalX, int physicalY, int deltaX, int deltaY, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        UpdateMistralCursor(physicalX, physicalY);

        // Tier 1: Direct WM_MOUSEWHEEL / WM_MOUSEHWHEEL PostMessage — 0 ms hardware cursor movement, 0 interference!
        nint targetHwnd = ResolveTargetWindowAtPoint(physicalX, physicalY);
        if (targetHwnd != nint.Zero)
        {
            nint lParam = MakeScreenLParam(physicalX, physicalY);
            bool postedAny = false;

            if (deltaY != 0)
            {
                nint wParam = MakeWheelWParam(deltaY * 120);
                postedAny |= Win32Interop.PostMessage(targetHwnd, Win32Interop.WM_MOUSEWHEEL, wParam, lParam);
            }

            if (deltaX != 0)
            {
                nint wParam = MakeWheelWParam(deltaX * 120);
                postedAny |= Win32Interop.PostMessage(targetHwnd, Win32Interop.WM_MOUSEHWHEEL, wParam, lParam);
            }

            if (postedAny)
            {
                return;
            }
        }

        // Fallback: Atomic micro-wheel + immediate user cursor restore
        await _hardwareClickLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitUntilUserReleasesMouseButtonsAsync(maxWaitMs: 250, ct).ConfigureAwait(false);
            Win32Interop.timeBeginPeriod(1);
            try
            {
                bool hasUserPos = Win32Interop.GetCursorPos(out Win32Interop.POINT userStart);
                (int ax, int ay) = ToVirtualAbsolute(physicalX, physicalY);

                var inputs = new List<Win32Interop.INPUT>(3) { MakeMoveInput(ax, ay) };
                if (deltaY != 0) inputs.Add(MakeWheelInput(Win32Interop.MOUSEEVENTF_WHEEL, deltaY * 120));
                if (deltaX != 0) inputs.Add(MakeWheelInput(Win32Interop.MOUSEEVENTF_HWHEEL, deltaX * 120));
                SendMouseBatch(inputs.ToArray());

                bool hasLanded = Win32Interop.GetCursorPos(out Win32Interop.POINT landed);
                await Task.Delay(5, ct).ConfigureAwait(false);

                if (hasUserPos)
                {
                    RestoreUserCursorWithMotionCompensation(userStart, hasLanded ? landed : new Win32Interop.POINT { X = physicalX, Y = physicalY });
                }
            }
            finally
            {
                Win32Interop.timeEndPeriod(1);
            }
        }
        finally
        {
            _hardwareClickLock.Release();
        }
    }

    public bool FocusWindow(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        string needle = query.Trim();
        nint matched = nint.Zero;

        Win32Interop.EnumWindows((hWnd, lParam) =>
        {
            if (!Win32Interop.IsWindowVisible(hWnd))
            {
                return true;
            }

            int len = Win32Interop.GetWindowTextLength(hWnd);
            if (len <= 0)
            {
                return true;
            }

            var sb = new StringBuilder(len + 2);
            _ = Win32Interop.GetWindowText(hWnd, sb, sb.Capacity);
            string title = sb.ToString();

            if (title.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                matched = hWnd;
                return false;
            }

            try
            {
                _ = Win32Interop.GetWindowThreadProcessId(hWnd, out uint pid);
                using Process proc = Process.GetProcessById((int)pid);
                if (proc.ProcessName.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    matched = hWnd;
                    return false;
                }
            }
            catch
            {
            }

            return true;
        }, nint.Zero);

        if (matched == nint.Zero)
        {
            return false;
        }

        if (Win32Interop.IsIconic(matched))
        {
            Win32Interop.ShowWindow(matched, Win32Interop.SW_RESTORE);
        }

        return Win32Interop.SetForegroundWindow(matched);
    }

    private void UpdateMistralCursor(int physicalX, int physicalY)
    {
        Volatile.Write(ref _agentX, physicalX);
        Volatile.Write(ref _agentY, physicalY);
        AgentCursorMoved?.Invoke(physicalX, physicalY, true);
    }

    private static bool IsUserHoldingMouseButton() =>
        (((ushort)Win32Interop.GetAsyncKeyState(Win32Interop.VK_LBUTTON) |
          (ushort)Win32Interop.GetAsyncKeyState(Win32Interop.VK_RBUTTON) |
          (ushort)Win32Interop.GetAsyncKeyState(Win32Interop.VK_MBUTTON)) & 0x8000) != 0;

    private static async Task WaitUntilUserReleasesMouseButtonsAsync(int maxWaitMs, CancellationToken ct)
    {
        if (!IsUserHoldingMouseButton())
        {
            return;
        }

        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxWaitMs && IsUserHoldingMouseButton())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(2, ct).ConfigureAwait(false);
        }
    }

    private static void RestoreUserCursorWithMotionCompensation(
        Win32Interop.POINT userStart,
        Win32Interop.POINT landedAtTarget)
    {
        int restoreX = userStart.X;
        int restoreY = userStart.Y;

        if (Win32Interop.GetCursorPos(out Win32Interop.POINT afterWait))
        {
            int dx = afterWait.X - landedAtTarget.X;
            int dy = afterWait.Y - landedAtTarget.Y;

            // Preserve any physical mouse movement the user made during the ~8 ms micro-click!
            if (Math.Abs(dx) < 260 && Math.Abs(dy) < 260)
            {
                restoreX += dx;
                restoreY += dy;
            }
        }

        int vLeft = Win32Interop.GetSystemMetrics(Win32Interop.SM_XVIRTUALSCREEN);
        int vTop = Win32Interop.GetSystemMetrics(Win32Interop.SM_YVIRTUALSCREEN);
        int vRight = vLeft + Math.Max(1, Win32Interop.GetSystemMetrics(Win32Interop.SM_CXVIRTUALSCREEN)) - 1;
        int vBottom = vTop + Math.Max(1, Win32Interop.GetSystemMetrics(Win32Interop.SM_CYVIRTUALSCREEN)) - 1;

        Win32Interop.SetCursorPos(
            Math.Clamp(restoreX, vLeft, vRight),
            Math.Clamp(restoreY, vTop, vBottom));
    }

    private static nint ResolveTargetWindowAtPoint(int physicalX, int physicalY)
    {
        var screenPt = new Win32Interop.POINT { X = physicalX, Y = physicalY };
        nint hwnd = Win32Interop.WindowFromPoint(screenPt);
        if (hwnd == nint.Zero)
        {
            return nint.Zero;
        }

        _ = Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == CurrentPid)
        {
            return nint.Zero;
        }

        // Walk down to the deepest non-transparent child control (e.g. Chrome_RenderWidgetHostHWND)
        for (int depth = 0; depth < 8; depth++)
        {
            var clientPt = screenPt;
            if (!Win32Interop.ScreenToClient(hwnd, ref clientPt))
            {
                break;
            }

            nint child = Win32Interop.ChildWindowFromPointEx(
                hwnd,
                clientPt,
                Win32Interop.CWP_SKIPINVISIBLE | Win32Interop.CWP_SKIPDISABLED | Win32Interop.CWP_SKIPTRANSPARENT);

            if (child == nint.Zero || child == hwnd)
            {
                break;
            }

            hwnd = child;
        }

        return hwnd;
    }

    private static nint MakeScreenLParam(int x, int y) =>
        (nint)(((y & 0xFFFF) << 16) | (x & 0xFFFF));

    private static nint MakeWheelWParam(int wheelDelta) =>
        (nint)((wheelDelta & 0xFFFF) << 16);

    private static bool IsModifierKey(ushort vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

    private static (int AbsX, int AbsY) ToVirtualAbsolute(int physicalX, int physicalY)
    {
        int vLeft = Win32Interop.GetSystemMetrics(Win32Interop.SM_XVIRTUALSCREEN);
        int vTop = Win32Interop.GetSystemMetrics(Win32Interop.SM_YVIRTUALSCREEN);
        int vWidth = Math.Max(1, Win32Interop.GetSystemMetrics(Win32Interop.SM_CXVIRTUALSCREEN));
        int vHeight = Math.Max(1, Win32Interop.GetSystemMetrics(Win32Interop.SM_CYVIRTUALSCREEN));

        int absX = (int)Math.Round((physicalX - vLeft) * 65535.0 / Math.Max(1, vWidth - 1));
        int absY = (int)Math.Round((physicalY - vTop) * 65535.0 / Math.Max(1, vHeight - 1));
        return (Math.Clamp(absX, 0, 65535), Math.Clamp(absY, 0, 65535));
    }

    private static Win32Interop.INPUT MakeMoveInput(int absX, int absY) => new()
    {
        type = Win32Interop.INPUT_MOUSE,
        U = new Win32Interop.InputUnion
        {
            mi = new Win32Interop.MOUSEINPUT
            {
                dx = absX,
                dy = absY,
                dwFlags = Win32Interop.MOUSEEVENTF_MOVE | Win32Interop.MOUSEEVENTF_ABSOLUTE | Win32Interop.MOUSEEVENTF_VIRTUALDESK,
                dwExtraInfo = Win32Interop.SyntheticInputMarker
            }
        }
    };

    private static Win32Interop.INPUT MakeButtonInput(uint flags) => new()
    {
        type = Win32Interop.INPUT_MOUSE,
        U = new Win32Interop.InputUnion
        {
            mi = new Win32Interop.MOUSEINPUT
            {
                dwFlags = flags,
                dwExtraInfo = Win32Interop.SyntheticInputMarker
            }
        }
    };

    private static Win32Interop.INPUT MakeWheelInput(uint wheelFlag, int delta) => new()
    {
        type = Win32Interop.INPUT_MOUSE,
        U = new Win32Interop.InputUnion
        {
            mi = new Win32Interop.MOUSEINPUT
            {
                mouseData = unchecked((uint)delta),
                dwFlags = wheelFlag,
                dwExtraInfo = Win32Interop.SyntheticInputMarker
            }
        }
    };

    private static void SendAtomicMoveAndTap(int absX, int absY, uint downFlag, uint upFlag)
    {
        Win32Interop.INPUT[] batch =
        [
            MakeMoveInput(absX, absY),
            MakeButtonInput(downFlag),
            MakeButtonInput(upFlag)
        ];
        Win32Interop.SendInput((uint)batch.Length, batch, Marshal.SizeOf<Win32Interop.INPUT>());
    }

    private static void SendMouseBatch(Win32Interop.INPUT[] batch) =>
        Win32Interop.SendInput((uint)batch.Length, batch, Marshal.SizeOf<Win32Interop.INPUT>());

    private static void SendVirtualKeyTap(ushort vk)
    {
        uint ext = ExtendedKeys.Contains(vk) ? Win32Interop.KEYEVENTF_EXTENDEDKEY : 0;
        Win32Interop.INPUT[] batch =
        [
            new()
            {
                type = Win32Interop.INPUT_KEYBOARD,
                U = new Win32Interop.InputUnion
                {
                    ki = new Win32Interop.KEYBDINPUT { wVk = vk, dwFlags = ext, dwExtraInfo = Win32Interop.SyntheticInputMarker }
                }
            },
            new()
            {
                type = Win32Interop.INPUT_KEYBOARD,
                U = new Win32Interop.InputUnion
                {
                    ki = new Win32Interop.KEYBDINPUT { wVk = vk, dwFlags = ext | Win32Interop.KEYEVENTF_KEYUP, dwExtraInfo = Win32Interop.SyntheticInputMarker }
                }
            }
        ];
        Win32Interop.SendInput(2, batch, Marshal.SizeOf<Win32Interop.INPUT>());
    }

    private static void SendVirtualKey(ushort vk, bool keyUp)
    {
        uint flags = keyUp ? Win32Interop.KEYEVENTF_KEYUP : 0;
        if (ExtendedKeys.Contains(vk))
        {
            flags |= Win32Interop.KEYEVENTF_EXTENDEDKEY;
        }

        var input = new Win32Interop.INPUT
        {
            type = Win32Interop.INPUT_KEYBOARD,
            U = new Win32Interop.InputUnion
            {
                ki = new Win32Interop.KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = flags,
                    dwExtraInfo = Win32Interop.SyntheticInputMarker
                }
            }
        };

        Win32Interop.SendInput(1, [input], Marshal.SizeOf<Win32Interop.INPUT>());
    }

    private static bool TryResolveVirtualKey(string rawKey, out ushort vk)
    {
        string trimmed = rawKey.Trim();
        if (KeyMap.TryGetValue(trimmed, out vk))
        {
            return true;
        }

        if (trimmed.Length == 1)
        {
            char upper = char.ToUpperInvariant(trimmed[0]);
            if (upper is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = upper;
                return true;
            }
        }

        vk = 0;
        return false;
    }
}
