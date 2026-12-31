using System.Globalization;

namespace KvmLink.Core.Input;

[Flags]
public enum Mods { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Win = 8 }

/// <summary>A hotkey such as "Ctrl+Alt+Home" or "Ctrl+Shift+F1". Matches when exactly these modifiers are held.</summary>
public sealed record Hotkey(Mods Mods, int Vk)
{
    public const int VkDelete = 0x2E;

    private static readonly Dictionary<string, int> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Home"] = 0x24, ["End"] = 0x23, ["Insert"] = 0x2D, ["Ins"] = 0x2D, ["Delete"] = 0x2E, ["Del"] = 0x2E,
        ["PageUp"] = 0x21, ["PgUp"] = 0x21, ["PageDown"] = 0x22, ["PgDn"] = 0x22,
        ["Left"] = 0x25, ["Up"] = 0x26, ["Right"] = 0x27, ["Down"] = 0x28,
        ["Pause"] = 0x13, ["ScrollLock"] = 0x91, ["Space"] = 0x20, ["Tab"] = 0x09, ["Esc"] = 0x1B, ["Escape"] = 0x1B,
        ["Enter"] = 0x0D, ["Backspace"] = 0x08, ["PrintScreen"] = 0x2C,
        ["Num0"] = 0x60, ["Num1"] = 0x61, ["Num2"] = 0x62, ["Num3"] = 0x63, ["Num4"] = 0x64,
        ["Num5"] = 0x65, ["Num6"] = 0x66, ["Num7"] = 0x67, ["Num8"] = 0x68, ["Num9"] = 0x69,
    };

    public static Hotkey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var mods = Mods.None;
        int vk = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var mod = ParseModifier(raw);
            if (mod != Mods.None) { mods |= mod; continue; }
            if (vk != 0) return null; // two non-modifier keys
            vk = ParseKey(raw);
            if (vk == 0) return null;
        }
        return vk == 0 ? null : new Hotkey(mods, vk);
    }

    public static Mods ParseModifier(string s) => s.ToLowerInvariant() switch
    {
        "ctrl" or "control" => Mods.Ctrl,
        "alt" => Mods.Alt,
        "shift" => Mods.Shift,
        "win" or "windows" => Mods.Win,
        _ => Mods.None,
    };

    private static int ParseKey(string raw)
    {
        if (Named.TryGetValue(raw, out var n)) return n;
        if (raw.Length == 1 && char.IsAsciiLetterOrDigit(raw[0])) return char.ToUpperInvariant(raw[0]);
        if (raw[0] is 'F' or 'f' && int.TryParse(raw.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int f) && f is >= 1 and <= 24)
            return 0x70 + f - 1;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(raw.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int x) && x is >= 1 and <= 254)
            return x;
        return 0;
    }

    public bool Matches(int vk, Mods current) => vk == Vk && current == Mods;

    /// <summary>Ctrl+Alt+Del belongs to Windows and can never be used as an ordinary hotkey.</summary>
    public bool IsCtrlAltDel => Vk == VkDelete && Mods.HasFlag(Mods.Ctrl | Mods.Alt);

    /// <summary>A plain letter, digit or editing key would become unusable for typing.</summary>
    public bool WouldBlockTyping => (Mods & ~Mods.Shift) == Mods.None && Vk is not (>= 0x70 and <= 0x87) and not 0x13 and not 0x91;
}
