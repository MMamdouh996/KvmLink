using KvmLink.Agent.Native;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Input;
using KvmLink.Core.Protocol;
using static KvmLink.Agent.Native.Win32;

namespace KvmLink.Agent.Master;

/// <summary>
/// Master role: captures the local keyboard/mouse with low-level hooks, decides when control moves to a slave
/// (screen edge or hotkey) and when it comes back (slave edge, hotkey, Ctrl+Alt+Del, secure desktop, disconnect).
///
/// While a slave is active, the master's cursor is parked (and hidden) at the centre of the return monitor and every mouse
/// move is converted to a relative delta and swallowed. Keys pressed before the switch keep going to the master
/// until released, so modifiers never get stuck on either side.
///
/// Slaves can sit next to other slaves. The master is connected to all of them and always decides who is next:
/// a slave only reports through which edge the cursor left.
/// </summary>
internal sealed class MasterController : IAgentRole
{
    private const int EdgeReturnInset = 2;
    private const int VK_PACKET = 0xE7;      // Unicode character injected by another program, not a key
    private const uint AltGrFakeCtrl = 0x21D; // scan code of the Ctrl that Windows adds to AltGr by itself

    private readonly KvmConfig _cfg;
    private readonly MasterSettings _ms;
    private readonly IMasterPlatform _os;
    private readonly IClipPort _clip;
    private readonly List<SlaveLink> _links = new();
    private readonly List<(Hotkey Hotkey, SlaveLink Link)> _slaveHotkeys = new();
    private readonly List<(Hotkey? Hotkey, MacroEntry Macro, List<MacroStep> Steps)> _macros = new();
    private readonly Hotkey? _returnHotkey, _sasHotkey, _broadcastHotkey, _mirrorMouseHotkey, _lockHotkey;
    private readonly MacroPlayer _player = new();
    private readonly object _gate = new();

    // ---- state guarded by _gate ----
    private SlaveLink? _active;
    private POINT _park;
    private bool _parkPending;
    private bool _broadcast;   // keyboard mirroring
    private bool _mirrorMouse;
    private readonly HashSet<int> _modifiersDown = new();
    private readonly HashSet<int> _localKeys = new();
    private readonly HashSet<int> _swallowKeyUps = new();
    private readonly HashSet<MouseBtn> _localButtons = new();
    private ScreenEdge _edgeCandidate;
    private long _edgeSince;
    private string? _lastEvent, _error;
    private long _clipVersion;     // counts every copy, on any PC; 0 = nothing copied yet
    private byte[]? _remoteClip;   // content of the newest version when it came from a slave

    private volatile bool _recenterPending;
    private volatile bool _stopping;
    private Thread? _watcher;

    public event Action? StatusChanged;

    public MasterController(KvmConfig cfg, IMasterPlatform os, IClipPort clip)
    {
        _cfg = cfg;
        _ms = cfg.Master;
        _os = os;
        _clip = clip;
        _returnHotkey = ParseHotkey(_ms.ReturnHotkey, "ReturnHotkey");
        _sasHotkey = ParseHotkey(_ms.SendCtrlAltDelHotkey, "SendCtrlAltDelHotkey");
        _broadcastHotkey = ParseHotkey(_ms.BroadcastHotkey, "BroadcastHotkey");
        _lockHotkey = ParseHotkey(_ms.LockAllHotkey, "LockAllHotkey");
        _mirrorMouseHotkey = ParseHotkey(_ms.MirrorMouseHotkey, "MirrorMouseHotkey");

        foreach (var entry in _ms.Slaves.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Host)))
        {
            var link = new SlaveLink(entry, cfg);
            link.MessageReceived += OnSlaveMessage;
            link.ClipReceived += OnSlaveClip;
            link.ConnectionChanged += OnSlaveConnectionChanged;
            _links.Add(link);
            if (ParseHotkey(entry.Hotkey, $"hotkey of '{entry.Name}'") is { } hk) _slaveHotkeys.Add((hk, link));
        }
        foreach (var link in _links.Where(l => !string.IsNullOrWhiteSpace(l.Entry.AttachedTo)))
        {
            link.Parent = FindLink(link.Entry.AttachedTo);
            if (link.Parent is null) Log.Warn($"'{link.Entry.Name}' is next to '{link.Entry.AttachedTo}', which is missing or switched off; it is only reachable by hotkey.");
            else if (ConfigValidator.HasCycle(_ms.Slaves, link.Entry)) { Log.Warn($"'{link.Entry.Name}' is part of a circle; placing it next to the master."); link.Parent = null; }
        }

        foreach (var m in _ms.Macros)
        {
            try { _macros.Add((ParseHotkey(m.Hotkey, $"hotkey of macro '{m.Name}'"), m, MacroScript.Parse(m.Script))); }
            catch (FormatException ex) { Log.Warn($"Macro '{m.Name}' is ignored: {ex.Message}"); }
        }
    }

    public void Start()
    {
        Log.Info($"Master starting with {_links.Count} slave(s); return monitor = {_ms.ReturnMonitor}");
        if (!_cfg.HasUsableSecret)
        {
            _error = "No usable shared secret. Set the same secret (8 characters or more) on every PC.";
            Log.Error(_error);
            return;
        }
        foreach (var l in _links) l.Start();
        if (!_os.StartHooks(OnKey, OnMouse)) _error = "Windows refused the keyboard and mouse hooks. See the log.";
        _watcher = new Thread(WatchDesktops) { IsBackground = true, Name = "DesktopWatcher" };
        _watcher.Start();
    }

    // =====================================================================================
    // Keyboard
    // =====================================================================================
    internal bool OnKey(in KBDLLHOOKSTRUCT k, bool down)
    {
        if (k.dwExtraInfo == KvmLinkExtraInfo || k.vkCode == VK_PACKET) return false;
        int vk = (int)k.vkCode;

        lock (_gate)
        {
            // The slave's Windows adds this Ctrl by itself when it receives AltGr.
            if (k.scanCode == AltGrFakeCtrl) return _active is not null && !_broadcast;

            if (IsModifier(vk))
            {
                bool before = EdgeKeyHeld();
                if (down) _modifiersDown.Add(vk); else _modifiersDown.Remove(vk);
                // The slave does not know which keys are held here, so it is told when its edges open and close.
                if (_active is not null && before != EdgeKeyHeld()) _active.Send(new SetExitsMsg(ExitsOf(_active)));
            }

            if (down)
            {
                if (_swallowKeyUps.Contains(vk)) return true; // auto-repeat of a hotkey
                var mods = CurrentMods();
                // --- Custom feature: Ctrl+Alt+Del brings keyboard & mouse home, cursor centred on the return monitor.
                if (_active is not null && _ms.ReturnOnCtrlAltDel && vk == Hotkey.VkDelete && mods.HasFlag(Mods.Ctrl | Mods.Alt))
                {
                    ReturnToMasterLocked("Ctrl+Alt+Del", recenter: true);
                    return false; // Windows handles the real one on the master
                }
                if (HandleHotkeyLocked(vk, mods))
                {
                    _swallowKeyUps.Add(vk);
                    return true;
                }
            }
            else if (_swallowKeyUps.Remove(vk)) return true;

            // --- Routing
            var msg = new KeyMsg((ushort)vk, (ushort)k.scanCode, (k.flags & LLKHF_EXTENDED) != 0, down);
            if (_broadcast)
            {
                if (down) _localKeys.Add(vk); else _localKeys.Remove(vk);
                foreach (var l in _links) l.Send(msg);
                return false; // the master types along
            }
            if (down)
            {
                if (_active is null || _localKeys.Contains(vk)) { _localKeys.Add(vk); return false; }
                _active.Send(msg);
                return true;
            }
            if (_localKeys.Remove(vk) || _active is null) return false;
            _active.Send(msg);
            return true;
        }
    }

    private bool HandleHotkeyLocked(int vk, Mods mods)
    {
        if (_active is not null && _returnHotkey?.Matches(vk, mods) == true)
        {
            ReturnToMasterLocked("return hotkey");
            return true;
        }
        if (_active is not null && _sasHotkey?.Matches(vk, mods) == true)
        {
            SendSasLocked();
            return true;
        }
        if (_broadcastHotkey?.Matches(vk, mods) == true)
        {
            SetBroadcastLocked(!_broadcast);
            return true;
        }
        if (_mirrorMouseHotkey?.Matches(vk, mods) == true)
        {
            SetMirrorMouseLocked(!_mirrorMouse);
            return true;
        }
        if (_lockHotkey?.Matches(vk, mods) == true)
        {
            LockAllLocked();
            return true;
        }
        foreach (var (hk, link) in _slaveHotkeys)
        {
            if (!hk.Matches(vk, mods)) continue;
            JumpToLocked(link);
            return true;
        }
        foreach (var (hk, macro, steps) in _macros)
        {
            if (hk?.Matches(vk, mods) != true) continue;
            PlayMacroLocked(macro, steps);
            return true;
        }
        return false;
    }

    // =====================================================================================
    // Mouse
    // =====================================================================================
    internal bool OnMouse(int message, in MSLLHOOKSTRUCT m)
    {
        if (m.dwExtraInfo == KvmLinkExtraInfo) return false;
        bool injected = (m.flags & LLMHF_INJECTED) != 0;

        lock (_gate)
        {
            var a = _active;
            if (_mirrorMouse && a is null) { MirrorMouseLocked(message, m, injected); return false; }
            switch (message)
            {
                case WM_MOUSEMOVE:
                    if (a is null) return !injected && CheckEdgeLocked(m.pt);
                    // Our own SetCursorPos comes through here too. Let it pass, or the cursor would never get parked.
                    if (_parkPending && m.pt.X == _park.X && m.pt.Y == _park.Y) { _parkPending = false; return false; }
                    if (injected) return true; // keep the parked cursor still
                    // Measure from where the cursor really is: the hook runs before it moves, and it may not have been parked yet.
                    var from = _os.Cursor ?? _park;
                    int dx = m.pt.X - from.X, dy = m.pt.Y - from.Y;
                    if (dx != 0 || dy != 0) a.Move(dx, dy);
                    return true;

                case WM_MOUSEWHEEL or WM_MOUSEHWHEEL:
                    if (a is null) return false;
                    a.Send(new MouseWheelMsg((short)(m.mouseData >> 16), message == WM_MOUSEHWHEEL));
                    return true;
            }

            var (btn, down) = MapButton(message, m.mouseData);
            if (btn == 0) return false;
            if (down)
            {
                if (a is null) { _localButtons.Add(btn); return false; }
                a.Send(new MouseButtonMsg(btn, true));
                return true;
            }
            if (_localButtons.Remove(btn) || a is null) return false;
            a.Send(new MouseButtonMsg(btn, false));
            return true;
        }
    }

    private bool CheckEdgeLocked(POINT pt)
    {
        // Never switch while dragging something on the master, or without the key that was asked for.
        if (_localButtons.Count > 0 || !EdgeKeyHeld()) { _edgeCandidate = ScreenEdge.None; return false; }

        var layout = _os.Layout;
        var from = _os.Cursor ?? pt;
        SlaveLink? link = null;
        foreach (var l in _links)
        {
            if (l.Parent is not null || !string.IsNullOrWhiteSpace(l.Entry.AttachedTo) && FindLink(l.Entry.AttachedTo) is null) continue;
            if (l.Entry.Edge == ScreenEdge.None || !l.IsConnected || !layout.Reaches(l.Entry.Edge, from, pt, beyond: false)) continue;
            link = l;
            break;
        }
        if (link is null) { _edgeCandidate = ScreenEdge.None; return false; }

        var edge = link.Entry.Edge;
        if (_ms.EdgeSwitchDelayMs > 0)
        {
            long now = Environment.TickCount64;
            if (_edgeCandidate != edge) { _edgeCandidate = edge; _edgeSince = now; return false; }
            if (now - _edgeSince < _ms.EdgeSwitchDelayMs) return false;
        }
        _edgeCandidate = ScreenEdge.None;
        SwitchToLocked(link, edge.Opposite(), layout.RatioAlong(edge, layout.Clamp(pt)));
        return true;
    }

    // =====================================================================================
    // Switching
    // =====================================================================================
    private SlaveLink? FindLink(string? name) => _links.FirstOrDefault(l => l.Entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private SlaveLink? ConnectedChild(SlaveLink of, ScreenEdge edge) =>
        _links.FirstOrDefault(l => l.Parent == of && l.Entry.Edge == edge && l.IsConnected);

    /// <summary>Edges of this slave that lead somewhere right now.</summary>
    private EdgeSet ExitsOf(SlaveLink link)
    {
        if (!EdgeKeyHeld()) return EdgeSet.None;
        var exits = link.Entry.Edge.Opposite().ToSet();
        foreach (var e in ScreenEdgeExtensions.All)
            if (ConnectedChild(link, e) is not null) exits |= e.ToSet();
        return exits;
    }

    private void SwitchToLocked(SlaveLink link, ScreenEdge entryEdge, float ratio)
    {
        SetMirrorMouseLocked(false); // the mouse can only be on one PC or on all of them
        bool fromMaster = _active is null;
        LeaveActiveLocked();
        _active = link;
        if (fromMaster)
        {
            // Park the cursor in the middle of a monitor so relative deltas are never clipped by a screen edge.
            _park = _os.Layout.ResolveMonitor(_ms.ReturnMonitor).Center;
            _parkPending = true;
            _recenterPending = false;
            if (_ms.HideCursor) _os.ShowCursor(false);
            _os.SetCursor(_park);
        }
        link.Activate(entryEdge, ratio, ExitsOf(link));
        PushClipLocked(link);
        SetEvent($"Controlling {link.Entry.Name}");
    }

    private void JumpToLocked(SlaveLink link)
    {
        if (link == _active) return;
        if (link.IsConnected) SwitchToLocked(link, ScreenEdge.None, 0.5f);
        else SetEvent($"{link.Entry.Name} is offline");
    }

    private void LeaveActiveLocked()
    {
        if (_active is not { } a) return;
        _active = null;
        a.Send(new ReleaseAllMsg());
        a.Send(new DeactivateMsg());
    }

    /// <param name="recenter">Keep re-centring the cursor across secure-desktop switches (Ctrl+Alt+Del / lock).</param>
    /// <param name="target">Where the cursor appears; null = centre of the return monitor.</param>
    private void ReturnToMasterLocked(string reason, bool recenter = false, POINT? target = null)
    {
        if (_active is null) return;
        LeaveActiveLocked();
        _parkPending = false;
        _edgeCandidate = ScreenEdge.None;
        _os.SetCursor(target ?? _os.Layout.ResolveMonitor(_ms.ReturnMonitor).Center);
        _os.ShowCursor(true);
        if (recenter) _recenterPending = true;
        SetEvent($"Back on master ({reason})");
    }

    private void OnSlaveMessage(SlaveLink link, Msg msg)
    {
        if (msg is not ReturnControlMsg r) return;
        lock (_gate)
        {
            if (_active != link || r.Epoch != link.Epoch) return; // control has moved on already

            if (ConnectedChild(link, r.Edge) is { } child) { SwitchToLocked(child, r.Edge.Opposite(), r.Ratio); return; }

            if (r.Edge == link.Entry.Edge.Opposite())
            {
                var back = link.Parent;
                while (back is { IsConnected: false }) back = back.Parent; // step over PCs that are offline
                if (back is not null) SwitchToLocked(back, link.Entry.Edge, r.Ratio);
                else ReturnToMasterLocked($"left {link.Entry.Name}", target: _os.Layout.PointOnEdge(link.Entry.Edge, r.Ratio, EdgeReturnInset));
                return;
            }
            // The neighbour went offline at this very moment: carry on where we were.
            link.Activate(r.Edge, r.Ratio, ExitsOf(link));
        }
    }

    private void OnSlaveConnectionChanged(SlaveLink link, bool connected)
    {
        lock (_gate)
        {
            link.ClipVersion = 0;
            if (!connected && _active == link) ReturnToMasterLocked($"{link.Entry.Name} disconnected");
            else if (_active is not null && link.Parent == _active) _active.Send(new SetExitsMsg(ExitsOf(_active)));
        }
        StatusChanged?.Invoke();
    }

    // =====================================================================================
    // Broadcast, macros, commands from the tray
    // =====================================================================================
    private void SetBroadcastLocked(bool on)
    {
        if (_broadcast == on) return;
        _broadcast = on;
        if (!on) foreach (var l in _links) l.Send(new ReleaseAllMsg());
        SetEvent(on ? "Mirror keyboard on: typing on all PCs" : "Mirror keyboard off");
    }

    /// <summary>Mouse mirroring happens on the master itself, so control comes home first.</summary>
    private void SetMirrorMouseLocked(bool on)
    {
        if (_mirrorMouse == on) return;
        if (on) ReturnToMasterLocked("mirror mouse");
        _mirrorMouse = on;
        if (!on) foreach (var l in _links) l.Send(new ReleaseAllMsg());
        SetEvent(on ? "Mirror mouse on: all PCs follow the mouse" : "Mirror mouse off");
    }

    /// <summary>Copies one mouse event to all slaves; the master handles it normally as well.</summary>
    private void MirrorMouseLocked(int message, in MSLLHOOKSTRUCT m, bool injected)
    {
        void All(Msg msg) { foreach (var l in _links) l.Send(msg); }

        if (message is WM_MOUSEWHEEL or WM_MOUSEHWHEEL) { All(new MouseWheelMsg((short)(m.mouseData >> 16), message == WM_MOUSEHWHEEL)); return; }
        var layout = _os.Layout;
        var (x, y) = layout.ToFraction(layout.Clamp(m.pt)); // the hook also reports places outside the screen
        var (btn, down) = MapButton(message, m.mouseData);
        if (btn == 0 && (message != WM_MOUSEMOVE || injected)) return;
        All(new MousePositionMsg(x, y)); // before a click too, so it always lands in the right place
        if (btn == 0) return;
        if (down) _localButtons.Add(btn); else _localButtons.Remove(btn);
        All(new MouseButtonMsg(btn, down));
    }

    private bool EdgeKeyHeld() => _ms.EdgeSwitchKey switch
    {
        EdgeKey.Ctrl => CurrentMods().HasFlag(Mods.Ctrl),
        EdgeKey.Alt => CurrentMods().HasFlag(Mods.Alt),
        EdgeKey.Shift => CurrentMods().HasFlag(Mods.Shift),
        _ => true,
    };

    private void LockAllLocked()
    {
        SetBroadcastLocked(false);
        SetMirrorMouseLocked(false);
        ReturnToMasterLocked("locking", recenter: true);
        foreach (var l in _links) l.Send(new LockMsg());
        _os.Local.Post(_os.Local.Lock);
        SetEvent("Locking all PCs");
    }

    private void SendSasLocked()
    {
        if (_active is null) return;
        Log.Info($"Sending Ctrl+Alt+Del to '{_active.Entry.Name}'");
        _active.Send(new SendSasMsg());
    }

    private void PlayMacroLocked(MacroEntry macro, List<MacroStep> steps)
    {
        bool local = false;
        var links = new List<SlaveLink>();
        switch (macro.Target.ToLowerInvariant())
        {
            case "active": if (_active is null) local = true; else links.Add(_active); break;
            case "all": local = true; links.AddRange(_links.Where(l => l.IsConnected)); break;
            case "master": local = true; break;
            default: if (FindLink(macro.Target) is { IsConnected: true } l1) links.Add(l1); break;
        }
        if (!local && links.Count == 0) { SetEvent($"Macro '{macro.Name}': {macro.Target} is offline"); return; }

        // The hotkey's own Ctrl/Alt are still held down; without this the macro would type Ctrl+Alt+letters.
        var targets = new List<Action<Msg>>();
        foreach (var l in links) { l.Send(new ReleaseAllMsg()); targets.Add(l.Send); }
        if (local)
        {
            foreach (var vk in _modifiersDown) InjectLocal(MacroScript.Key(vk, down: false));
            targets.Add(InjectLocal);
        }
        _player.Play(macro.Name, steps, targets);
    }

    private void InjectLocal(Msg msg) => _os.Local.Post(() =>
    {
        switch (msg)
        {
            case KeyMsg k: _os.Local.Key(k.Vk, k.Scan, k.Extended, k.Down); break;
            case TextMsg t: foreach (var c in t.Text) { _os.Local.Char(c, true); _os.Local.Char(c, false); } break;
        }
    });

    public void Execute(AgentCommand cmd)
    {
        lock (_gate)
        {
            switch (cmd.Name)
            {
                case AgentCommand.Home: ReturnToMasterLocked("tray menu"); break;
                case AgentCommand.Switch: if (FindLink(cmd.Arg) is { } link) JumpToLocked(link); break;
                case AgentCommand.Sas: SendSasLocked(); break;
                case AgentCommand.Broadcast: SetBroadcastLocked(!_broadcast); break;
                case AgentCommand.LockAll: LockAllLocked(); break;
                case AgentCommand.MirrorMouse: SetMirrorMouseLocked(!_mirrorMouse); break;
                case AgentCommand.Macro:
                    foreach (var (_, m, steps) in _macros.Where(x => x.Macro.Name.Equals(cmd.Arg, StringComparison.OrdinalIgnoreCase)).Take(1))
                        PlayMacroLocked(m, steps);
                    break;
                default: Log.Warn($"Unknown command '{cmd.Name}'"); break;
            }
        }
    }

    // =====================================================================================
    // Clipboard. A slave gets the newest content when control moves to it, not before.
    // =====================================================================================
    public void OnClipOffered()
    {
        if (!_cfg.Clipboard.Enabled) return;
        lock (_gate)
        {
            _clipVersion++;
            _remoteClip = null;
            if (_active is not null) PushClipLocked(_active);
        }
    }

    public void OnClipData(byte[] blob)
    {
        if (!_cfg.Clipboard.Enabled || blob.Length > _cfg.Clipboard.MaxBytes) return;
        lock (_gate)
        {
            if (_remoteClip is not null || _active is null) return; // overtaken by a newer copy, or already back home
            _active.ClipVersion = _clipVersion;
            _active.SendClip(blob);
        }
    }

    private void OnSlaveClip(SlaveLink link, byte[] blob)
    {
        lock (_gate)
        {
            link.ClipVersion = ++_clipVersion;
            _remoteClip = blob;
            if (_active is not null) PushClipLocked(_active);
        }
        _clip.Deliver(blob);
    }

    private void PushClipLocked(SlaveLink link)
    {
        if (!_cfg.Clipboard.Enabled || link.ClipVersion == _clipVersion) return;
        if (_remoteClip is null) { _clip.Request(); return; } // continues in OnClipData
        link.ClipVersion = _clipVersion;
        link.SendClip(_remoteClip);
    }

    // =====================================================================================
    // Secure desktop watcher (lock screen, UAC, Ctrl+Alt+Del screen)
    // =====================================================================================
    private void WatchDesktops()
    {
        string last = _os.InputDesktopName() ?? "(secure)";
        while (!_stopping)
        {
            Thread.Sleep(100);
            var name = _os.InputDesktopName() ?? "(secure)";
            bool isDefault = name.Equals("Default", StringComparison.OrdinalIgnoreCase);
            if (name == last)
            {
                if (isDefault) _os.CheckHooks();
                continue;
            }
            Log.Info($"Input desktop changed: {last} -> {name}");
            last = name;

            lock (_gate)
            {
                if (!isDefault)
                {
                    // Windows may take Ctrl+Alt+Del before our hook sees the Del key; the held Ctrl+Alt still give it away.
                    bool ctrlAltDel = _ms.ReturnOnCtrlAltDel && CurrentMods().HasFlag(Mods.Ctrl | Mods.Alt);
                    if (_ms.ReturnOnSecureDesktop || ctrlAltDel) ReturnToMasterLocked(ctrlAltDel ? "Ctrl+Alt+Del" : $"secure desktop '{name}'", recenter: true);
                    SetBroadcastLocked(false);
                    SetMirrorMouseLocked(false);
                }
                else
                {
                    // Key-ups on the secure desktop never reached our hooks: reset tracking.
                    _modifiersDown.Clear();
                    _localKeys.Clear();
                    _localButtons.Clear();
                    _swallowKeyUps.Clear();
                    _active?.Send(new ReleaseAllMsg());
                    _active?.Send(new SetExitsMsg(ExitsOf(_active)));
                }
                if (_recenterPending && _active is null) _os.SetCursor(_os.Layout.ResolveMonitor(_ms.ReturnMonitor).Center);
                if (isDefault) _recenterPending = false;
            }
        }
    }

    // =====================================================================================
    // Helpers
    // =====================================================================================
    private static (MouseBtn, bool) MapButton(int message, uint mouseData) => message switch
    {
        WM_LBUTTONDOWN => (MouseBtn.Left, true),
        WM_LBUTTONUP => (MouseBtn.Left, false),
        WM_RBUTTONDOWN => (MouseBtn.Right, true),
        WM_RBUTTONUP => (MouseBtn.Right, false),
        WM_MBUTTONDOWN => (MouseBtn.Middle, true),
        WM_MBUTTONUP => (MouseBtn.Middle, false),
        WM_XBUTTONDOWN => ((mouseData >> 16) == XBUTTON1 ? MouseBtn.X1 : MouseBtn.X2, true),
        WM_XBUTTONUP => ((mouseData >> 16) == XBUTTON1 ? MouseBtn.X1 : MouseBtn.X2, false),
        _ => (default(MouseBtn), false),
    };

    private static bool IsModifier(int vk) => vk is 0x10 or 0x11 or 0x12 or >= 0xA0 and <= 0xA5 or 0x5B or 0x5C;

    private Mods CurrentMods()
    {
        var m = Mods.None;
        foreach (var vk in _modifiersDown)
        {
            m |= vk switch
            {
                0x11 or 0xA2 or 0xA3 => Mods.Ctrl,
                0x12 or 0xA4 or 0xA5 => Mods.Alt,
                0x10 or 0xA0 or 0xA1 => Mods.Shift,
                0x5B or 0x5C => Mods.Win,
                _ => Mods.None,
            };
        }
        return m;
    }

    private static Hotkey? ParseHotkey(string? text, string what)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var hk = Hotkey.Parse(text);
        if (hk is null) Log.Warn($"Could not parse {what} '{text}'");
        return hk;
    }

    private void SetEvent(string text)
    {
        _lastEvent = text;
        Log.Info(text);
        ThreadPool.QueueUserWorkItem(_ => StatusChanged?.Invoke());
    }

    public AgentStatus GetStatus()
    {
        lock (_gate)
        {
            return new AgentStatus
            {
                Role = "Master",
                Active = _active?.Entry.Name,
                Broadcast = _broadcast,
                MirrorMouse = _mirrorMouse,
                LastEvent = _lastEvent,
                Error = _error,
                Macros = _macros.Select(m => m.Macro.Name).ToList(),
                Peers = _links.Select(l => new PeerStatus
                {
                    Name = l.Entry.Name,
                    Host = l.Entry.Host,
                    Connected = l.IsConnected,
                    LatencyMs = l.LatencyMs,
                    Udp = l.UdpActive,
                    Error = l.IsConnected ? null : l.LastError,
                }).ToList(),
            };
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _player.Dispose();
        bool wasActive;
        lock (_gate)
        {
            wasActive = _active is not null || _broadcast || _mirrorMouse;
            SetBroadcastLocked(false);
            SetMirrorMouseLocked(false);
            ReturnToMasterLocked("shutting down");
        }
        _os.StopHooks();
        if (wasActive) Thread.Sleep(150); // let ReleaseAll/Deactivate reach the slave
        foreach (var l in _links) l.Dispose();
        _watcher?.Join(500);
        _os.Dispose();
    }
}
