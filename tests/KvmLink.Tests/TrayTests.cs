using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KvmLink.Agent.Ipc;
using KvmLink.Core.Config;
using KvmLink.Core.Protocol;
using KvmLink.Tray;

namespace KvmLink.Tests;

internal static class Sta
{
    /// <summary>WPF and clipboard objects need an STA thread.</summary>
    public static void Run(Action action)
    {
        Exception? error = null;
        var t = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    public static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
}

public class SettingsModelTests
{
    private static KvmConfig Sample() => new()
    {
        SharedSecret = "a perfectly fine secret",
        Master =
        {
            Slaves = { new() { Name = "Laptop", Host = "laptop", Edge = ScreenEdge.Right, Hotkey = "Ctrl+Alt+F1" }, new() { Name = "Shop", Host = "10.0.0.7", Port = 5000, AttachedTo = "laptop", Edge = ScreenEdge.Top } },
            Macros = { new() { Name = "Mail", Script = "me@example.com", Target = "Shop" } },
        },
    };

    [Fact]
    public void RoundTripAndRename()
    {
        var m = new SettingsModel(Sample());
        Assert.Empty(m.Apply());
        Assert.Equal("Laptop", m.Config.Master.Slaves[1].AttachedTo);
        Assert.Equal(5000, m.Config.Master.Slaves[1].Port);
        m.Slaves[0].Name = "Notebook";
        Assert.Empty(m.Apply());
        Assert.Equal("Notebook", m.Config.Master.Slaves[1].AttachedTo);
    }

    [Fact]
    public void TyposInNumbersAreReported()
    {
        var m = new SettingsModel(Sample()) { Port = "47x" };
        m.Slaves[0].Port = "abc";
        Assert.Equal(2, m.Apply().Count(i => i.IsError));
    }

    [Fact]
    public void RemovingASlaveKeepsTheOnesBehindIt()
    {
        var m = new SettingsModel(Sample());
        m.RemoveSlave(m.Slaves[0]);
        Assert.Same(SettingsModel.ThisPc, m.Slaves[0].Parent);
        Assert.Empty(m.Apply());
        m.RemoveSlave(m.Slaves[0]);
        Assert.Equal("Active", m.Macros[0].Target);
    }

    [Fact]
    public void LayoutPlacesAndOffersOnlyValidSpots()
    {
        var m = new SettingsModel(Sample());
        var at = ScreenLayoutModel.Place(m.Slaves);
        Assert.Equal(new(1, 0), at[m.Slaves[0]]);
        Assert.Equal(new(1, -1), at[m.Slaves[1]]);
        // The laptop cannot be attached to the PC that is attached to it.
        Assert.All(ScreenLayoutModel.FreeSpots(m.Slaves, m.Slaves[0]), s => Assert.Same(SettingsModel.ThisPc, s.Parent));

        for (int i = 0; i < 6; i++) m.AddSlave("PC", "h");
        Assert.Equal(9, ScreenLayoutModel.Place(m.Slaves).Count);
        Assert.Empty(m.Apply());
    }
}

public class ClipConverterTests
{
    [Fact]
    public void TextHtmlAndPictureSurvive() => Sta.Run(() =>
    {
        var d = new DataObject();
        d.SetData(DataFormats.UnicodeText, "مرحبا 😀");
        d.SetData(DataFormats.Html, "Version:0.9 <b>é</b>");
        d.SetImage(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 0, 4, 5, 6, 0 }, 8)); // alpha 0, like a screenshot
        var sent = ClipPayload.Deserialize(ClipConverter.Read(d, 1_000_000).Serialize());

        var got = ClipConverter.Write(sent, null);
        Assert.Equal("مرحبا 😀", got.GetData(DataFormats.UnicodeText));
        Assert.Equal("Version:0.9 <b>é</b>", got.GetData(DataFormats.Html));
        Assert.True(got.GetDataPresent(ClipConverter.Marker));
        var px = new byte[8];
        new FormatConvertedBitmap(got.GetImage(), PixelFormats.Bgra32, null, 0).CopyPixels(px, 8, 0);
        Assert.Equal(new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 }, px);
    });

    [Fact]
    public void TooLargeKeepsTheText() => Sta.Run(() =>
    {
        var d = new DataObject();
        d.SetData(DataFormats.UnicodeText, "short");
        d.SetData(DataFormats.Html, new string('x', 5000));
        Assert.Equal(new[] { ClipPayload.Text }, ClipConverter.Read(d, 3000).Items.Keys);
    });

    [Fact]
    public void FilesAndFolders()
    {
        var root = Directory.CreateTempSubdirectory("kvmtest").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "in", "folder", "empty"));
            Directory.CreateDirectory(Path.Combine(root, "other"));
            File.WriteAllText(Path.Combine(root, "in", "folder", "ملف.txt"), "one");
            File.WriteAllText(Path.Combine(root, "in", "a.txt"), "two");
            File.WriteAllText(Path.Combine(root, "other", "a.txt"), "three");
            var paths = new[] { Path.Combine(root, "in", "folder"), Path.Combine(root, "in", "a.txt"), Path.Combine(root, "other", "a.txt") };

            var zip = ClipConverter.Zip(paths, 100_000)!;
            var got = ClipConverter.Unzip(zip, Path.Combine(root, "out"));
            Assert.Equal(new[] { "a (2).txt", "a.txt", "folder" }, got.Select(Path.GetFileName).Order());
            Assert.Equal("one", File.ReadAllText(Path.Combine(root, "out", "folder", "ملف.txt")));
            Assert.Equal("three", File.ReadAllText(Path.Combine(root, "out", "a (2).txt")));
            Assert.True(Directory.Exists(Path.Combine(root, "out", "folder", "empty")));

            Assert.Null(ClipConverter.Zip(paths, 1100));
            Assert.Null(ClipConverter.Zip(new[] { @"C:\" }, long.MaxValue));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ArchiveCannotWriteOutsideItsFolder()
    {
        var root = Directory.CreateTempSubdirectory("kvmtest").FullName;
        try
        {
            using var ms = new MemoryStream();
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true)) using (var w = new StreamWriter(z.CreateEntry("../evil.txt").Open())) w.Write("x");
            Assert.ThrowsAny<IOException>(() => ClipConverter.Unzip(ms.ToArray(), Path.Combine(root, "out")));
            Assert.False(File.Exists(Path.Combine(root, "evil.txt")));
        }
        finally { Directory.Delete(root, true); }
    }
}

public class PipeTests
{
    [Fact]
    public void TrayAndAgentTalkBothWays()
    {
        var name = $"KvmLink.Test.{Guid.NewGuid():N}";
        using var server = new AgentPipeServer(() => new AgentStatus { Role = "Master", LastEvent = "hello" }, name);
        AgentCommand? cmd = null; byte[]? atAgent = null, atTray = null; int offers = 0, requests = 0;
        server.CommandReceived += c => cmd = c;
        server.ClipOffered += () => { offers++; server.Request(); };
        server.ClipDataReceived += b => atAgent = b;
        server.Start();
        using var tray = new AgentClient(name);
        tray.ClipRequested += () => requests++;
        tray.ClipReceived += b => atTray = b;
        tray.Start();
        Rig.Until(() => tray.Last?.LastEvent == "hello", "status");
        tray.Send(new AgentCommand(AgentCommand.Switch, "Büro"));
        tray.Send(PipeFrameType.ClipOffer);
        var big = new byte[5_000_000];
        Random.Shared.NextBytes(big);
        tray.Send(PipeFrameType.ClipData, big);
        server.Deliver(big);
        Rig.Until(() => atAgent is not null && atTray is not null && requests == 1, "clipboard");
        Assert.Equal(new AgentCommand(AgentCommand.Switch, "Büro"), cmd);
        Assert.Equal(1, offers);
        Assert.Equal(big, atAgent);
        Assert.Equal(big, atTray);
    }
}

public class SettingsWindowTests
{
    /// <summary>Opens every page off-screen. Set KVMLINK_SHOTS to a folder to get pictures of them.</summary>
    [Fact]
    public void EveryPageOpens() => Sta.Run(() =>
    {
        var m = new SettingsModel(new KvmConfig { SharedSecret = "a perfectly fine secret" });
        m.AddSlave("Laptop", "laptop"); m.AddSlave("Workshop", "192.168.1.30"); m.AddSlave("Media PC", "media");
        (m.Slaves[2].Parent, m.Slaves[2].Edge) = (m.Slaves[0], ScreenEdge.Top);
        m.Slaves[1].Enabled = false;
        m.Macros.Add(new() { Name = "Open Notepad", Hotkey = "Ctrl+Alt+N", Target = "Laptop", Script = "{Win+R}{Wait 300}notepad{Enter}" });
        var w = new SettingsWindow(m, null) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
        if (Environment.GetEnvironmentVariable("KVMLINK_THEME") == "dark") w.ThemeMode = ThemeMode.Dark;
        w.Show();
        w.UpdateStatus(new AgentStatus { Role = "Master", Active = "Laptop", LastEvent = "Controlling Laptop", Peers = { new() { Name = "Laptop", Host = "laptop", Connected = true, LatencyMs = 0.8, Udp = true }, new() { Name = "Workshop", Host = "192.168.1.30", Error = "PC not reachable" } } });
        ((DataGrid)w.FindName("MacrosGrid")).SelectedIndex = 0;
        var tabs = (TabControl)w.FindName("Tabs");
        var shots = Environment.GetEnvironmentVariable("KVMLINK_SHOTS");
        for (int i = 0; i < tabs.Items.Count; i++)
        {
            tabs.SelectedIndex = i;
            Sta.Pump();
            w.UpdateLayout();
            var root = (FrameworkElement)w.Content;
            Assert.True(root.ActualHeight > 100);
            if (shots is null) continue;
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRectangle(w.ThemeMode == ThemeMode.Dark ? Brushes.Black : Brushes.WhiteSmoke, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            }
            var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(v);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var f = File.Create(Path.Combine(shots, $"{i}.png"));
            enc.Save(f);
        }
        // Renaming keeps the choice of the slave next to it and of the macro.
        m.Slaves[0].Name = "Notebook";
        Sta.Pump();
        Assert.Same(m.Slaves[0], m.Slaves[2].Parent);
        Assert.Equal("Notebook", m.Macros[0].Target);
        m.Slaves[0].Name = "Laptop"; // back to the saved state, so closing does not ask
        Sta.Pump();
        w.Close();
    });
}
