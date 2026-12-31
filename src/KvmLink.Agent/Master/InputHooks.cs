using System.Runtime.InteropServices;
using KvmLink.Agent.Native;
using KvmLink.Core.Diagnostics;
using static KvmLink.Agent.Native.Win32;

namespace KvmLink.Agent.Master;

internal delegate bool KeyHandler(in KBDLLHOOKSTRUCT k, bool down);
internal delegate bool MouseHandler(int message, in MSLLHOOKSTRUCT m);

/// <summary>
/// Global low-level keyboard + mouse hooks on a dedicated message-loop thread.
/// The callbacks return true to swallow the event (it then never reaches the master's apps).
/// Callbacks must be fast: Windows silently removes hooks that exceed LowLevelHooksTimeout.
/// CheckAlive() notices that and installs them again.
/// </summary>
internal sealed class InputHooks : IDisposable
{
    private const int WM_REINSTALL = WM_APP + 1;
    private const int SilenceMs = 2000, ReinstallPauseMs = 15_000;

    private readonly KeyHandler _onKey;
    private readonly MouseHandler _onMouse;
    private readonly HookProc _kbProc, _msProc; // keep delegates alive
    private IntPtr _kbHook, _msHook;
    private Thread? _thread;
    private uint _threadId;
    private readonly ManualResetEventSlim _started = new();
    private volatile int _lastCall = Environment.TickCount;
    private int _lastReinstall = Environment.TickCount;

    public bool Installed { get; private set; }

    public InputHooks(KeyHandler onKey, MouseHandler onMouse)
    {
        _onKey = onKey;
        _onMouse = onMouse;
        _kbProc = KeyboardProc;
        _msProc = MouseProc;
    }

    public void Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "InputHooks" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Priority = ThreadPriority.Highest;
        _thread.Start();
        _started.Wait(5000);
    }

    /// <summary>
    /// Call regularly while the normal desktop is shown. If Windows saw input recently but the hooks did not, they are gone.
    /// (Touch and pen input also looks like that; reinstalling then is harmless.)
    /// </summary>
    public void CheckAlive()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return;
        int now = Environment.TickCount;
        if (unchecked((int)info.dwTime - _lastCall) < SilenceMs || unchecked(now - _lastReinstall) < ReinstallPauseMs) return;
        _lastReinstall = now;
        PostThreadMessage(_threadId, WM_REINSTALL, IntPtr.Zero, IntPtr.Zero);
    }

    private void Install()
    {
        var hMod = GetModuleHandle(null);
        _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, hMod, 0);
        int kbError = Marshal.GetLastWin32Error();
        _msHook = SetWindowsHookEx(WH_MOUSE_LL, _msProc, hMod, 0);
        int msError = Marshal.GetLastWin32Error();
        Installed = _kbHook != IntPtr.Zero && _msHook != IntPtr.Zero;
        if (!Installed) Log.Error($"Failed to install hooks (keyboard {(_kbHook == IntPtr.Zero ? kbError : 0)}, mouse {(_msHook == IntPtr.Zero ? msError : 0)})");
    }

    private void Uninstall()
    {
        if (_kbHook != IntPtr.Zero) UnhookWindowsHookEx(_kbHook);
        if (_msHook != IntPtr.Zero) UnhookWindowsHookEx(_msHook);
        _kbHook = _msHook = IntPtr.Zero;
        Installed = false;
    }

    private void Loop()
    {
        _threadId = GetCurrentThreadId();
        Install();
        if (Installed) Log.Info("Keyboard and mouse hooks installed");
        _started.Set();

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0) // hooks are dispatched inside GetMessage
        {
            if (msg.message != WM_REINSTALL) continue;
            Uninstall();
            Install();
            Log.Info("Hooks installed again (Windows had stopped calling them)");
        }
        Uninstall();
        Log.Info("Hooks removed");
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        _lastCall = Environment.TickCount;
        if (nCode >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool down = (int)wParam is WM_KEYDOWN or WM_SYSKEYDOWN;
            try
            {
                if (_onKey(in k, down)) return new IntPtr(1);
            }
            catch (Exception ex) { Log.Error("Key hook error", ex); }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        _lastCall = Environment.TickCount;
        if (nCode >= 0)
        {
            var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            try
            {
                if (_onMouse((int)wParam, in m)) return new IntPtr(1);
            }
            catch (Exception ex) { Log.Error("Mouse hook error", ex); }
        }
        return CallNextHookEx(_msHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(2000);
    }
}
