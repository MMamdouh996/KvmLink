using KvmLink.Agent.Native;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Protocol;
using static KvmLink.Agent.Native.Win32;

namespace KvmLink.Agent.Slave;

/// <summary>
/// Applies the master's input on a PC and notices when the cursor leaves through an exit edge.
/// Tracks pressed keys and buttons so everything can be released when control leaves.
/// </summary>
internal sealed class Injector : IDisposable
{
    private const int ResyncThreshold = 64;
    private readonly IInputSink _sink;

    // ---- state touched only inside _sink.Post ----
    private bool _active;
    private EdgeSet _exits;
    private uint _epoch, _seq;
    private int _totalX, _totalY;
    private POINT _pos;
    private readonly Dictionary<ushort, (ushort Scan, bool Ext)> _keys = new();
    private readonly HashSet<MouseBtn> _buttons = new();

    /// <summary>Raised (inside Post) when the cursor leaves through an exit edge.</summary>
    public event Action<ReturnControlMsg>? ReturnRequested;

    public Injector(IInputSink sink) => _sink = sink;

    public void Activate(ActivateMsg m) => _sink.Post(() =>
    {
        _active = true;
        _exits = m.Exits;
        _epoch = m.Epoch;
        _seq = 0;
        _totalX = _totalY = 0;
        MoveTo(_sink.Layout.PointOnEdge(m.Edge, m.Ratio, inset: 2));
        Log.Info($"Activated (entry {m.Edge}, exits {m.Exits}) at {_pos}");
    });

    public void SetExits(EdgeSet exits) => _sink.Post(() => _exits = exits);

    public void Deactivate() => _sink.Post(() =>
    {
        _active = false;
        ReleaseAllCore();
    });

    public void Move(MouseMoveMsg m) => _sink.Post(() =>
    {
        if (!_active || m.Epoch != _epoch || m.Seq <= _seq) return; // stale or repeated
        int dx = m.TotalX - _totalX, dy = m.TotalY - _totalY;
        (_seq, _totalX, _totalY) = (m.Seq, m.TotalX, m.TotalY);
        if (dx == 0 && dy == 0) return;

        // If something else moved the cursor (the slave's own mouse, a desktop switch), continue from there.
        if (_sink.Cursor is { } cur && (Math.Abs(cur.X - _pos.X) > ResyncThreshold || Math.Abs(cur.Y - _pos.Y) > ResyncThreshold))
            _pos = cur;

        var layout = _sink.Layout;
        var next = new POINT(_pos.X + dx, _pos.Y + dy);

        // Never leave while dragging something.
        if (_buttons.Count == 0)
        {
            foreach (var edge in ScreenEdgeExtensions.All)
            {
                if (!_exits.Contains(edge) || !layout.Reaches(edge, _pos, next, beyond: true)) continue;
                _active = false;
                ReleaseAllCore();
                Log.Info($"Cursor left through the {edge} edge");
                ReturnRequested?.Invoke(new ReturnControlMsg(edge, layout.RatioAlong(edge, _pos), _epoch));
                return;
            }
        }
        MoveTo(layout.Clamp(next));
    });

    /// <summary>Mouse mirroring; works without an activation.</summary>
    public void MoveToFraction(MousePositionMsg m) => _sink.Post(() => MoveTo(_sink.Layout.FromFraction(m.X, m.Y)));

    public void Button(MouseBtn btn, bool down) => _sink.Post(() =>
    {
        if (btn is < MouseBtn.Left or > MouseBtn.X2) return;
        if (!down && !_buttons.Remove(btn)) return; // was already released
        if (down) _buttons.Add(btn);
        _sink.Button(btn, down);
    });

    public void Wheel(int delta, bool horizontal) => _sink.Post(() => _sink.Wheel(delta, horizontal));

    public void Key(KeyMsg m) => _sink.Post(() =>
    {
        _sink.Key(m.Vk, m.Scan, m.Extended, m.Down);
        if (m.Down) _keys[m.Vk] = (m.Scan, m.Extended); else _keys.Remove(m.Vk);
    });

    public void Text(string text) => _sink.Post(() =>
    {
        foreach (var c in text) { _sink.Char(c, true); _sink.Char(c, false); }
    });

    public void ReleaseAll() => _sink.Post(ReleaseAllCore);

    public void Lock() => _sink.Post(() =>
    {
        ReleaseAllCore();
        _sink.Lock();
    });

    private void ReleaseAllCore()
    {
        foreach (var (vk, (scan, ext)) in _keys) _sink.Key(vk, scan, ext, down: false);
        _keys.Clear();
        foreach (var b in _buttons) _sink.Button(b, down: false);
        _buttons.Clear();
    }

    private void MoveTo(POINT p)
    {
        _pos = p;
        _sink.MoveTo(p);
    }

    public void Dispose()
    {
        // The sink finishes everything that is already queued before its thread ends.
        ReleaseAll();
        _sink.Dispose();
    }
}
