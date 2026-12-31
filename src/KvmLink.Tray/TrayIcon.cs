using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using KvmLink.Core;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Protocol;
using WinForms = System.Windows.Forms;

namespace KvmLink.Tray;

internal sealed class TrayIcon : IDisposable
{
    private readonly AgentClient _agent;
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripMenuItem _statusItem, _switchItem, _macroItem, _broadcastItem, _mirrorMouseItem, _lockItem;
    private Color _color;
    private string? _mirrored;
    private string? _error;

    public TrayIcon(App app, AgentClient agent)
    {
        _agent = agent;
        _statusItem = new WinForms.ToolStripMenuItem("Connecting…") { Enabled = false };
        _switchItem = new WinForms.ToolStripMenuItem("Switch to") { Visible = false };
        _macroItem = new WinForms.ToolStripMenuItem("Play macro") { Visible = false };
        _broadcastItem = new WinForms.ToolStripMenuItem("Mirror keyboard to all PCs", null, (_, _) => _agent.Send(new AgentCommand(AgentCommand.Broadcast))) { Visible = false };

        _mirrorMouseItem = new WinForms.ToolStripMenuItem("Mirror mouse to all PCs", null, (_, _) => _agent.Send(new AgentCommand(AgentCommand.MirrorMouse))) { Visible = false };
        _lockItem = new WinForms.ToolStripMenuItem("Lock all PCs", null, (_, _) => _agent.Send(new AgentCommand(AgentCommand.LockAll))) { Visible = false };

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.AddRange(new WinForms.ToolStripItem[] { _statusItem, new WinForms.ToolStripSeparator(), _switchItem, _macroItem, _broadcastItem, _mirrorMouseItem, _lockItem });
        menu.Items.Add("Settings…", null, (_, _) => app.ShowSettings());
        menu.Items.Add("Open logs folder", null, (_, _) => OpenLogs());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        if (app.Portable && !Environment.IsPrivilegedProcess)
            menu.Items.Add("Restart as administrator", null, (_, _) => app.RestartAsAdministrator());
        menu.Items.Add(app.Portable ? "Exit KvmLink" : "Exit tray icon", null, (_, _) => app.ExitApp());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(new WinForms.ToolStripMenuItem(AppInfo.Credit) { Enabled = false });

        _icon = new WinForms.NotifyIcon { Text = "KvmLink", ContextMenuStrip = menu };
        SetColor(Color.Gray);
        _icon.Visible = true;
        _icon.DoubleClick += (_, _) => app.ShowSettings();
    }

    public void Update(AgentStatus? s)
    {
        var text = Describe(s);
        _statusItem.Text = text.Replace("&", "&&");
        var tip = "KvmLink - " + text;
        _icon.Text = tip.Length > 120 ? tip[..120] : tip;
        SetColor(ColorOf(s));

        bool master = s is { Role: "Master" };
        _broadcastItem.Visible = _mirrorMouseItem.Visible = _lockItem.Visible = master && s!.Peers.Count > 0;
        _broadcastItem.Checked = s?.Broadcast == true;
        _mirrorMouseItem.Checked = s?.MirrorMouse == true;
        // Rebuilding an open menu would pull it away under the mouse.
        if (_icon.ContextMenuStrip?.Visible != true)
        {
            Fill(_switchItem, master ? s!.Peers.Select(p => (p.Name, p.Connected)).ToArray() : Array.Empty<(string, bool)>(), AgentCommand.Switch);
            Fill(_macroItem, master ? s!.Macros.Select(m => (m, true)).ToArray() : Array.Empty<(string, bool)>(), AgentCommand.Macro);
        }

        var mirrored = Mirrored(s);
        if (mirrored is not null && mirrored != _mirrored) _icon.ShowBalloonTip(3000, "KvmLink", $"Mirroring to all PCs: {mirrored}.", WinForms.ToolTipIcon.Warning);
        if (s?.Error is { } error && error != _error) _icon.ShowBalloonTip(5000, "KvmLink", error, WinForms.ToolTipIcon.Error);
        _mirrored = mirrored;
        _error = s?.Error;
    }

    private void Fill(WinForms.ToolStripMenuItem parent, (string Name, bool Enabled)[] items, string command)
    {
        parent.Visible = items.Length > 0;
        var old = parent.DropDownItems.Cast<WinForms.ToolStripItem>().ToArray();
        if (old.Select(i => ((string)i.Tag!, i.Enabled)).SequenceEqual(items)) return;
        parent.DropDownItems.Clear();
        foreach (var i in old) i.Dispose();
        foreach (var (name, enabled) in items)
            parent.DropDownItems.Add(new WinForms.ToolStripMenuItem(name.Replace("&", "&&"), null, (_, _) => _agent.Send(new AgentCommand(command, name))) { Enabled = enabled, Tag = name });
    }

    private static string? Mirrored(AgentStatus? s) => (s?.Broadcast, s?.MirrorMouse) switch
    {
        (true, true) => "keyboard and mouse",
        (true, _) => "keyboard",
        (_, true) => "mouse",
        _ => null,
    };

    public static string Describe(AgentStatus? s)
    {
        if (s is null) return "Agent not running";
        if (s.Error is not null) return s.Error;
        if (s.Role == "Master")
        {
            var text = s.Active is not null ? $"Master: controlling {s.Active}"
                : s.Peers.Count == 0 ? "Master: no slaves set up yet"
                : $"Master: {s.Peers.Count(p => p.Connected)} of {s.Peers.Count} slaves online";
            return Mirrored(s) is { } mirrored ? $"{text}, mirroring {mirrored}" : text;
        }
        if (s.Active is null) return "Slave: waiting for the master";
        return s.Controlled ? $"Slave: controlled by {s.Active}" : $"Slave: connected to {s.Active}";
    }

    private static Color ColorOf(AgentStatus? s) =>
        s is null ? Color.Gray
        : s.Error is not null ? Color.Firebrick
        : s.Broadcast || s.MirrorMouse ? Color.DarkOrange
        : s.Active is not null && (s.Role == "Master" || s.Controlled) ? Color.SeaGreen
        : Color.RoyalBlue;

    private void SetColor(Color c)
    {
        if (c == _color) return;
        _color = c;
        using var bmp = Draw(32, c);
        var handle = bmp.GetHicon();
        using var temp = Icon.FromHandle(handle);
        var old = _icon.Icon;
        _icon.Icon = (Icon)temp.Clone(); // the clone owns its data, so the handle can go
        DestroyIcon(handle);
        old?.Dispose();
    }

    /// <summary>Two overlapping screens.</summary>
    internal static Bitmap Draw(int size, Color c)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(size / 32f, size / 32f);
        using var back = new SolidBrush(ControlPaintLight(c));
        using var front = new SolidBrush(c);
        using var line = new Pen(Color.White, 2);
        g.FillRectangle(back, 11, 3, 20, 14);
        g.FillRectangle(front, 1, 10, 21, 15);
        g.DrawRectangle(line, 1, 10, 21, 15);
        g.FillRectangle(front, 9, 26, 5, 2);
        g.FillRectangle(front, 5, 28, 13, 3);
        return bmp;
    }

    private static Color ControlPaintLight(Color c) => Color.FromArgb((c.R + 255) / 2, (c.G + 255) / 2, (c.B + 255) / 2);

    private static void OpenLogs()
    {
        var dir = Directory.Exists(Log.SharedDir) ? Log.SharedDir : Log.UserDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
