using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Net;
using KvmLink.Core.Protocol;

namespace KvmLink.Agent.Master;

/// <summary>
/// Master-side connection to one slave. Reconnects forever; sending never blocks the caller (hook thread).
///
/// Mouse movement goes over UDP once the slave confirmed (in its Pong) that UDP packets arrive, otherwise over TCP.
/// Every other message goes over TCP. Before one of those, and shortly after the mouse stops, the current position is
/// also sent over TCP, so a click always lands in the right place and a lost packet is always corrected.
/// </summary>
internal sealed class SlaveLink : IDisposable
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(6);
    private const int PingMs = 2000, FirstPingsMs = 300, DeadMs = 8000, SyncMs = 50;

    private readonly string _secret;
    private readonly int _port;
    private readonly bool _useUdp;
    private readonly int _maxClip;
    private readonly bool _clipEnabled;
    private readonly CancellationTokenSource _cts = new();
    private readonly ClipSender _clipSender = new();
    private volatile Session? _session;
    private Task? _runTask;
    private uint _epoch;

    public SlaveEntry Entry { get; }
    /// <summary>The slave this one is next to; null = next to the master.</summary>
    public SlaveLink? Parent { get; set; }
    /// <summary>Version of the shared clipboard this slave has. Guarded by the controller's lock.</summary>
    public long ClipVersion { get; set; }

    public bool IsConnected => _session is not null;
    public uint Epoch => _epoch;
    public bool UdpActive => _session?.UdpOk == true;
    public double? LatencyMs => _session?.Latency;
    public string? LastError { get; private set; }

    public event Action<SlaveLink, Msg>? MessageReceived;
    public event Action<SlaveLink, byte[]>? ClipReceived;
    public event Action<SlaveLink, bool>? ConnectionChanged;

    public SlaveLink(SlaveEntry entry, KvmConfig cfg)
    {
        Entry = entry;
        _secret = cfg.SharedSecret;
        _port = entry.Port > 0 ? entry.Port : cfg.Port;
        _useUdp = cfg.Master.UdpMouse;
        _maxClip = cfg.Clipboard.MaxBytes;
        _clipEnabled = cfg.Clipboard.Enabled;
    }

    public void Start() => _runTask = Task.Run(() => RunAsync(_cts.Token));

    public void Activate(ScreenEdge edge, float ratio, EdgeSet exits)
    {
        _epoch++;
        _session?.Activate(new ActivateMsg(edge, ratio, exits, _epoch));
    }

    public void Move(int dx, int dy) => _session?.Move(dx, dy);
    public void Send(Msg msg) => _session?.Enqueue(msg);

    public void SendClip(byte[] blob)
    {
        if (_session is not { } s) return;
        _ = Task.Run(async () =>
        {
            try { await _clipSender.SendAsync(s.Channel, blob, _cts.Token); }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested) Log.Warn($"Could not send the clipboard to '{Entry.Name}': {ex.GetBaseException().Message}");
                s.Channel.Dispose(); // a half-written frame makes the connection useless; reconnect
            }
        });
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = await ConnectAsync(ct);
                SecureChannel ch;
                using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    hs.CancelAfter(HandshakeTimeout);
                    try { ch = await SecureChannel.ConnectAsync(tcp, _secret, Environment.MachineName, hs.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("No answer from KvmLink on that PC"); }
                }
                using var __ = ch;
                using var session = new Session(ch, _useUdp ? OpenUdp(tcp) : null);
                Log.Info($"Connected to slave '{Entry.Name}' ({ch.RemoteName} @ {ch.RemoteAddress}:{_port})");
                LastError = null;
                _session = session;
                ConnectionChanged?.Invoke(this, true);

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var reader = Task.Run(() => ReadAsync(session, sessionCts.Token), CancellationToken.None);
                var writer = Task.Run(() => session.WriteAsync(sessionCts.Token), CancellationToken.None);
                var finished = await Task.WhenAny(reader, writer);
                sessionCts.Cancel();
                ch.Dispose();
                try { await Task.WhenAll(reader, writer); } catch { /* the first one tells the reason */ }
                await finished;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                var msg = ex is UnauthorizedAccessException ? ex.Message : ex.GetBaseException().Message;
                if (msg != LastError) Log.Warn($"Slave '{Entry.Name}' ({Entry.Host}:{_port}): {msg}");
                LastError = msg;
            }
            finally
            {
                if (_session is not null)
                {
                    _session = null;
                    ConnectionChanged?.Invoke(this, false);
                }
            }

            try { await Task.Delay(ReconnectDelay, ct); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Tries every address of the host, IPv4 first: Windows PC names often resolve to an IPv6 address that does not answer.</summary>
    private async Task<TcpClient> ConnectAsync(CancellationToken ct)
    {
        var all = await Dns.GetHostAddressesAsync(Entry.Host.Trim(), ct);
        Exception? last = null;
        foreach (var a in all.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
        {
            // The small send buffer keeps input from queueing up behind a clipboard transfer.
            var tcp = new TcpClient(a.AddressFamily) { NoDelay = true, SendBufferSize = 64 * 1024 };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ConnectTimeout);
            try { await tcp.ConnectAsync(a, _port, cts.Token); return tcp; }
            catch (Exception ex)
            {
                tcp.Dispose();
                ct.ThrowIfCancellationRequested();
                last = ex is OperationCanceledException ? new TimeoutException("PC not reachable (off, asleep, or blocked by its firewall)") : ex;
            }
        }
        throw last ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static Socket? OpenUdp(TcpClient tcp)
    {
        try
        {
            var remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
            var s = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            s.Connect(remote);
            return s;
        }
        catch (SocketException ex) { Log.Warn($"UDP not available: {ex.Message}"); return null; }
    }

    private async Task ReadAsync(Session s, CancellationToken ct)
    {
        var clip = new ClipAssembler(_maxClip);
        while (true)
        {
            var msg = await s.Channel.ReceiveAsync(ct);
            s.Seen();
            switch (msg)
            {
                case PongMsg p: s.OnPong(p); break;
                case ClipBeginMsg m: if (_clipEnabled) clip.Begin(m); break;
                case ClipChunkMsg m: if (_clipEnabled && clip.Add(m) is { } blob) ClipReceived?.Invoke(this, blob); break;
                default: MessageReceived?.Invoke(this, msg); break;
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _runTask?.Wait(2000); } catch { }
    }

    /// <summary>State of one connection.</summary>
    private sealed class Session(SecureChannel channel, Socket? udp) : IDisposable
    {
        /// <summary>Only wakes the writer up; never sent.</summary>
        private sealed record WakeMsg : Msg;

        private readonly Channel<Msg> _queue = System.Threading.Channels.Channel.CreateUnbounded<Msg>(new UnboundedChannelOptions { SingleReader = true });
        private readonly object _gate = new();
        private uint _epoch, _seq;
        private int _x, _y;
        private bool _unsynced; // the newest position went out over UDP only
        private long _lastSeen = Environment.TickCount64;
        private ulong _probe, _previousProbe;

        public SecureChannel Channel => channel;
        public volatile bool UdpOk;
        public double? Latency { get; private set; }

        public void Seen() => Interlocked.Exchange(ref _lastSeen, Environment.TickCount64);

        public void Activate(ActivateMsg m)
        {
            lock (_gate)
            {
                (_epoch, _seq, _x, _y, _unsynced) = (m.Epoch, 0, 0, 0, false);
                _queue.Writer.TryWrite(m);
            }
        }

        public void Move(int dx, int dy)
        {
            lock (_gate)
            {
                _x += dx;
                _y += dy;
                var m = new MouseMoveMsg(_epoch, ++_seq, _x, _y);
                if (!UdpOk || !SendUdp(m)) { _unsynced = false; _queue.Writer.TryWrite(m); return; }
                if (_unsynced) return;
                _unsynced = true;
                _queue.Writer.TryWrite(new WakeMsg());
            }
        }

        public void Enqueue(Msg msg)
        {
            lock (_gate)
            {
                SyncLocked();
                _queue.Writer.TryWrite(msg);
            }
        }

        private void SyncLocked()
        {
            if (!_unsynced) return;
            _unsynced = false;
            // A new number, because the slave ignores a number it has already seen.
            _queue.Writer.TryWrite(new MouseMoveMsg(_epoch, ++_seq, _x, _y));
        }

        private bool SendUdp(Msg m) => SendUdp(m, out _);

        private bool SendUdp(Msg m, out ulong number)
        {
            number = 0;
            if (udp is null || channel.Udp.Seal(m, out number) is not { } packet) return false;
            try { udp.Send(packet); return true; }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return false; }
        }

        public void OnPong(PongMsg p)
        {
            Latency = Stopwatch.GetElapsedTime(p.Ticks).TotalMilliseconds;
            // The probe before the last one must have arrived; the newest may still be on its way.
            ulong expected = Volatile.Read(ref _previousProbe);
            UdpOk = expected > 0 && p.LastUdp >= expected;
        }

        public async Task WriteAsync(CancellationToken ct)
        {
            var reader = _queue.Reader;
            Task<bool>? waiting = null;
            long nextPing = 0, syncAt = long.MaxValue;
            int pings = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastSeen) > DeadMs) throw new TimeoutException("Slave stopped responding");

                // Pings are due on time even while input is flowing: only the answers prove that the slave is alive.
                if (now >= nextPing)
                {
                    nextPing = now + (++pings <= 3 ? FirstPingsMs : PingMs);
                    if (SendUdp(new PingMsg(0), out ulong number)) { Volatile.Write(ref _previousProbe, _probe); _probe = number; }
                    await channel.SendAsync(new PingMsg(Stopwatch.GetTimestamp()), ct);
                }
                if (now >= syncAt)
                {
                    syncAt = long.MaxValue;
                    lock (_gate) SyncLocked();
                }

                if (reader.TryRead(out var m))
                {
                    if (m is WakeMsg) { syncAt = now + SyncMs; continue; }
                    // A newer position replaces an older one that is still waiting.
                    while (m is MouseMoveMsg or MousePositionMsg && reader.TryPeek(out var next) && next.GetType() == m.GetType()) reader.TryRead(out m);
                    await channel.SendAsync(m!, ct);
                    continue;
                }

                waiting ??= reader.WaitToReadAsync(ct).AsTask();
                int ms = (int)Math.Clamp(Math.Min(nextPing, syncAt) - now, 1, PingMs);
                if (await Task.WhenAny(waiting, Task.Delay(ms, ct)) == waiting) { await waiting; waiting = null; }
            }
        }

        public void Dispose() => udp?.Dispose();
    }
}
