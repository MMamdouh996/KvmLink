using System.Net;
using System.Net.Sockets;
using KvmLink.Agent.Ipc;
using KvmLink.Agent.Native;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Net;
using KvmLink.Core.Protocol;

namespace KvmLink.Agent.Slave;

/// <summary>Slave role: listens for the master, injects its input, and hands control back at the exit edges.</summary>
internal sealed class SlaveController : IAgentRole
{
    /// <summary>The master pings every 2 seconds, so silence means that it is gone (power loss, unplugged cable).</summary>
    private static readonly TimeSpan MasterTimeout = TimeSpan.FromSeconds(10);
    /// <summary>Something copied just before the cursor left the slave still goes to the master.</summary>
    private const int ClipGraceMs = 3000;

    private readonly KvmConfig _cfg;
    private readonly IClipPort _clip;
    private readonly Injector _injector;
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<IPAddress> _allowed = new();
    private readonly SemaphoreSlim _handshakes = new(8);
    private readonly ClipSender _clipSender = new();
    private readonly object _gate = new();
    private Task? _listening;

    // ---- guarded by _gate ----
    private SecureChannel? _session;
    private bool _controlled;
    private long _controlledUntil = long.MinValue / 2;
    private string? _lastEvent, _error;

    public event Action? StatusChanged;

    public SlaveController(KvmConfig cfg, IInputSink sink, IClipPort clip)
    {
        _cfg = cfg;
        _clip = clip;
        foreach (var a in ConfigValidator.SplitList(cfg.Slave.AllowedMasters))
        {
            if (IPAddress.TryParse(a, out var ip)) _allowed.Add(ip);
            // Ignoring a typo could leave the list empty, which would mean "everyone".
            else { Log.Warn($"AllowedMasters: '{a}' is not an IP address and matches nobody"); _allowed.Add(IPAddress.None); }
        }
        _injector = new Injector(sink);
        _injector.ReturnRequested += OnReturnRequested;
    }

    public void Start()
    {
        if (!_cfg.HasUsableSecret)
        {
            SetError("No usable shared secret. Set the same secret (8 characters or more) on every PC. This PC accepts no connections until then.");
            return;
        }
        _listening = Task.WhenAll(Task.Run(() => ListenAsync(_cts.Token)), Task.Run(() => ReceiveUdpAsync(_cts.Token)));
    }

    // =====================================================================================
    // Network
    // =====================================================================================
    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpListener? listener = null;
            try
            {
                listener = TcpListener.Create(_cfg.Port); // IPv4 and IPv6
                listener.Start();
                SetError(null);
                Log.Info($"Slave listening on port {_cfg.Port}" + (_allowed.Count > 0 ? $" (allowed: {string.Join(", ", _allowed)})" : ""));
                while (true)
                {
                    var tcp = await listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleAsync(tcp, ct), CancellationToken.None);
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException ex)
            {
                SetError(ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? $"Port {_cfg.Port} is used by another program."
                    : $"Cannot listen on port {_cfg.Port}: {ex.Message}");
            }
            finally { listener?.Stop(); }
            try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { }
        }
    }

    private async Task ReceiveUdpAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var udp = Socket.OSSupportsIPv6
                    ? new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true }
                    : new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.Bind(new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, _cfg.Port));
                var buf = new byte[2048];
                while (true)
                {
                    int n = await udp.ReceiveAsync(buf.AsMemory(), ct);
                    SecureChannel? s;
                    lock (_gate) s = _session;
                    if (s?.Udp.Open(buf.AsSpan(0, n)) is MouseMoveMsg m) _injector.Move(m);
                }
            }
            catch (OperationCanceledException) { break; }
            // Without UDP the master simply keeps using TCP.
            catch (Exception ex) { Log.Warn($"UDP on port {_cfg.Port}: {ex.Message}"); }
            try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { }
        }
    }

    private async Task HandleAsync(TcpClient tcp, CancellationToken ct)
    {
        using var _ = tcp;
        SecureChannel ch;
        string ip = "?";
        try
        {
            tcp.NoDelay = true;
            var remote = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address;
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            ip = remote.ToString();
            if (_allowed.Count > 0 && !_allowed.Contains(remote)) { Log.Warn($"Rejected connection from {ip} (not in AllowedMasters)"); return; }
            if (!_handshakes.Wait(0)) return; // someone floods us with half-open connections
            try
            {
                using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hsCts.CancelAfter(TimeSpan.FromSeconds(5));
                ch = await SecureChannel.AcceptAsync(tcp, _cfg.SharedSecret, Environment.MachineName, hsCts.Token);
            }
            finally { _handshakes.Release(); }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log.Warn($"Handshake with {ip} failed: {ex.GetBaseException().Message}");
            return;
        }

        SecureChannel? old;
        lock (_gate) { old = _session; _session = ch; _controlled = false; }
        if (old is not null)
        {
            // Newest master wins. Let go of everything the old one was holding.
            Log.Warn($"'{ch.RemoteName}' takes over from '{old.RemoteName}'");
            _injector.Deactivate();
            old.Dispose();
        }
        SetEvent($"Master '{ch.RemoteName}' connected from {ip}");

        try
        {
            await ServeAsync(ch, ct);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log.Info($"Master connection closed: {ex.GetBaseException().Message}");
        }
        finally
        {
            bool wasCurrent;
            lock (_gate)
            {
                wasCurrent = _session == ch;
                if (wasCurrent) { _session = null; _controlled = false; }
            }
            ch.Dispose();
            if (wasCurrent) { _injector.Deactivate(); SetEvent("Master disconnected"); }
        }
    }

    private async Task ServeAsync(SecureChannel ch, CancellationToken ct)
    {
        var clip = new ClipAssembler(_cfg.Clipboard.MaxBytes);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            idle.CancelAfter(MasterTimeout);
            Msg msg;
            try { msg = await ch.ReceiveAsync(idle.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("the master stopped responding"); }

            lock (_gate) if (_session != ch) return; // another master took over
            switch (msg)
            {
                case ActivateMsg m: _injector.Activate(m); SetControlled(true); SetEvent($"Controlled by {ch.RemoteName}"); break;
                case SetExitsMsg m: _injector.SetExits(m.Exits); break;
                case DeactivateMsg: _injector.Deactivate(); if (SetControlled(false)) SetEvent("Idle"); break;
                case MouseMoveMsg m: _injector.Move(m); break;
                case MousePositionMsg m: _injector.MoveToFraction(m); break;
                case MouseButtonMsg m: _injector.Button(m.Button, m.Down); break;
                case MouseWheelMsg m: _injector.Wheel(m.Delta, m.Horizontal); break;
                case KeyMsg m: _injector.Key(m); break;
                case TextMsg m: _injector.Text(m.Text); break;
                case ReleaseAllMsg: _injector.ReleaseAll(); break;
                case SendSasMsg: _ = Task.Run(ServiceClient.RequestSas, CancellationToken.None); break;
                case LockMsg: _injector.Lock(); break;
                case PingMsg p: await ch.SendAsync(new PongMsg(p.Ticks, ch.Udp.LastReceived), ct); break;
                case ClipBeginMsg m when _cfg.Clipboard.Enabled: clip.Begin(m); break;
                case ClipChunkMsg m when _cfg.Clipboard.Enabled: if (clip.Add(m) is { } blob) _clip.Deliver(blob); break;
            }
        }
    }

    private void OnReturnRequested(ReturnControlMsg msg)
    {
        SecureChannel? ch;
        lock (_gate) ch = _session;
        SetControlled(false);
        SetEvent("Idle");
        if (ch is not null) SendInBackground(ch, () => ch.SendAsync(msg, _cts.Token), "return control");
    }

    // =====================================================================================
    // Clipboard: goes to the master only while (or right after) the master controls this PC
    // =====================================================================================
    public void OnClipOffered()
    {
        if (!_cfg.Clipboard.Enabled) return;
        lock (_gate)
            if (_session is null || !(_controlled || Environment.TickCount64 < _controlledUntil)) return;
        _clip.Request();
    }

    public void OnClipData(byte[] blob)
    {
        SecureChannel? ch;
        lock (_gate) ch = _session;
        if (ch is null || !_cfg.Clipboard.Enabled || blob.Length > _cfg.Clipboard.MaxBytes) return;
        SendInBackground(ch, () => _clipSender.SendAsync(ch, blob, _cts.Token), "send the clipboard");
    }

    private void SendInBackground(SecureChannel ch, Func<Task> send, string what) => _ = Task.Run(async () =>
    {
        try { await send(); }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested) Log.Warn($"Could not {what}: {ex.GetBaseException().Message}");
            // A half-written frame makes the connection useless; the master reconnects by itself.
            ch.Dispose();
        }
    });

    // =====================================================================================
    // Status
    // =====================================================================================
    /// <summary>Returns true when the state changed.</summary>
    private bool SetControlled(bool on)
    {
        lock (_gate)
        {
            if (_controlled == on) return false;
            _controlled = on;
            if (!on) _controlledUntil = Environment.TickCount64 + ClipGraceMs;
            return true;
        }
    }

    private void SetEvent(string text)
    {
        lock (_gate) _lastEvent = text;
        Log.Info(text);
        StatusChanged?.Invoke();
    }

    private void SetError(string? text)
    {
        lock (_gate)
        {
            if (_error == text) return;
            _error = text;
        }
        if (text is not null) Log.Error(text);
        StatusChanged?.Invoke();
    }

    public void Execute(AgentCommand cmd) => Log.Warn($"'{cmd.Name}' only works on the master");

    public AgentStatus GetStatus()
    {
        lock (_gate)
        {
            var st = new AgentStatus { Role = "Slave", Active = _session?.RemoteName, Controlled = _controlled, LastEvent = _lastEvent, Error = _error };
            if (_session is not null)
                st.Peers.Add(new PeerStatus { Name = _session.RemoteName, Host = _session.RemoteAddress, Connected = true });
            return st;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_gate) _session?.Dispose();
        try { _listening?.Wait(1500); } catch (AggregateException) { } // frees the port for the next instance
        _injector.Dispose();
    }
}
