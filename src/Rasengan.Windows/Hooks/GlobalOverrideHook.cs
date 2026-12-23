using System.Diagnostics;
using System.Runtime.InteropServices;
using Rasengan.Windows.Native;

namespace Rasengan.Windows.Hooks;

/// <summary>
/// Global keyboard hotkey hook for dedicated Rasengan controls only:
/// - Ctrl+Alt+Space (hold): Manual Push-to-Talk fallback
/// - Ctrl+Shift+Escape: Explicit Emergency Stop
/// - Ctrl+Shift+Space: Open Settings
/// Ordinary user mouse movement, clicks, typing, and plain Escape never pause or interrupt Rasengan.
/// </summary>
public sealed class GlobalOverrideHook : IDisposable
{
    private const uint VK_ESCAPE = 0x1B;
    private const uint VK_SPACE = 0x20;
    private const uint VK_C = 0x43;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const uint VK_LCONTROL = 0xA2;
    private const uint VK_RCONTROL = 0xA3;
    private const uint VK_LMENU = 0xA4;
    private const uint VK_RMENU = 0xA5;

    private readonly Win32Interop.LowLevelHookProc _keyboardProc;

    private nint _keyboardHook;
    private DateTimeOffset _lastHotkeyTrigger = DateTimeOffset.MinValue;
    private bool _pttHeld;
    private bool _disposed;

    public event Action? EmergencyStopRequested;
    public event Action? SummonHotkeyPressed;
    public event Action? ChatInputHotkeyPressed;
    public event Action? PushToTalkPressed;
    public event Action? PushToTalkReleased;

    public bool IsAgentActing { get; set; }

    public GlobalOverrideHook()
    {
        _keyboardProc = KeyboardHookCallback;
    }

    public void Install()
    {
        if (_keyboardHook != nint.Zero)
        {
            return;
        }

        using Process curProcess = Process.GetCurrentProcess();
        using ProcessModule? curModule = curProcess.MainModule;
        nint modHandle = Win32Interop.GetModuleHandle(curModule?.ModuleName);

        _keyboardHook = Win32Interop.SetWindowsHookEx(Win32Interop.WH_KEYBOARD_LL, _keyboardProc, modHandle, 0);
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            bool isKeyDown = wParam == Win32Interop.WM_KEYDOWN || wParam == Win32Interop.WM_SYSKEYDOWN;
            bool isKeyUp = wParam == Win32Interop.WM_KEYUP || wParam == Win32Interop.WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                var hookData = Marshal.PtrToStructure<Win32Interop.KBDLLHOOKSTRUCT>(lParam);
                bool isSynthetic = hookData.dwExtraInfo == Win32Interop.SyntheticInputMarker ||
                                   (hookData.flags & Win32Interop.LLMHF_INJECTED) != 0;

                if (!isSynthetic)
                {
                    if (isKeyDown)
                    {
                        bool ctrlDown = (Win32Interop.GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                        bool shiftDown = (Win32Interop.GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                        bool altDown = (Win32Interop.GetAsyncKeyState(VK_MENU) & 0x8000) != 0;

                        if (ctrlDown && altDown && !shiftDown && hookData.vkCode == VK_SPACE)
                        {
                            if (!_pttHeld)
                            {
                                _pttHeld = true;
                                ThreadPool.QueueUserWorkItem(_ => PushToTalkPressed?.Invoke());
                            }
                        }
                        else if (ctrlDown && altDown && !shiftDown && hookData.vkCode == VK_C)
                        {
                            DateTimeOffset now = DateTimeOffset.UtcNow;
                            if ((now - _lastHotkeyTrigger).TotalMilliseconds > 300)
                            {
                                _lastHotkeyTrigger = now;
                                ThreadPool.QueueUserWorkItem(_ => ChatInputHotkeyPressed?.Invoke());
                            }
                        }
                        else if (ctrlDown && shiftDown)
                        {
                            DateTimeOffset now = DateTimeOffset.UtcNow;
                            if ((now - _lastHotkeyTrigger).TotalMilliseconds > 300)
                            {
                                if (hookData.vkCode == VK_ESCAPE)
                                {
                                    _lastHotkeyTrigger = now;
                                    ThreadPool.QueueUserWorkItem(_ => EmergencyStopRequested?.Invoke());
                                }
                                else if (hookData.vkCode == VK_SPACE)
                                {
                                    _lastHotkeyTrigger = now;
                                    ThreadPool.QueueUserWorkItem(_ => SummonHotkeyPressed?.Invoke());
                                }
                            }
                        }
                    }
                    else if (isKeyUp && _pttHeld)
                    {
                        if (hookData.vkCode is VK_SPACE or (uint)VK_CONTROL or VK_LCONTROL or VK_RCONTROL or (uint)VK_MENU or VK_LMENU or VK_RMENU)
                        {
                            _pttHeld = false;
                            ThreadPool.QueueUserWorkItem(_ => PushToTalkReleased?.Invoke());
                        }
                    }
                }
            }
        }

        return Win32Interop.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_keyboardHook != nint.Zero)
        {
            Win32Interop.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = nint.Zero;
        }
    }
}
