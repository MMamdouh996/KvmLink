using System.Globalization;
using System.Text;
using KvmLink.Core.Protocol;

namespace KvmLink.Core.Input;

/// <summary>One macro action: either a message for the target PC or a pause.</summary>
public readonly record struct MacroStep(Msg? Message, int WaitMs);

/// <summary>
/// Macro syntax: plain text is typed as is; braces hold keys and pauses.
/// "{Win+R}{Wait 300}notepad{Enter}" ; "{Ctrl+C}" ; "{Win}" ; "{{}" and "{}}" type a literal brace.
/// </summary>
public static class MacroScript
{
    public const int MaxWaitMs = 10_000;
    private const int TextChunk = 200;

    public static List<MacroStep> Parse(string script)
    {
        var steps = new List<MacroStep>();
        var text = new StringBuilder();
        script = script.Replace("\r\n", "\n").Replace('\r', '\n');

        void FlushText()
        {
            if (text.Length > 0) steps.Add(new(new TextMsg(text.ToString()), 0));
            text.Clear();
        }

        for (int i = 0; i < script.Length; i++)
        {
            char c = script[i];
            if (c is '\n' or '\t')
            {
                FlushText();
                AddTap(steps, Mods.None, c == '\n' ? 0x0D : 0x09);
            }
            else if (c == '}') throw new FormatException("Unexpected '}'. Write {}} to type a brace.");
            else if (c == '{')
            {
                // "{{}" and "{}}" are literal braces.
                if (i + 2 < script.Length && script[i + 1] is '{' or '}' && script[i + 2] == '}') { text.Append(script[i + 1]); i += 2; continue; }
                int end = script.IndexOf('}', i);
                if (end < 0) throw new FormatException("'{' without a closing '}'.");
                FlushText();
                AddToken(steps, script[(i + 1)..end].Trim());
                i = end;
            }
            else
            {
                text.Append(c);
                // Split long text, but never between the two halves of a surrogate pair.
                if (text.Length >= TextChunk && !char.IsHighSurrogate(c)) FlushText();
            }
        }
        FlushText();
        return steps;
    }

    private static void AddToken(List<MacroStep> steps, string token)
    {
        if (token.StartsWith("wait ", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(token.AsSpan(5), NumberStyles.None | NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture, out int ms) || ms is < 1 or > MaxWaitMs)
                throw new FormatException($"'{{{token}}}': the pause must be 1 to {MaxWaitMs} milliseconds.");
            steps.Add(new(null, ms));
            return;
        }
        if (Hotkey.Parse(token) is { } hk)
        {
            if (hk.IsCtrlAltDel) throw new FormatException("Windows does not let macros press Ctrl+Alt+Del.");
            AddTap(steps, hk.Mods, hk.Vk);
        }
        else if (Hotkey.ParseModifier(token) is var mod and not Mods.None) AddTap(steps, Mods.None, ModifierVk(mod));
        else throw new FormatException($"Unknown key '{{{token}}}'.");
    }

    private static void AddTap(List<MacroStep> steps, Mods mods, int vk)
    {
        var held = new[] { Mods.Ctrl, Mods.Alt, Mods.Shift, Mods.Win }.Where(m => mods.HasFlag(m)).Select(ModifierVk).ToList();
        foreach (var m in held) steps.Add(new(Key(m, true), 0));
        steps.Add(new(Key(vk, true), 0));
        steps.Add(new(Key(vk, false), 0));
        for (int i = held.Count - 1; i >= 0; i--) steps.Add(new(Key(held[i], false), 0));
    }

    private static int ModifierVk(Mods m) => m switch { Mods.Ctrl => 0xA2, Mods.Alt => 0xA4, Mods.Shift => 0xA0, _ => 0x5B };

    public static KeyMsg Key(int vk, bool down) => new((ushort)vk, 0, IsExtended(vk), down);

    private static bool IsExtended(int vk) =>
        vk is >= 0x21 and <= 0x28 or 0x2C or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0xA3 or 0xA5;
}
