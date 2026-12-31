using System.Net;
using System.Net.Sockets;
using KvmLink.Core.Config;
using KvmLink.Core.Input;
using KvmLink.Core.Net;
using KvmLink.Core.Protocol;

namespace KvmLink.Tests;

public class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Alt+Home", Mods.Ctrl | Mods.Alt, 0x24)]
    [InlineData("win + shift + f12", Mods.Win | Mods.Shift, 0x7B)]
    [InlineData("Ctrl+0xC0", Mods.Ctrl, 0xC0)]
    [InlineData("F24", Mods.None, 0x87)]
    public void Parses(string text, Mods mods, int vk) => Assert.Equal(new Hotkey(mods, vk), Hotkey.Parse(text));

    [Theory]
    [InlineData("")] [InlineData("Ctrl+Alt")] [InlineData("Ctrl+F25")] [InlineData("Ctrl+0xZZ")]
    [InlineData("Ctrl+A+B")] [InlineData("Ctrl+ش")] [InlineData("Ctrl+0xFFFFFFFFFF")]
    public void RejectsNonsense(string text) => Assert.Null(Hotkey.Parse(text));
}

public class MacroTests
{
    [Fact]
    public void MixesTextKeysAndPauses()
    {
        var s = MacroScript.Parse("{Win+R}{Wait 300}hi{Enter}");
        Assert.Equal(8, s.Count);
        Assert.Equal(new KeyMsg(0x5B, 0, true, true), s[0].Message);
        Assert.Equal(new KeyMsg('R', 0, false, true), s[1].Message);
        Assert.Equal(new KeyMsg('R', 0, false, false), s[2].Message);
        Assert.Equal(new KeyMsg(0x5B, 0, true, false), s[3].Message);
        Assert.Equal(300, s[4].WaitMs);
        Assert.Equal(new TextMsg("hi"), s[5].Message);
        Assert.Equal(new KeyMsg(0x0D, 0, false, true), s[6].Message);
    }

    [Fact]
    public void LiteralBracesAndNewlines()
    {
        var s = MacroScript.Parse("a{{}b{}}\r\nc");
        Assert.Equal(new TextMsg("a{b}"), s[0].Message);
        Assert.Equal((ushort)0x0D, ((KeyMsg)s[1].Message!).Vk);
        Assert.Equal(new TextMsg("c"), s[^1].Message);
    }

    [Theory]
    [InlineData("{Nope}")] [InlineData("{Enter")] [InlineData("a}b")] [InlineData("{Wait 0}")]
    [InlineData("{Wait 99999}")] [InlineData("{Ctrl+Alt+Del}")] [InlineData("{}")]
    public void ReportsErrors(string script) => Assert.Throws<FormatException>(() => MacroScript.Parse(script));

    [Fact]
    public void LongTextIsSplitWithoutBreakingEmoji()
    {
        var text = "x" + string.Concat(Enumerable.Repeat("😀", 300));
        var parts = MacroScript.Parse(text).Select(s => ((TextMsg)s.Message!).Text).ToList();
        Assert.True(parts.Count > 1);
        Assert.Equal(text, string.Concat(parts));
        Assert.All(parts, p => Assert.False(char.IsHighSurrogate(p[^1])));
    }
}

public class ConfigTests
{
    private static KvmConfig Valid() => new() { SharedSecret = KvmConfig.GenerateSecret() };
    private static List<ConfigIssue> Errors(KvmConfig c) => ConfigValidator.Validate(c).Where(i => i.IsError).ToList();

    [Fact] public void DefaultsWithASecretAreValid() => Assert.Empty(ConfigValidator.Validate(Valid()));
    [Fact] public void PlaceholderSecretIsRefused() => Assert.Single(Errors(new KvmConfig()));

    [Theory]
    [InlineData("", 0)]
    [InlineData("192.168.1.10, fe80::1", 0)]
    [InlineData("MAIN-PC, main_pc, pc.home.lan, 192.168.1.10", 0)]
    [InlineData("192.168.1.300", 1)]
    [InlineData("MAIN PC, a/b, OK-PC", 2)]
    public void AllowedMastersAreNamesOrAddresses(string list, int errors)
    {
        var c = Valid();
        c.Slave.AllowedMasters = list;
        Assert.Equal(errors, Errors(c).Count);
    }

    [Theory]
    [InlineData("", "10.0.0.1", true)]
    [InlineData("10.0.0.1", "::ffff:10.0.0.1", true)]
    [InlineData("10.0.0.1", "10.0.0.2", false)]
    [InlineData("fe80::1", "fe80::1%7", true)]
    [InlineData("localhost", "127.0.0.1", true)]
    [InlineData("LOCALHOST", "10.0.0.1", false)]
    [InlineData("no-such-pc.invalid, localhost", "127.0.0.1", true)]
    [InlineData("no-such-pc.invalid", "127.0.0.1", false)]
    [InlineData("not valid!", "127.0.0.1", false)] // a typo must not open the PC for everyone
    public async Task AllowedPeersMatchNamesAndAddresses(string list, string remote, bool ok) =>
        Assert.Equal(ok, await new KvmLink.Core.Net.AllowedPeers(list).AllowsAsync(System.Net.IPAddress.Parse(remote), default));

    [Fact]
    public void FindsBadSlaveLayouts()
    {
        var c = Valid();
        c.Master.Slaves = new()
        {
            new() { Name = "A", Host = "a", AttachedTo = "B" },
            new() { Name = "B", Host = "b", AttachedTo = "A" },
            new() { Name = "C", Host = "c", AttachedTo = "missing" },
        };
        var e = Errors(c);
        Assert.Contains(e, i => i.Message.Contains("circle"));
        Assert.Contains(e, i => i.Message.Contains("does not exist"));

        c.Master.Slaves = new() { new() { Name = "A", Host = "a", Edge = ScreenEdge.Right }, new() { Name = "B", Host = "b", AttachedTo = "A", Edge = ScreenEdge.Left } };
        Assert.Contains(Errors(c), i => i.Message.Contains("leads back"));
        c.Master.Slaves[1].Edge = ScreenEdge.Right;
        Assert.Empty(Errors(c));
    }

    [Fact]
    public void FindsHotkeyClashesAndTypingBlockers()
    {
        var c = Valid();
        c.Master.Slaves = new() { new() { Name = "A", Host = "a", Hotkey = "Alt+Ctrl+Home" } };
        c.Master.Macros = new() { new() { Name = "M", Hotkey = "a" }, new() { Name = "N", Hotkey = "Ctrl+Alt+Del", Script = "{bad}" } };
        Assert.Equal(4, Errors(c).Count);
    }

    [Fact]
    public void SurvivesNullsAndReportsBadJson()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kvm-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{ "Role": "Slave", "Master": null, "Clipboard": null, /* note */ "Slave": { "AllowedMasters": null }, }""");
            var c = ConfigStore.Load(path);
            Assert.Equal(Role.Slave, c.Role);
            Assert.NotNull(c.Master.Slaves);
            Assert.Equal("", c.Slave.AllowedMasters);

            File.WriteAllText(path, "{ nope");
            Assert.Throws<InvalidDataException>(() => ConfigStore.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FirstLoadCreatesAStrongSecretAndSaves()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kvm-{Guid.NewGuid():N}.json");
        try
        {
            var a = ConfigStore.Load(path);
            Assert.True(a.HasUsableSecret && a.SharedSecret.Length >= 32);
            Assert.Equal(a.SharedSecret, ConfigStore.Load(path).SharedSecret);
        }
        finally { File.Delete(path); }
    }
}

public class ProtocolTests
{
    public static TheoryData<Msg> All => new()
    {
        new HelloMsg(2, "PC"), new ActivateMsg(ScreenEdge.Left, 0.25f, EdgeSet.Left | EdgeSet.Top, 7), new SetExitsMsg(EdgeSet.Right),
        new DeactivateMsg(), new MouseMoveMsg(1, 2, -3, 4), new MouseButtonMsg(MouseBtn.X2, true), new MouseWheelMsg(-120, true),
        new KeyMsg(0x41, 30, true, true), new TextMsg("مرحبا 😀"), new ReleaseAllMsg(), new SendSasMsg(), new LockMsg(), new MousePositionMsg(0.25f, 1f),
        new ReturnControlMsg(ScreenEdge.Bottom, 0.5f, 9), new PingMsg(1), new PongMsg(1, 5), new ClipBeginMsg(1, 2),
    };

    [Theory, MemberData(nameof(All), DisableDiscoveryEnumeration = true)]
    public void RoundTrips(Msg m) => Assert.Equal(m, MsgCodec.Decode(MsgCodec.Encode(m)));

    [Fact]
    public void ClipboardIsReassembledAndLimited()
    {
        var a = new ClipAssembler(10);
        Assert.False(a.Begin(new(1, 11)));
        Assert.Null(a.Add(new(1, new byte[11])));
        Assert.True(a.Begin(new(2, 5)));
        Assert.Null(a.Add(new(1, new byte[] { 9, 9 })));       // piece of an older transfer
        Assert.Null(a.Add(new(2, new byte[] { 1, 2, 3 })));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, a.Add(new(2, new byte[] { 4, 5 })));
        a.Begin(new(3, 2));
        Assert.Null(a.Add(new(3, new byte[3])));                // more than announced
    }

    [Fact]
    public void PayloadRoundTripsAndRejectsDamage()
    {
        var p = new ClipPayload();
        p.Items[ClipPayload.Text] = new byte[] { 1, 2 };
        p.Items[ClipPayload.Png] = Array.Empty<byte>();
        var blob = p.Serialize();
        Assert.Equal(p.Items, ClipPayload.Deserialize(blob).Items);
        Assert.ThrowsAny<IOException>(() => ClipPayload.Deserialize(blob[..^3]));
    }
}

public class SecureChannelTests
{
    private static async Task<(Task<SecureChannel> Master, Task<SecureChannel> Slave)> Pair(string a, string b)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var c = new TcpClient();
        await c.ConnectAsync((IPEndPoint)l.LocalEndpoint);
        var s = await l.AcceptTcpClientAsync();
        l.Stop();
        var ct = new CancellationTokenSource(10_000).Token;
        return (SecureChannel.ConnectAsync(c, a, "M", ct), SecureChannel.AcceptAsync(s, b, "S", ct));
    }

    [Fact]
    public async Task SameSecretConnectsBothWaysAndUdpRejectsReplays()
    {
        var (m, s) = await Pair("correct horse", "correct horse");
        using var master = await m;
        using var slave = await s;
        Assert.Equal("S", master.RemoteName);
        Assert.Equal("M", slave.RemoteName);
        await master.SendAsync(new PingMsg(5));
        Assert.Equal(new PingMsg(5), await slave.ReceiveAsync());
        await slave.SendAsync(new PongMsg(5, 0));
        Assert.Equal(new PongMsg(5, 0), await master.ReceiveAsync());

        var first = master.Udp.Seal(new PingMsg(1), out _)!;
        var second = master.Udp.Seal(new PingMsg(2), out ulong n)!;
        var damaged = (byte[])second.Clone();
        damaged[^1] ^= 1;
        Assert.Null(slave.Udp.Open(damaged));
        Assert.Equal(new PingMsg(2), slave.Udp.Open(second));
        Assert.Null(slave.Udp.Open(second)); // replay
        Assert.Null(slave.Udp.Open(first));  // late
        Assert.Null(slave.Udp.Open(new byte[3]));
        Assert.Equal(n, slave.Udp.LastReceived);
    }

    [Fact]
    public async Task WrongSecretFailsOnBothSides()
    {
        var (m, s) = await Pair("secret number 1", "secret number 2");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => s);
        await Assert.ThrowsAnyAsync<Exception>(() => m);
    }
}

public class DiscoveryTests
{
    [Theory]
    [InlineData("the same secret", true)]
    [InlineData("another secret", false)]
    public async Task FindsAPeerAndTellsWhetherTheSecretMatches(string askerSecret, bool same)
    {
        using var cts = new CancellationTokenSource();
        int port = Net.FreePort();
        var responder = Discovery.RespondAsync(new KvmConfig { Role = Role.Slave, Port = 4711, SharedSecret = "the same secret" }, cts.Token, port);
        var found = await Discovery.FindAsync(askerSecret, TimeSpan.FromSeconds(1.5), default, port, includeSelf: true, only: IPAddress.Loopback);
        cts.Cancel();
        await responder;
        Assert.Equal(new DiscoveredPeer(Environment.MachineName, "127.0.0.1", Role.Slave, 4711, same), Assert.Single(found));
    }
}

internal static class Net
{
    /// <summary>A port that is free for both TCP and UDP.</summary>
    public static int FreePort()
    {
        while (true)
        {
            using var udp = new UdpClient(0, AddressFamily.InterNetworkV6);
            int port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            try { var l = TcpListener.Create(port); l.Start(); l.Stop(); return port; } catch (SocketException) { }
        }
    }
}
