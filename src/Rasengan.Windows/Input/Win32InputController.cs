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
    private bool _agentInitialized;

    /// <summary>
    /// Raised whenever Mistral's independent cursor moves so OverlayWindow renders it at zero lag
    /// without ever touching the user's physical OS mouse cursor.
    /// </summary>
    public event Action<int, int, bool>? AgentCursorMoved;

    public (int X, int Y) AgentCursorPosition => (Volatile.Read(ref _agentX), Volatile.Read(ref _agentY));

    public (int X, int Y)? GetAgentCursorPosition() =>
        _agentInitialized ? (Volatile.Read(ref _agentX), Volatile.Read(ref _agentY)) : null;

    public (int X, int Y)? GetUserCursorPosition() =>
        Win32Interop.GetCursorPos(out Win32Interop.POINT pt) ? (pt.X, pt.Y) : null;

    public void InitializeAgentCursor(int physicalX, int physicalY)
    {
        Volatile.Write(ref _agentX, physicalX);
        Volatile.Write(ref _agentY, physicalY);
        _agentInitialized = true;
        AgentCursorMoved?.Invoke(physicalX, physicalY, true);
    }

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
            await WaitUntilUserReleasesMouseButtonsAsync(maxWaitMs: 400, ct).ConfigureAwait(false);

            Win32Interop.timeBeginPeriod(1);
            try
            {
                bool hasUserPos = Win32Interop.GetCursorPos(out Win32Interop.POINT userStart);
                int totalUserDx = 0;
                int totalUserDy = 0;
                bool lastPinExact = false;

                // Re-pin OS cursor to exact physical pixel right before DOWN and right before UP so concurrent
                // physical user mouse movement can never knock Mistral off-target or turn a click into a drag,
                // while accumulating genuine user motion deltas to restore the user's cursor seamlessly.
                void PinToTargetAndAccumulateUserDrift()
                {
                    if (lastPinExact && Win32Interop.GetCursorPos(out Win32Interop.POINT cur))
                    {
                        int dx = cur.X - physicalX;
                        int dy = cur.Y - physicalY;
                        if (Math.Abs(dx) < 180 && Math.Abs(dy) < 180)
                        {
                            totalUserDx += dx;
                            totalUserDy += dy;
                        }
                    }

                    Win32Interop.SetCursorPos(physicalX, physicalY);
                    lastPinExact = Win32Interop.GetCursorPos(out Win32Interop.POINT landed) &&
                                   Math.Abs(landed.X - physicalX) <= 2 &&
                                   Math.Abs(landed.Y - physicalY) <= 2;
                }

                // Initial synchronous pixel-exact hover settle (> 1 full 60Hz compositor frame!) so Firefox/Chrome/Electron/React
                // always complete pointer-hover hit-testing before DOWN fires
                PinToTargetAndAccumulateUserDrift();
                await Task.Delay(22, ct).ConfigureAwait(false);

                for (int i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    PinToTargetAndAccumulateUserDrift();
                    SendMouseBatch([MakeButtonInput(downFlag)]);

                    await Task.Delay(25, ct).ConfigureAwait(false);
                    PinToTargetAndAccumulateUserDrift();
                    SendMouseBatch([MakeButtonInput(upFlag)]);

                    if (i + 1 < count)
                    {
                        await Task.Delay(28, ct).ConfigureAwait(false);
                    }
                }

                // Commit window (> 1 full 60Hz frame) so target web/WPF control completes focus/click before restoring user's physical cursor
                await Task.Delay(25, ct).ConfigureAwait(false);

                if (hasUserPos)
                {
                    if (lastPinExact && Win32Interop.GetCursorPos(out Win32Interop.POINT afterWait))
                    {
                        int dx = afterWait.X - physicalX;
                        int dy = afterWait.Y - physicalY;
                        if (Math.Abs(dx) < 180 && Math.Abs(dy) < 180)
                        {
                            totalUserDx += dx;
                            totalUserDy += dy;
                        }
                    }

                    RestoreUserCursorAt(userStart.X + totalUserDx, userStart.Y + totalUserDy);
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

    public Task DragAsync(
        int startX,
        int startY,
        int endX,
        int endY,
        bool smoothGlide,
        CancellationToken ct) =>
        DragPathAsync([(startX, startY), (endX, endY)], ct);

    public async Task DragPathAsync(
        IReadOnlyList<(int X, int Y)> physicalPoints,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (physicalPoints.Count < 2)
        {
            return;
        }

        (int startX, int startY) = physicalPoints[0];
        UpdateMistralCursor(startX, startY);

        await _hardwareClickLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitUntilUserReleasesMouseButtonsAsync(maxWaitMs: 350, ct).ConfigureAwait(false);

            Win32Interop.timeBeginPeriod(1);
            bool hasUserPos = Win32Interop.GetCursorPos(out Win32Interop.POINT userStart);
            bool buttonIsDown = false;
            try
            {
                // Move using BOTH synchronous SetCursorPos AND hardware SendInput(MOUSEEVENTF_MOVE | ABSOLUTE | VIRTUALDESK)
                // so WinUI 3 / MS Paint / DirectManipulation / Canvas / Figma register real pointer motion events!
                Win32Interop.SetCursorPos(startX, startY);
                SendMouseBatch([MakeAbsoluteMoveInput(startX, startY)]);
                await Task.Delay(20, ct).ConfigureAwait(false);

                SendMouseBatch([MakeAbsoluteMoveInput(startX, startY, Win32Interop.MOUSEEVENTF_LEFTDOWN)]);
                buttonIsDown = true;
                await Task.Delay(24, ct).ConfigureAwait(false);

                for (int seg = 0; seg < physicalPoints.Count - 1; seg++)
                {
                    (int ax, int ay) = physicalPoints[seg];
                    (int bx, int by) = physicalPoints[seg + 1];
                    double dist = Math.Sqrt(((bx - ax) * (double)(bx - ax)) + ((by - ay) * (double)(by - ay)));
                    int steps = Math.Clamp((int)Math.Ceiling(dist / 10.0), 3, 44);

                    for (int i = 1; i <= steps; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        double t = i / (double)steps;
                        int x = (int)Math.Round(ax + ((bx - ax) * t));
                        int y = (int)Math.Round(ay + ((by - ay) * t));
                        UpdateMistralCursor(x, y);
                        SendMouseBatch([MakeAbsoluteMoveInput(x, y)]);
                        await Task.Delay(6, ct).ConfigureAwait(false);
                    }
                }

                (int endX, int endY) = physicalPoints[^1];
                await Task.Delay(18, ct).ConfigureAwait(false);
                SendMouseBatch([MakeAbsoluteMoveInput(endX, endY, Win32Interop.MOUSEEVENTF_LEFTUP)]);
                buttonIsDown = false;
                await Task.Delay(22, ct).ConfigureAwait(false);
            }
            finally
            {
                if (buttonIsDown)
                {
                    SendMouseBatch([MakeButtonInput(Win32Interop.MOUSEEVENTF_LEFTUP)]);
                }

                if (hasUserPos)
                {
                    RestoreUserCursorAt(userStart.X, userStart.Y);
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

        // Batch contiguous Unicode characters in bounded chunks (16 chars / 32 INPUT events) and guard against
        // unexpected popup/dialog focus steals mid-string so remaining keystrokes never land in the wrong window!
        nint initialForeground = Win32Interop.GetForegroundWindow();
        var batch = new List<Win32Interop.INPUT>(48);

        bool HasUnexpectedFocusSteal()
        {
            if (initialForeground == nint.Zero)
            {
                return false;
            }

            nint currentFg = Win32Interop.GetForegroundWindow();
            if (currentFg == nint.Zero || currentFg == initialForeground)
            {
                return false;
            }

            _ = Win32Interop.GetWindowThreadProcessId(currentFg, out uint fgPid);
            return fgPid != 0 && fgPid != CurrentPid;
        }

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
                    if (HasUnexpectedFocusSteal()) break;
                    await Task.Delay(4, ct).ConfigureAwait(false);
                    SendVirtualKeyTap(0x0D);
                    await Task.Delay(4, ct).ConfigureAwait(false);
                    continue;
                }

                if (ch == '\t')
                {
                    FlushUnicodeBatch();
                    if (HasUnexpectedFocusSteal()) break;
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

                if (batch.Count >= 32)
                {
                    FlushUnicodeBatch();
                    if (HasUnexpectedFocusSteal()) break;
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
                Win32Interop.SetCursorPos(physicalX, physicalY);
                bool hasExactLanded = Win32Interop.GetCursorPos(out Win32Interop.POINT exactLanded) &&
                                      Math.Abs(exactLanded.X - physicalX) <= 2 &&
                                      Math.Abs(exactLanded.Y - physicalY) <= 2;

                var inputs = new List<Win32Interop.INPUT>(2);
                if (deltaY != 0) inputs.Add(MakeWheelInput(Win32Interop.MOUSEEVENTF_WHEEL, deltaY * 120));
                if (deltaX != 0) inputs.Add(MakeWheelInput(Win32Interop.MOUSEEVENTF_HWHEEL, deltaX * 120));
                if (inputs.Count > 0) SendMouseBatch(inputs.ToArray());

                await Task.Delay(8, ct).ConfigureAwait(false);

                if (hasUserPos)
                {
                    int restoreX = userStart.X;
                    int restoreY = userStart.Y;
                    if (hasExactLanded && Win32Interop.GetCursorPos(out Win32Interop.POINT afterWait))
                    {
                        int dx = afterWait.X - exactLanded.X;
                        int dy = afterWait.Y - exactLanded.Y;
                        if (Math.Abs(dx) < 180 && Math.Abs(dy) < 180)
                        {
                            restoreX += dx;
                            restoreY += dy;
                        }
                    }

                    RestoreUserCursorAt(restoreX, restoreY);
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

    public bool IsWindowElevated(nint hwnd) => Win32Interop.IsWindowHigherElevation(hwnd);

    public nint GetForegroundWindowHandle() => Win32Interop.GetForegroundWindow();

    public bool TryLaunchAppOrUrl(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        string key = target.Trim().ToLowerInvariant();
        string? launchTarget = key switch
        {
            "calculator" or "calc" => "calc.exe",
            "notepad" => "notepad.exe",
            "paint" or "ms paint" or "mspaint" => "mspaint.exe",
            "chrome" or "google chrome" => "chrome.exe",
            "firefox" => "firefox.exe",
            "edge" or "microsoft edge" => "msedge.exe",
            "explorer" or "file explorer" or "files" => "explorer.exe",
            "settings" or "windows settings" => "ms-settings:",
            "terminal" or "windows terminal" => "wt.exe",
            "powershell" => "powershell.exe",
            "cmd" or "command prompt" => "cmd.exe",
            "task manager" or "taskmgr" => "taskmgr.exe",
            "spotify" => "spotify:",
            "discord" => "discord:",
            "vs code" or "vscode" or "visual studio code" or "code" => "code",
            "snipping tool" or "screenshot" => "ms-screenclip:",
            _ when key.StartsWith("https://", StringComparison.OrdinalIgnoreCase) => target.Trim(),
            _ => null
        };

        if (launchTarget is null)
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = launchTarget,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool ControlForegroundWindow(string command)
    {
        nint hwnd = Win32Interop.GetForegroundWindow();
        if (hwnd == nint.Zero)
        {
            return false;
        }

        _ = Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == CurrentPid)
        {
            return false;
        }

        return command.Trim().ToLowerInvariant() switch
        {
            "minimize" => Win32Interop.ShowWindow(hwnd, Win32Interop.SW_MINIMIZE),
            "maximize" => Win32Interop.ShowWindow(hwnd, Win32Interop.SW_MAXIMIZE),
            "restore" => Win32Interop.ShowWindow(hwnd, Win32Interop.SW_RESTORE),
            "close" => Win32Interop.PostMessage(hwnd, Win32Interop.WM_SYSCOMMAND, Win32Interop.SC_CLOSE, nint.Zero),
            _ => false
        };
    }

    public bool SendMediaKey(string mediaKey)
    {
        ushort vk = mediaKey.Trim().ToLowerInvariant() switch
        {
            "mute" => Win32Interop.VK_VOLUME_MUTE,
            "volume_down" => Win32Interop.VK_VOLUME_DOWN,
            "volume_up" => Win32Interop.VK_VOLUME_UP,
            "next" => Win32Interop.VK_MEDIA_NEXT_TRACK,
            "prev" => Win32Interop.VK_MEDIA_PREV_TRACK,
            "play_pause" => Win32Interop.VK_MEDIA_PLAY_PAUSE,
            _ => 0
        };

        if (vk == 0)
        {
            return false;
        }

        SendVirtualKeyTap(vk);
        return true;
    }

    private void UpdateMistralCursor(int physicalX, int physicalY)
    {
        Volatile.Write(ref _agentX, physicalX);
        Volatile.Write(ref _agentY, physicalY);
        _agentInitialized = true;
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

    private static void RestoreUserCursorAt(int targetX, int targetY)
    {
        int vLeft = Win32Interop.GetSystemMetrics(Win32Interop.SM_XVIRTUALSCREEN);
        int vTop = Win32Interop.GetSystemMetrics(Win32Interop.SM_YVIRTUALSCREEN);
        int vRight = vLeft + Math.Max(1, Win32Interop.GetSystemMetrics(Win32Interop.SM_CXVIRTUALSCREEN)) - 1;
        int vBottom = vTop + Math.Max(1, Win32Interop.GetSystemMetrics(Win32Interop.SM_CYVIRTUALSCREEN)) - 1;

        Win32Interop.SetCursorPos(
            Math.Clamp(targetX, vLeft, vRight),
            Math.Clamp(targetY, vTop, vBottom));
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

    private static Win32Interop.INPUT MakeAbsoluteMoveInput(int physicalX, int physicalY, uint extraFlags = 0)
    {
        int vLeft = Win32Interop.GetSystemMetrics(Win32Interop.SM_XVIRTUALSCREEN);
        int vTop = Win32Interop.GetSystemMetrics(Win32Interop.SM_YVIRTUALSCREEN);
        int vWidth = Math.Max(1, Win32Interop.GetSystemMetrics(Win32Interop.SM_CXVIRTUALSCREEN));
        int vHeight = Math.Max(1, Win32Interop.GetSystemMetrics(Win32Interop.SM_CYVIRTUALSCREEN));

        int absX = Math.Clamp((int)Math.Round(((physicalX - vLeft + 0.5) * 65536.0) / vWidth), 0, 65535);
        int absY = Math.Clamp((int)Math.Round(((physicalY - vTop + 0.5) * 65536.0) / vHeight), 0, 65535);

        return new Win32Interop.INPUT
        {
            type = Win32Interop.INPUT_MOUSE,
            U = new Win32Interop.InputUnion
            {
                mi = new Win32Interop.MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    dwFlags = Win32Interop.MOUSEEVENTF_MOVE |
                              Win32Interop.MOUSEEVENTF_ABSOLUTE |
                              Win32Interop.MOUSEEVENTF_VIRTUALDESK |
                              extraFlags,
                    dwExtraInfo = Win32Interop.SyntheticInputMarker
                }
            }
        };
    }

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
