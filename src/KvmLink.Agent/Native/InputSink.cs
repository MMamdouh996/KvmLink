using System.Runtime.InteropServices;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Protocol;
using static KvmLink.Agent.Native.Win32;

namespace KvmLink.Agent.Native;

/// <summary>Where injected input goes. Everything except Post() must be called from inside a posted action.</summary>
internal interface IInputSink : IDisposable
{
    void Post(Action action);
    ScreenLayout Layout { get; }
    POINT? Cursor { get; }
    void MoveTo(POINT p);
    void Button(MouseBtn btn, bool down);
    void Wheel(int delta, bool horizontal);
    void Key(ushort vk, ushort scan, bool extended, bool down);
    void Char(char c, bool down);
    /// <summary>Shows the lock screen.</summary>
    void Lock();
}

/// <summary>
/// Injects with SendInput. All work happens on a DesktopThread, so it follows the input desktop and keeps
/// working on the lock screen / UAC / Ctrl+Alt+Del screen when running as SYSTEM.
/// </summary>
internal sealed class WindowsInputSink(string threadName) : IInputSink
{
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();
    private readonly DesktopThread _desk = new(threadName);
    private readonly ScreenLayoutCache _screens = new();

    public void Post(Action action) => _desk.Post(action);
    public ScreenLayout Layout => _screens.Current;
    public POINT? Cursor => GetCursorPos(out var p) ? p : null;

    public void MoveTo(POINT p)
    {
        var vs = Layout.Virtual;
        int ax = (int)Math.Round((p.X - vs.Left) * 65535.0 / Math.Max(1, vs.Width - 1));
        int ay = (int)Math.Round((p.Y - vs.Top) * 65535.0 / Math.Max(1, vs.Height - 1));
        SendMouse(ax, ay, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
    }

    public void Button(MouseBtn btn, bool down)
    {
        uint flags = (btn, down) switch
        {
            (MouseBtn.Left, true) => MOUSEEVENTF_LEFTDOWN,
            (MouseBtn.Left, false) => MOUSEEVENTF_LEFTUP,
            (MouseBtn.Right, true) => MOUSEEVENTF_RIGHTDOWN,
            (MouseBtn.Right, false) => MOUSEEVENTF_RIGHTUP,
            (MouseBtn.Middle, true) => MOUSEEVENTF_MIDDLEDOWN,
            (MouseBtn.Middle, false) => MOUSEEVENTF_MIDDLEUP,
            (_, true) => MOUSEEVENTF_XDOWN,
            (_, false) => MOUSEEVENTF_XUP,
        };
        SendMouse(0, 0, btn switch { MouseBtn.X1 => XBUTTON1, MouseBtn.X2 => XBUTTON2, _ => 0 }, flags);
    }

    public void Wheel(int delta, bool horizontal) =>
        SendMouse(0, 0, unchecked((uint)delta), horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL);

    public void Key(ushort vk, ushort scan, bool extended, bool down)
    {
        const ushort VK_PAUSE = 0x13;
        var ki = new KEYBDINPUT();
        if (scan != 0 && vk != VK_PAUSE)
        {
            // Scan-code injection works in games/DirectInput and is layout independent.
            ki.wScan = scan;
            ki.dwFlags = KEYEVENTF_SCANCODE;
        }
        else
        {
            ki.wVk = vk;
            ki.wScan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        }
        if (extended) ki.dwFlags |= KEYEVENTF_EXTENDEDKEY;
        if (!down) ki.dwFlags |= KEYEVENTF_KEYUP;
        SendKeyboard(ki);
    }

    public void Char(char c, bool down) =>
        SendKeyboard(new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | (down ? 0 : KEYEVENTF_KEYUP) });

    public void Lock()
    {
        if (!LockWorkStation()) Log.Warn($"This PC could not be locked (error {Marshal.GetLastWin32Error()})");
    }

    private static void SendMouse(int dx, int dy, uint data, uint flags) => Send(new INPUT
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags, dwExtraInfo = KvmLinkExtraInfo } },
    });

    private static void SendKeyboard(KEYBDINPUT ki)
    {
        ki.dwExtraInfo = KvmLinkExtraInfo;
        Send(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = ki } });
    }

    private static void Send(INPUT input) => SendInput(1, new[] { input }, InputSize);

    public void Dispose() => _desk.Dispose();
}
