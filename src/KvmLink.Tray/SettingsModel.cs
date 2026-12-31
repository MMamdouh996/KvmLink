using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using KvmLink.Core.Config;

namespace KvmLink.Tray;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>One slave in the settings window. Holds its neighbour as a reference, so renaming a slave keeps the layout.</summary>
public sealed class SlaveRow : Observable
{
    private bool _enabled = true;
    private string _name = "", _host = "", _port = "", _hotkey = "";
    private SlaveRow? _parent;
    private ScreenEdge _edge = ScreenEdge.Right;

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Host { get => _host; set => Set(ref _host, value); }
    /// <summary>Empty = the general port.</summary>
    public string Port { get => _port; set => Set(ref _port, value); }
    public string Hotkey { get => _hotkey; set => Set(ref _hotkey, value); }
    /// <summary>SettingsModel.ThisPc = next to the master.</summary>
    public SlaveRow? Parent { get => _parent; set => Set(ref _parent, value); }
    public ScreenEdge Edge { get => _edge; set => Set(ref _edge, value); }
}

public sealed class MacroRow : Observable
{
    private string _name = "", _hotkey = "", _target = MacroEntry.TargetActive, _script = "";
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Hotkey { get => _hotkey; set => Set(ref _hotkey, value); }
    public string Target { get => _target; set => Set(ref _target, value); }
    public string Script { get => _script; set => Set(ref _script, value); }
}

/// <summary>What the settings window edits. Numbers are kept as typed, so a typo is reported instead of silently ignored.</summary>
public sealed class SettingsModel : Observable
{
    private string _secret = "";

    public static SlaveRow ThisPc { get; } = new() { Name = "(this PC)" };

    /// <summary>Everything that is bound directly. Port, secret, slaves and macros come from the properties below.</summary>
    public KvmConfig Config { get; }
    public string Port { get; set; }
    public string EdgeDelay { get; set; }
    public string MaxMegabytes { get; set; }
    public string Secret { get => _secret; set => Set(ref _secret, value); }
    public ObservableCollection<SlaveRow> Slaves { get; } = new();
    public ObservableCollection<MacroRow> Macros { get; } = new();

    /// <summary>The settings file was unreadable; these are defaults.</summary>
    public string? LoadError { get; private init; }

    public SettingsModel(KvmConfig cfg)
    {
        Config = cfg;
        Port = cfg.Port.ToString(CultureInfo.InvariantCulture);
        EdgeDelay = cfg.Master.EdgeSwitchDelayMs.ToString(CultureInfo.InvariantCulture);
        MaxMegabytes = cfg.Clipboard.MaxMegabytes.ToString(CultureInfo.InvariantCulture);
        _secret = cfg.SharedSecret;
        foreach (var s in cfg.Master.Slaves)
            Slaves.Add(new SlaveRow { Enabled = s.Enabled, Name = s.Name, Host = s.Host, Port = s.Port == 0 ? "" : s.Port.ToString(CultureInfo.InvariantCulture), Hotkey = s.Hotkey, Edge = s.Edge });
        for (int i = 0; i < Slaves.Count; i++)
            Slaves[i].Parent = Slaves.FirstOrDefault(r => r != Slaves[i] && r.Name.Equals(cfg.Master.Slaves[i].AttachedTo, StringComparison.OrdinalIgnoreCase)) ?? ThisPc;
        foreach (var m in cfg.Master.Macros)
            Macros.Add(new MacroRow { Name = m.Name, Hotkey = m.Hotkey, Target = m.Target, Script = m.Script });
    }

    public static SettingsModel Load(string? path = null)
    {
        try { return new SettingsModel(ConfigStore.Load(path)); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new SettingsModel(new KvmConfig { SharedSecret = KvmConfig.GenerateSecret() }) { LoadError = ex.Message };
        }
    }

    /// <summary>Copies the edits into Config and checks everything.</summary>
    public List<ConfigIssue> Apply()
    {
        var issues = new List<ConfigIssue>();
        int Number(string text, string what)
        {
            if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return n;
            issues.Add(new(true, $"{what}: '{text}' is not a number."));
            return -1;
        }
        Config.Port = Number(Port, "TCP port");
        Config.Master.EdgeSwitchDelayMs = Number(EdgeDelay, "Edge switch delay");
        Config.Clipboard.MaxMegabytes = Number(MaxMegabytes, "Clipboard limit");
        Config.SharedSecret = Secret.Trim();
        Config.Master.Slaves = Slaves.Select(r => new SlaveEntry
        {
            Enabled = r.Enabled, Name = r.Name.Trim(), Host = r.Host.Trim(), Hotkey = r.Hotkey.Trim(), Edge = r.Edge,
            Port = string.IsNullOrWhiteSpace(r.Port) ? 0 : Number(r.Port, $"{r.Name}, port"),
            AttachedTo = r.Parent is null || r.Parent == ThisPc ? "" : r.Parent.Name.Trim(),
        }).ToList();
        Config.Master.Macros = Macros.Select(m => new MacroEntry { Name = m.Name.Trim(), Hotkey = m.Hotkey.Trim(), Target = m.Target, Script = m.Script }).ToList();
        // A number that could not be read is reported once, not a second time as out of range.
        return issues.Count > 0 ? issues : ConfigValidator.Validate(Config);
    }

    /// <summary>For "are there unsaved changes".</summary>
    public string Snapshot() => JsonSerializer.Serialize(
        new { Config, Port, EdgeDelay, MaxMegabytes, Secret, Slaves = Slaves.Select(s => new { s.Enabled, s.Name, s.Host, s.Port, s.Hotkey, Parent = s.Parent?.Name, s.Edge }), Macros });

    public SlaveRow AddSlave(string? name = null, string host = "", int port = 0)
    {
        var baseName = string.IsNullOrWhiteSpace(name) ? "Slave" : name;
        var unique = string.IsNullOrWhiteSpace(name) ? "Slave 1" : name;
        for (int i = 2; Slaves.Any(s => s.Name.Equals(unique, StringComparison.OrdinalIgnoreCase)); i++) unique = $"{baseName} {i}";
        var row = new SlaveRow { Name = unique, Host = host, Port = port == 0 || port.ToString(CultureInfo.InvariantCulture) == Port ? "" : port.ToString(CultureInfo.InvariantCulture), Parent = ThisPc };
        var spot = ScreenLayoutModel.FreeSpots(Slaves, row).First();
        (row.Parent, row.Edge) = (spot.Parent, spot.Edge);
        Slaves.Add(row);
        return row;
    }

    public void RemoveSlave(SlaveRow row)
    {
        foreach (var child in Slaves.Where(s => s.Parent == row)) child.Parent = row.Parent;
        foreach (var m in Macros.Where(m => m.Target.Equals(row.Name, StringComparison.OrdinalIgnoreCase))) m.Target = MacroEntry.TargetActive;
        Slaves.Remove(row);
    }
}

/// <summary>Places the PCs on a grid: this PC at (0,0), every slave one step from the PC it is next to.</summary>
internal static class ScreenLayoutModel
{
    internal readonly record struct Cell(int X, int Y)
    {
        public Cell Step(ScreenEdge e) => e switch
        {
            ScreenEdge.Left => new(X - 1, Y), ScreenEdge.Right => new(X + 1, Y),
            ScreenEdge.Top => new(X, Y - 1), ScreenEdge.Bottom => new(X, Y + 1), _ => this,
        };
    }

    internal readonly record struct Spot(Cell Cell, SlaveRow Parent, ScreenEdge Edge);

    /// <summary>Slaves without a free, reachable place are missing from the result.</summary>
    public static Dictionary<SlaveRow, Cell> Place(IReadOnlyCollection<SlaveRow> slaves)
    {
        var placed = new Dictionary<SlaveRow, Cell> { [SettingsModel.ThisPc] = new(0, 0) };
        var taken = new HashSet<Cell> { new(0, 0) };
        bool progress = true;
        while (progress)
        {
            progress = false;
            foreach (var s in slaves)
            {
                if (placed.ContainsKey(s) || s.Edge == ScreenEdge.None || !placed.TryGetValue(s.Parent ?? SettingsModel.ThisPc, out var at)) continue;
                var cell = at.Step(s.Edge);
                if (!taken.Add(cell)) continue;
                placed[s] = cell;
                progress = true;
            }
        }
        return placed;
    }

    /// <summary>Free places for a slave. It cannot go next to itself or to a PC that depends on it.</summary>
    public static List<Spot> FreeSpots(IReadOnlyCollection<SlaveRow> slaves, SlaveRow moving)
    {
        // The slaves behind it move along, so their current places count as free.
        var placed = Place(slaves.Where(s => !IsBehind(s, moving)).ToList());
        var spots = new List<Spot>();
        foreach (var (row, cell) in placed) // this PC comes first, so it is preferred as neighbour
            foreach (var e in new[] { ScreenEdge.Right, ScreenEdge.Left, ScreenEdge.Top, ScreenEdge.Bottom })
            {
                var c = cell.Step(e);
                if (!placed.ContainsValue(c) && spots.All(s => s.Cell != c)) spots.Add(new(c, row, e));
            }
        return spots;
    }

    /// <summary>Is <paramref name="row"/> the slave itself, or attached to it directly or through others?</summary>
    private static bool IsBehind(SlaveRow row, SlaveRow of)
    {
        SlaveRow? r = row;
        for (int i = 0; r is not null && i < 100; i++, r = r.Parent) if (r == of) return true;
        return false;
    }
}
