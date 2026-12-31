using KvmLink.Core.Input;
using KvmLink.Core.Net;

namespace KvmLink.Core.Config;

public sealed record ConfigIssue(bool IsError, string Message);

/// <summary>Checks a configuration before the tray saves it. Errors block saving; warnings can be accepted.</summary>
public static class ConfigValidator
{
    public static List<ConfigIssue> Validate(KvmConfig cfg)
    {
        var issues = new List<ConfigIssue>();
        void Error(string m) => issues.Add(new(true, m));
        void Warn(string m) => issues.Add(new(false, m));

        if (cfg.Port is < 1 or > 65535) Error("The TCP port must be between 1 and 65535.");
        if (!cfg.HasUsableSecret) Error($"The shared secret must have at least {KvmConfig.MinSecretLength} characters and must not be the placeholder. Use Generate for a strong one.");
        else if (cfg.SharedSecret.Length < 16) Warn("The shared secret is short. 16 characters or more is safer, because anyone who has it can control this PC.");
        if (cfg.Clipboard.MaxMegabytes is < 1 or > ClipboardSettings.LimitMegabytes) Error($"The clipboard limit must be between 1 and {ClipboardSettings.LimitMegabytes} MB.");
        foreach (var a in SplitList(cfg.Slave.AllowedMasters))
            if (!AllowedPeers.IsValidEntry(a)) Error($"Allowed masters: '{a}' is not a host name or IP address.");

        var ms = cfg.Master;
        if (ms.EdgeSwitchDelayMs is < 0 or > 5000) Error("The edge switch delay must be between 0 and 5000 ms.");
        if (!ms.ReturnMonitor.Equals("Middle", StringComparison.OrdinalIgnoreCase) && !ms.ReturnMonitor.Equals("Primary", StringComparison.OrdinalIgnoreCase)
            && !(int.TryParse(ms.ReturnMonitor, out int mon) && mon >= 1))
            Error("The return monitor must be Middle, Primary or a monitor number.");

        // ---- Hotkeys ----
        var used = new Dictionary<Hotkey, string>();
        void CheckHotkey(string? text, string what)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var hk = Hotkey.Parse(text);
            if (hk is null) Error($"{what}: '{text}' is not a valid hotkey (example: Ctrl+Alt+F1).");
            else if (hk.IsCtrlAltDel) Error($"{what}: Ctrl+Alt+Del belongs to Windows and cannot be a hotkey.");
            else if (hk.WouldBlockTyping) Error($"{what}: '{text}' needs Ctrl, Alt or Win, otherwise that key could no longer be typed.");
            else if (!used.TryAdd(hk, what)) Error($"{what} and {used[hk]} use the same hotkey ({text}).");
        }
        CheckHotkey(ms.ReturnHotkey, "Return to master");
        CheckHotkey(ms.SendCtrlAltDelHotkey, "Send Ctrl+Alt+Del");
        CheckHotkey(ms.BroadcastHotkey, "Mirror keyboard");
        CheckHotkey(ms.MirrorMouseHotkey, "Mirror mouse");
        CheckHotkey(ms.LockAllHotkey, "Lock all PCs");

        // ---- Slaves ----
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in ms.Slaves)
        {
            var label = string.IsNullOrWhiteSpace(s.Name) ? "(unnamed slave)" : s.Name;
            if (string.IsNullOrWhiteSpace(s.Name)) Error("Every slave needs a name.");
            else if (!names.Add(s.Name)) Error($"Two slaves are called '{s.Name}'.");
            else if (IsReservedName(s.Name)) Error($"'{s.Name}' is a reserved word and cannot be a slave name.");
            if (s.Enabled && string.IsNullOrWhiteSpace(s.Host)) Error($"{label}: enter its host name or IP address.");
            if (s.Port is < 0 or > 65535) Error($"{label}: the port must be 0 (default) to 65535.");
            CheckHotkey(s.Hotkey, label);
        }
        foreach (var s in ms.Slaves.Where(s => !string.IsNullOrWhiteSpace(s.AttachedTo)))
        {
            var parent = FindSlave(ms.Slaves, s.AttachedTo);
            if (parent is null) Error($"{s.Name} is placed next to '{s.AttachedTo}', which does not exist.");
            else if (HasCycle(ms.Slaves, s)) Error($"{s.Name}: slaves are placed next to each other in a circle. One of them must be next to the master.");
            else if (s.Edge != ScreenEdge.None && s.Edge == parent.Edge.Opposite())
                Error($"{s.Name} is on the {s.Edge} side of {parent.Name}, but that side leads back.");
        }
        foreach (var g in ms.Slaves.Where(s => s.Enabled && s.Edge != ScreenEdge.None)
                     .GroupBy(s => (Parent: (s.AttachedTo ?? "").ToUpperInvariant(), s.Edge)).Where(g => g.Count() > 1))
            Warn($"{string.Join(" and ", g.Select(s => s.Name))} share the same position. Only the first one that is online is reached with the mouse.");

        // ---- Macros ----
        foreach (var m in ms.Macros)
        {
            var label = string.IsNullOrWhiteSpace(m.Name) ? "(unnamed macro)" : $"Macro {m.Name}";
            if (string.IsNullOrWhiteSpace(m.Name)) Error("Every macro needs a name.");
            CheckHotkey(m.Hotkey, label);
            if (!IsReservedName(m.Target) && FindSlave(ms.Slaves, m.Target) is null) Error($"{label}: unknown target '{m.Target}'.");
            try { MacroScript.Parse(m.Script); }
            catch (FormatException ex) { Error($"{label}: {ex.Message}"); }
        }
        foreach (var g in ms.Macros.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0 && g.Count() > 1))
            Error($"Two macros are called '{g.Key}'.");
        return issues;
    }

    public static IEnumerable<string> SplitList(string? s) =>
        (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static SlaveEntry? FindSlave(IEnumerable<SlaveEntry> slaves, string? name) =>
        slaves.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool IsReservedName(string n) =>
        new[] { MacroEntry.TargetActive, MacroEntry.TargetAll, MacroEntry.TargetMaster }.Contains(n, StringComparer.OrdinalIgnoreCase);

    public static bool HasCycle(IReadOnlyList<SlaveEntry> slaves, SlaveEntry start)
    {
        var cur = start;
        for (int i = 0; i <= slaves.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(cur.AttachedTo)) return false;
            if (FindSlave(slaves, cur.AttachedTo) is not { } next) return false;
            cur = next;
        }
        return true;
    }
}
