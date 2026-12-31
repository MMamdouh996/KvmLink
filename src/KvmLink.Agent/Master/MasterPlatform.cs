using KvmLink.Agent.Native;
using static KvmLink.Agent.Native.Win32;

namespace KvmLink.Agent.Master;

/// <summary>Everything the master needs from Windows. Separate from the switching logic, so that can be tested without touching real input.</summary>
internal interface IMasterPlatform : IDisposable
{
    ScreenLayout Layout { get; }
    POINT? Cursor { get; }
    /// <summary>Injects on this PC (macros). Our own hooks ignore what comes from here.</summary>
    IInputSink Local { get; }
    void SetCursor(POINT p);
    void ShowCursor(bool visible);
    /// <returns>False when Windows refused the hooks.</returns>
    bool StartHooks(KeyHandler onKey, MouseHandler onMouse);
    void StopHooks();
    void CheckHooks();
    /// <summary>Desktop that receives input ("Default", "Winlogon"...), or null when it may not be opened.</summary>
    string? InputDesktopName();
}

internal sealed class WindowsMasterPlatform : IMasterPlatform
{
    private readonly ScreenLayoutCache _screens = new();
    private readonly WindowsInputSink _local = new("MasterInput");
    private readonly CursorHider _hider = new();
    private InputHooks? _hooks;

    public ScreenLayout Layout => _screens.Current;
    public POINT? Cursor => GetCursorPos(out var p) ? p : null;
    public IInputSink Local => _local;
    public void SetCursor(POINT p) => _local.Post(() => SetCursorPos(p.X, p.Y));
    public void ShowCursor(bool visible) => _hider.Show(visible);

    public bool StartHooks(KeyHandler onKey, MouseHandler onMouse)
    {
        _hooks = new InputHooks(onKey, onMouse);
        _hooks.Start();
        return _hooks.Installed;
    }

    public void StopHooks() { _hooks?.Dispose(); _hooks = null; }
    public void CheckHooks() => _hooks?.CheckAlive();
    public string? InputDesktopName() => DesktopThread.InputDesktopName();

    public void Dispose()
    {
        StopHooks();
        _hider.Dispose();
        _local.Dispose();
    }
}
