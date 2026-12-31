using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using KvmLink.Agent;
using KvmLink.Agent.Master;
using KvmLink.Agent.Native;
using KvmLink.Agent.Slave;
using KvmLink.Core.Config;
using KvmLink.Core.Input;
using KvmLink.Core.Net;
using KvmLink.Core.Protocol;
using static KvmLink.Agent.Native.Win32;

namespace KvmLink.Tests;

/// <summary>Records injected input instead of injecting it.</summary>
internal sealed class FakeSink : IInputSink
{
    private readonly object _gate = new();
    public ScreenLayout Layout { get; } = new(new[] { LayoutTests.Mon(0, 0, 1000, 1000, true) });
    public POINT At = new(500, 500);
    public readonly ConcurrentQueue<string> Log = new();
    public POINT? Cursor => At;
    public void Post(Action a) { lock (_gate) a(); }
    public void MoveTo(POINT p) => At = p;
    public void Button(MouseBtn b, bool down) => Log.Enqueue($"{b} {(down ? "down" : "up")} at {At}");
    public void Wheel(int d, bool h) => Log.Enqueue($"wheel {d}");
    public void Key(ushort vk, ushort scan, bool ext, bool down) => Log.Enqueue($"{vk:X2} {(down ? "down" : "up")}");
    public void Char(char c, bool down) { if (down) Log.Enqueue($"char {c}"); }
    public void Lock() => Log.Enqueue("lock");
    public void Dispose() { }
}

internal sealed class FakeClip : IClipPort
{
    public int Requests;
    public readonly ConcurrentQueue<byte[]> Delivered = new();
    public void Request() => Interlocked.Increment(ref Requests);
    public void Deliver(byte[] blob) => Delivered.Enqueue(blob);
}

/// <summary>A pretend master PC: 1000x1000 screen; events are fed in as if Windows called the hooks.</summary>
internal sealed class FakeMaster : IMasterPlatform
{
    private readonly FakeSink _local = new();
    private KeyHandler? _key;
    private MouseHandler? _mouse;
    public volatile string Desktop = "Default";
    public volatile bool CursorVisible = true;
    public POINT At = new(500, 500);
    public ScreenLayout Layout => _local.Layout;
    public POINT? Cursor => At;
    public IInputSink Local => _local;
    public FakeSink LocalSink => _local;
    public void SetCursor(POINT p) => At = p;
    public void ShowCursor(bool v) => CursorVisible = v;
    public bool StartHooks(KeyHandler k, MouseHandler m) { _key = k; _mouse = m; return true; }
    public void StopHooks() { }
    public void CheckHooks() { }
    public string? InputDesktopName() => Desktop;
    public void Dispose() { }

    /// <returns>True when swallowed.</returns>
    public bool Key(int vk, bool down, uint scan = 1) => _key!(new KBDLLHOOKSTRUCT { vkCode = (uint)vk, scanCode = scan }, down);
    public void Tap(params int[] vks) { foreach (var v in vks) Key(v, true); foreach (var v in vks.Reverse()) Key(v, false); }

    public bool Move(int dx, int dy)
    {
        var to = new POINT(At.X + dx, At.Y + dy);
        bool swallowed = _mouse!(WM_MOUSEMOVE, new MSLLHOOKSTRUCT { pt = to });
        if (!swallowed) At = Layout.Clamp(to);
        return swallowed;
    }
    public bool Mouse(int msg) => _mouse!(msg, new MSLLHOOKSTRUCT { pt = At });
}

internal sealed class Rig : IDisposable
{
    public readonly FakeMaster Os = new();
    public readonly FakeClip MasterClip = new();
    public readonly MasterController Master;
    public readonly Dictionary<string, (SlaveController Ctl, FakeSink Sink, FakeClip Clip, SlaveEntry Entry)> Slaves = new();
    private const string Secret = "end to end secret";

    public Rig(Action<KvmConfig>? tweak, params (string Name, ScreenEdge Edge, string At)[] slaves)
    {
        var cfg = new KvmConfig { SharedSecret = Secret };
        foreach (var (name, edge, at) in slaves)
        {
            var e = new SlaveEntry { Name = name, Host = "127.0.0.1", Port = Net.FreePort(), Edge = edge, AttachedTo = at, Hotkey = $"Ctrl+Alt+F{cfg.Master.Slaves.Count + 1}" };
            cfg.Master.Slaves.Add(e);
            StartSlave(e);
        }
        tweak?.Invoke(cfg);
        Master = new MasterController(cfg, Os, MasterClip);
        Master.Start();
        foreach (var s in slaves) Until(() => Peer(s.Name).Connected, $"{s.Name} connected");
    }

    private void StartSlave(SlaveEntry e)
    {
        var sink = new FakeSink();
        var clip = new FakeClip();
        var ctl = new SlaveController(new KvmConfig { Role = Role.Slave, Port = e.Port, SharedSecret = Secret }, sink, clip);
        ctl.Start();
        Slaves[e.Name] = (ctl, sink, clip, e);
    }

    public PeerStatus Peer(string n) => Master.GetStatus().Peers.Single(p => p.Name == n);
    public string? Active => Master.GetStatus().Active;
    public FakeSink Sink(string n) => Slaves[n].Sink;
    public void WaitActive(string? n) => Until(() => Active == n && (n is null || Slaves[n].Ctl.GetStatus().Controlled), $"active = {n ?? "master"}");

    public static void Until(Func<bool> ok, string what, int ms = 8000)
    {
        var sw = Stopwatch.StartNew();
        while (!ok())
        {
            Assert.True(sw.ElapsedMilliseconds < ms, "Timed out waiting for: " + what);
            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        Master.Dispose();
        foreach (var s in Slaves.Values) s.Ctl.Dispose();
    }
}

public class EndToEndTests
{
    private const int Ctrl = 0xA2, Alt = 0xA4, F1 = 0x70, F2 = 0x71, F9 = 0x78, Home = 0x24, End = 0x23, Del = 0x2E;

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("no-such-pc.invalid", false)]
    public async Task OnlyAllowedMasterNamesGetIn(string allowed, bool ok)
    {
        var cfg = new KvmConfig { Role = Role.Slave, Port = Net.FreePort(), SharedSecret = "end to end secret" };
        cfg.Slave.AllowedMasters = allowed;
        using var slave = new SlaveController(cfg, new FakeSink(), new FakeClip());
        slave.Start();
        using var link = new SlaveLink(new SlaveEntry { Name = "S", Host = "localhost", Port = cfg.Port }, new KvmConfig { SharedSecret = cfg.SharedSecret });
        link.Start();
        if (ok) { Rig.Until(() => link.IsConnected, "connected by name"); return; }
        Rig.Until(() => link.LastError is not null, "refused");
        await Task.Delay(4000); // one more attempt
        Assert.False(link.IsConnected);
    }

    [Fact]
    public void MouseAndKeyboardAreMirroredSeparately()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""), ("B", ScreenEdge.Left, ""));
        const int PageDown = 0x22;
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        r.Os.Tap(Ctrl, Alt, PageDown);
        r.WaitActive(null); // the mouse comes home first
        var st = r.Master.GetStatus();
        Assert.True(st is { MirrorMouse: true, Broadcast: false });
        foreach (var s in new[] { "A", "B" }) while (r.Sink(s).Log.TryDequeue(out _)) { }

        r.Os.At = new(200, 700);
        Assert.False(r.Os.Move(10, 10)); // the master moves too
        Assert.False(r.Os.Mouse(WM_LBUTTONDOWN));
        Assert.False(r.Os.Mouse(WM_LBUTTONUP));
        r.Os.Tap('X');
        foreach (var s in new[] { "A", "B" })
        {
            List<string> Mouse() => r.Sink(s).Log.Where(x => x.Contains(" at ")).ToList();
            Rig.Until(() => Mouse().Count == 2, "click on " + s);
            Assert.Equal(new[] { "Left down at (210,710)", "Left up at (210,710)" }, Mouse());
            Assert.DoesNotContain("58 down", r.Sink(s).Log); // the keyboard is not mirrored
        }
        r.Os.At = new(990, 300);
        Assert.False(r.Os.Move(50, 0)); // edges do not switch while mirroring
        Assert.Null(r.Active);

        r.Os.Tap(Ctrl, Alt, End);
        Assert.True(r.Master.GetStatus() is { MirrorMouse: true, Broadcast: true });
        r.Os.Mouse(WM_RBUTTONDOWN);
        Rig.Until(() => r.Sink("B").Log.Any(x => x.StartsWith("Right down")), "right button");
        r.Master.Execute(new AgentCommand(AgentCommand.MirrorMouse));
        Rig.Until(() => r.Sink("B").Log.Any(x => x.StartsWith("Right up")), "nothing stays pressed");
        Assert.True(r.Master.GetStatus() is { MirrorMouse: false, Broadcast: true });
        r.Os.Tap('Y');
        Rig.Until(() => r.Sink("A").Log.Contains("59 up"), "keyboard still mirrored");
    }

    [Fact]
    public void EdgesNeedTheHeldKeyInBothDirections()
    {
        using var r = new Rig(c => c.Master.EdgeSwitchKey = EdgeKey.Shift, ("A", ScreenEdge.Right, ""));
        const int Shift = 0xA0;
        r.Os.At = new(990, 300);
        Assert.False(r.Os.Move(20, 0));
        Assert.Null(r.Active);
        r.Os.Key(Shift, true);
        Assert.True(r.Os.Move(20, 0));
        r.WaitActive("A");
        r.Os.Key(Shift, false);
        Thread.Sleep(100);
        r.Os.Move(-300, 0);
        Rig.Until(() => r.Sink("A").At.X == 0, "cursor stops at the edge");
        Thread.Sleep(100);
        Assert.Equal("A", r.Active);
        r.Os.Key(Shift, true);
        Rig.Until(() => r.Sink("A").Log.Contains("A0 down"), "shift arrived");
        r.Os.Move(-5, 0);
        r.WaitActive(null);
        r.Os.Key(Shift, false);
        AssertNothingStuck(r.Sink("A"));
        r.Os.Tap(Ctrl, Alt, F1); // hotkeys do not need it
        r.WaitActive("A");
    }

    [Fact]
    public void LockAllBringsControlHomeAndLocksEveryPc()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""), ("B", ScreenEdge.Left, ""));
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        r.Os.Tap(Ctrl, Alt, (int)'L');
        r.WaitActive(null);
        foreach (var s in new[] { r.Sink("A"), r.Sink("B"), r.Os.LocalSink }) Rig.Until(() => s.Log.Count(x => x == "lock") == 1, "locked");
        AssertNothingStuck(r.Sink("A"));
        r.Master.Execute(new AgentCommand(AgentCommand.LockAll));
        Rig.Until(() => r.Sink("B").Log.Count(x => x == "lock") == 2, "locked from the tray");
    }

    [Fact]
    public void EdgeSwitchMoveClickTypeAndReturn()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""));
        var a = r.Sink("A");
        r.Os.At = new(990, 300);
        Assert.True(r.Os.Move(20, 0));
        r.WaitActive("A");
        Rig.Until(() => a.At.X == 2 && Math.Abs(a.At.Y - 300) <= 1, "cursor enters on the left at the same height");
        Assert.False(r.Os.CursorVisible);
        Assert.Equal(new POINT(500, 500), r.Os.At);

        int y = a.At.Y;
        for (int i = 0; i < 100; i++) Assert.True(r.Os.Move(1, 1));
        Assert.True(r.Os.Mouse(WM_LBUTTONDOWN));
        Assert.True(r.Os.Mouse(WM_LBUTTONUP));
        Assert.True(r.Os.Key('A', true));
        Assert.True(r.Os.Key('A', false));
        Rig.Until(() => a.Log.Count == 4, "click and key");
        Assert.Equal(new[] { $"Left down at (102,{y + 100})", $"Left up at (102,{y + 100})", "41 down", "41 up" }, a.Log);

        r.Os.Move(-200, 0);
        r.WaitActive(null);
        Assert.True(r.Os.CursorVisible);
        Assert.Equal(997, r.Os.At.X);
        Assert.InRange(r.Os.At.Y, y + 98, y + 102);
        Assert.False(r.Os.Key('B', true)); // back to normal
    }

    [Fact]
    public void NoSwitchWhileDraggingOnEitherSide()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""));
        r.Os.At = new(990, 300);
        r.Os.Mouse(WM_LBUTTONDOWN);
        Assert.False(r.Os.Move(20, 0));
        r.Os.Mouse(WM_LBUTTONUP);
        Assert.True(r.Os.Move(20, 0));
        r.WaitActive("A");

        r.Os.Mouse(WM_LBUTTONDOWN);
        r.Os.Move(-300, 0);
        Rig.Until(() => r.Sink("A").At.X == 0, "cursor stops at the edge");
        Thread.Sleep(100);
        Assert.Equal("A", r.Active);
        r.Os.Mouse(WM_LBUTTONUP);
        r.Os.Move(-5, 0);
        r.WaitActive(null);
    }

    [Fact]
    public void UdpCarriesTheMouseAndTheFinalPositionIsExact()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""));
        Rig.Until(() => r.Peer("A").Udp, "UDP confirmed");
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        for (int i = 0; i < 300; i++) r.Os.Move(1, -1);
        Rig.Until(() => r.Sink("A").At is { X: 800, Y: 200 }, "exact position");
        Assert.NotNull(r.Peer("A").LatencyMs);
    }

    [Fact]
    public void ReturnHotkeyAndCtrlAltDelBringControlHomeWithoutStuckKeys()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""));
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        r.Os.Key(Ctrl, true); r.Os.Key(Alt, true);
        Assert.True(r.Os.Key(Home, true));
        Assert.True(r.Os.Key(Home, true)); // auto-repeat stays swallowed
        Assert.True(r.Os.Key(Home, false));
        r.Os.Key(Alt, false); r.Os.Key(Ctrl, false);
        r.WaitActive(null);
        AssertNothingStuck(r.Sink("A"));

        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        r.Os.At = new(10, 10);
        r.Os.Key(Ctrl, true); r.Os.Key(Alt, true);
        Assert.False(r.Os.Key(Del, true)); // Windows must see it
        r.WaitActive(null);
        Assert.Equal(new POINT(500, 500), r.Os.At);
        AssertNothingStuck(r.Sink("A"));
    }

    [Fact]
    public void SecureDesktopReturnsControlAndEndsBroadcast()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""));
        r.Os.Tap(Ctrl, Alt, End);
        Assert.True(r.Master.GetStatus().Broadcast);
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        r.Os.Desktop = "Winlogon";
        r.WaitActive(null);
        Rig.Until(() => !r.Master.GetStatus().Broadcast, "broadcast off");
    }

    [Fact]
    public void ChainOfSlaves()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""), ("B", ScreenEdge.Right, "A"), ("C", ScreenEdge.Top, "A"));
        r.Os.At = new(990, 500);
        r.Os.Move(20, 0);
        r.WaitActive("A");
        r.Os.Move(1100, 0);
        r.WaitActive("B");
        Rig.Until(() => r.Sink("B").At.X == 2, "enters B on the left");
        AssertNothingStuck(r.Sink("A"));
        r.Os.Move(-50, 0);
        r.WaitActive("A");
        Rig.Until(() => r.Sink("A").At.X == 997, "enters A on the right");
        r.Os.Move(0, -900);
        r.WaitActive("C");
        r.Os.Move(0, 50);
        r.WaitActive("A");

        // With A switched off, the way back from B leads straight to the master.
        r.Os.Tap(Ctrl, Alt, F2);
        r.WaitActive("B");
        r.Slaves["A"].Ctl.Dispose();
        Rig.Until(() => !r.Peer("A").Connected, "A offline");
        r.Os.Move(-900, 0);
        r.WaitActive(null);
    }

    [Fact]
    public void ActiveSlaveDisappearing()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""));
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        r.Slaves["A"].Ctl.Dispose();
        r.WaitActive(null);
        Assert.True(r.Os.CursorVisible);
        r.Os.At = new(990, 300);
        Assert.False(r.Os.Move(20, 0)); // offline: normal screen edge
    }

    [Fact]
    public void BroadcastTypesEverywhere()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""), ("B", ScreenEdge.Left, ""));
        r.Os.Tap(Ctrl, Alt, End);
        Assert.False(r.Os.Key('X', true)); // the master types along
        Assert.False(r.Os.Key('X', false));
        foreach (var s in new[] { "A", "B" }) Rig.Until(() => r.Sink(s).Log.Contains("58 up"), $"X on {s}");
        r.Os.Tap(Ctrl, Alt, End);
        Assert.False(r.Master.GetStatus().Broadcast);
        r.Os.Tap('Y');
        Thread.Sleep(100);
        Assert.DoesNotContain("59 down", r.Sink("A").Log);
        AssertNothingStuck(r.Sink("A"));
        AssertNothingStuck(r.Sink("B"));
    }

    [Fact]
    public void MacrosReleaseTheHotkeyFirst()
    {
        using var r = new Rig(c => c.Master.Macros.Add(new() { Name = "Hi", Hotkey = "Ctrl+Alt+F9", Target = "All", Script = "hé{Enter}" }), ("A", ScreenEdge.Right, ""));
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        while (r.Sink("A").Log.TryDequeue(out _)) { }
        r.Os.Key(Ctrl, true); r.Os.Key(Alt, true);
        r.Os.Key(F9, true);
        Rig.Until(() => r.Sink("A").Log.Contains("0D up") && r.Os.LocalSink.Log.Contains("0D up"), "macro played on both");
        var log = r.Sink("A").Log.ToList();
        Assert.True(log.IndexOf("A2 up") is >= 0 and var i && i < log.IndexOf("char h"), string.Join(", ", log));
        Assert.Equal("char é", log[log.IndexOf("char h") + 1]);
        Assert.Contains("A2 up", r.Os.LocalSink.Log);
        r.Master.Execute(new AgentCommand(AgentCommand.Macro, "Hi"));
        Rig.Until(() => r.Sink("A").Log.Count(x => x == "0D up") == 2, "macro from the tray");
    }

    [Fact]
    public void AltGrDoesNotSendWindowsFakeCtrl()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""));
        r.Master.Execute(new AgentCommand(AgentCommand.Switch, "A"));
        r.WaitActive("A");
        Assert.True(r.Os.Key(Ctrl, true, scan: 0x21D));
        r.Os.Key(0xA5, true);
        r.Os.Key('Q', true);
        Rig.Until(() => r.Sink("A").Log.Count == 2, "AltGr+Q");
        Assert.Equal(new[] { "A5 down", "51 down" }, r.Sink("A").Log);
    }

    [Fact]
    public void UnusableSecretNeverListens()
    {
        int port = Net.FreePort();
        using var s = new SlaveController(new KvmConfig { Role = Role.Slave, Port = port }, new FakeSink(), new FakeClip());
        s.Start();
        Assert.Contains("secret", s.GetStatus().Error);
        using var c = new TcpClient();
        Assert.ThrowsAny<SocketException>(() => c.Connect(IPAddress.Loopback, port));
    }

    private static void AssertNothingStuck(FakeSink sink)
    {
        Rig.Until(() =>
        {
            var down = new HashSet<string>();
            foreach (var e in sink.Log.Where(e => e.Length > 3 && !e.Contains(" at ")))
            {
                var p = e.Split(' ');
                if (p.Length < 2) continue;
                if (p[1] == "down") down.Add(p[0]); else if (p[1] == "up") down.Remove(p[0]);
            }
            return down.Count == 0;
        }, "all keys released: " + string.Join(", ", sink.Log));
    }
}

public class ContinuousInputLongerThanTheTimeoutKeepsTheConnection_Test
{
    private const int Ctrl = 0xA2, Alt = 0xA4, F1 = 0x70, F2 = 0x71;

    [Fact]
    public void ContinuousInputLongerThanTheTimeoutKeepsTheConnection()
    {
        // Version 0.1 dropped the slave after 8 seconds of uninterrupted input, because it only pinged during pauses.
        using var r = new Rig(c => c.Master.UdpMouse = false, ("A", ScreenEdge.Right, ""));
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        var sw = Stopwatch.StartNew();
        for (int i = 0; sw.ElapsedMilliseconds < 10_000; i++)
        {
            r.Os.Move(i % 2 == 0 ? 3 : -3, 0);
            Thread.Sleep(5);
            Assert.True(r.Active == "A", $"lost after {sw.ElapsedMilliseconds} ms");
        }
    }
}

public class ClipboardFollowsTheCursor_Test
{
    private const int Ctrl = 0xA2, Alt = 0xA4, F1 = 0x70, F2 = 0x71;

    [Fact]
    public void ClipboardFollowsTheCursor()
    {
        using var r = new Rig(null, ("A", ScreenEdge.Right, ""), ("B", ScreenEdge.Left, ""));
        var a = r.Slaves["A"]; var b = r.Slaves["B"];
        r.Master.OnClipOffered();
        Assert.Equal(0, r.MasterClip.Requests); // nothing is even read before a switch

        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        Assert.Equal(1, r.MasterClip.Requests);
        var big = new byte[3_000_000];
        Random.Shared.NextBytes(big);
        r.Master.OnClipData(big);
        Rig.Until(() => a.Clip.Delivered.Count == 1, "clipboard on A");
        Assert.Equal(big, a.Clip.Delivered.Single());
        Assert.Empty(b.Clip.Delivered);

        // Copy on A, then go to B: B gets it, and so does the master.
        a.Ctl.OnClipOffered();
        Assert.Equal(1, a.Clip.Requests);
        a.Ctl.OnClipData(new byte[] { 1, 2, 3 });
        Rig.Until(() => r.MasterClip.Delivered.Count == 1, "clipboard on the master");
        r.Os.Tap(Ctrl, Alt, F2);
        r.WaitActive("B");
        Rig.Until(() => b.Clip.Delivered.Count == 1, "clipboard on B");
        Assert.Equal(new byte[] { 1, 2, 3 }, b.Clip.Delivered.Single());

        // Going back to A sends nothing: it already has the newest content.
        r.Os.Tap(Ctrl, Alt, F1);
        r.WaitActive("A");
        Thread.Sleep(150);
        Assert.Single(a.Clip.Delivered);
        // A slave that is not being controlled keeps its clipboard to itself.
        Thread.Sleep(3100);
        b.Ctl.OnClipOffered();
        Assert.Equal(0, b.Clip.Requests);
    }
}

public class SilentMasterIsDroppedAndKeysAreReleased_Test
{
    private const int Ctrl = 0xA2, Alt = 0xA4, F1 = 0x70, F2 = 0x71;

    [Fact]
    public async Task SilentMasterIsDroppedAndKeysAreReleased()
    {
        int port = Net.FreePort();
        var sink = new FakeSink();
        using var s = new SlaveController(new KvmConfig { Role = Role.Slave, Port = port, SharedSecret = "a good secret" }, sink, new FakeClip());
        s.Start();
        using var tcp = new TcpClient();
        for (int i = 0; ; i++) try { await tcp.ConnectAsync(IPAddress.Loopback, port); break; } catch (SocketException) when (i < 50) { await Task.Delay(50); }
        using var ch = await SecureChannel.ConnectAsync(tcp, "a good secret", "M", default);
        await ch.SendAsync(new KeyMsg('A', 30, false, true));
        Rig.Until(() => sink.Log.Contains("41 down"), "key down");
        Rig.Until(() => sink.Log.Contains("41 up"), "released after the timeout", 14_000); // the cable was pulled
        Assert.Null(s.GetStatus().Active);
    }
}
