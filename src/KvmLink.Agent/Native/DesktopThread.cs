using System.Collections.Concurrent;
using KvmLink.Core.Diagnostics;

namespace KvmLink.Agent.Native;

/// <summary>
/// A dedicated thread that always attaches itself to the *current input desktop* (Default, Winlogon, Screen-saver)
/// before running each queued action. This is what lets SendInput/SetCursorPos work on the lock screen,
/// UAC prompts and the Ctrl+Alt+Del screen when the agent runs as SYSTEM (launched by the service).
/// The thread owns no windows or hooks, which is a requirement of SetThreadDesktop.
/// </summary>
internal sealed class DesktopThread : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private IntPtr _currentDesk;
    private string? _currentName;

    public DesktopThread(string name)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    public void Post(Action action)
    {
        try { _queue.Add(action); } catch (InvalidOperationException) { /* shutting down */ }
    }

    private void Run()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try
            {
                SyncToInputDesktop();
                action();
            }
            catch (Exception ex) { Log.Error("Desktop thread action failed", ex); }
        }
        if (_currentDesk != IntPtr.Zero) Win32.CloseDesktop(_currentDesk);
    }

    private void SyncToInputDesktop()
    {
        var h = Win32.OpenInputDesktop(0, false, Win32.MAXIMUM_ALLOWED);
        if (h == IntPtr.Zero) return; // no access (not SYSTEM): stay where we are
        var name = Win32.GetDesktopName(h);
        if (name == _currentName) { Win32.CloseDesktop(h); return; }

        if (Win32.SetThreadDesktop(h))
        {
            if (_currentDesk != IntPtr.Zero) Win32.CloseDesktop(_currentDesk);
            _currentDesk = h;
            _currentName = name;
            Log.Info($"Input thread switched to desktop '{name}'");
        }
        else
        {
            Win32.CloseDesktop(h);
        }
    }

    /// <summary>Name of the desktop currently receiving input, or null if we cannot open it (secure desktop without SYSTEM rights).</summary>
    public static string? InputDesktopName()
    {
        var h = Win32.OpenInputDesktop(0, false, Win32.MAXIMUM_ALLOWED);
        if (h == IntPtr.Zero) return null;
        try { return Win32.GetDesktopName(h); }
        finally { Win32.CloseDesktop(h); }
    }

    /// <summary>Finishes what is already queued, then ends the thread.</summary>
    public void Dispose()
    {
        _queue.CompleteAdding();
        if (Thread.CurrentThread != _thread) _thread.Join(1000);
    }
}
