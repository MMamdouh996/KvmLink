using System.Collections.Concurrent;
using KvmLink.Core.Diagnostics;

namespace KvmLink.Agent.Native;

/// <summary>Hides and shows the system cursor. Has its own thread because the magnification library is bound to the thread that initialised it.</summary>
internal sealed class CursorHider : IDisposable
{
    private readonly BlockingCollection<bool> _queue = new();
    private readonly Thread _thread;

    public CursorHider()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "CursorHider" };
        _thread.Start();
    }

    public void Show(bool visible)
    {
        try { _queue.Add(visible); } catch (InvalidOperationException) { /* shutting down */ }
    }

    private void Run()
    {
        bool ready = false, visible = true;
        try
        {
            foreach (var want in _queue.GetConsumingEnumerable())
            {
                if (want == visible) continue;
                if (!ready && !(ready = Win32.MagInitialize())) { Log.Warn("The cursor cannot be hidden on this PC"); continue; }
                if (Win32.MagShowSystemCursor(want)) visible = want;
            }
            if (!visible) Win32.MagShowSystemCursor(true);
            if (ready) Win32.MagUninitialize();
        }
        catch (Exception ex) { Log.Error("Cursor hiding failed", ex); }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(1000);
    }
}
