using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KvmLink.Core.Config;

public enum Role { Master, Slave }

/// <summary>Key that must be held to cross a screen edge.</summary>
public enum EdgeKey { None, Ctrl, Alt, Shift }

/// <summary>Side of a screen. In the config it says where a slave sits; on the wire it is the slave's entry/exit edge.</summary>
public enum ScreenEdge : byte { None = 0, Left = 1, Right = 2, Top = 3, Bottom = 4 }

/// <summary>A set of screen edges.</summary>
[Flags]
public enum EdgeSet : byte { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }

public static class ScreenEdgeExtensions
{
    public static readonly ScreenEdge[] All = { ScreenEdge.Left, ScreenEdge.Right, ScreenEdge.Top, ScreenEdge.Bottom };

    public static ScreenEdge Opposite(this ScreenEdge e) => e switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        ScreenEdge.Bottom => ScreenEdge.Top,
        _ => ScreenEdge.None,
    };

    public static EdgeSet ToSet(this ScreenEdge e) => e switch
    {
        ScreenEdge.Left => EdgeSet.Left,
        ScreenEdge.Right => EdgeSet.Right,
        ScreenEdge.Top => EdgeSet.Top,
        ScreenEdge.Bottom => EdgeSet.Bottom,
        _ => EdgeSet.None,
    };

    public static bool Contains(this EdgeSet set, ScreenEdge e) => e != ScreenEdge.None && (set & e.ToSet()) != 0;
}

public sealed class KvmConfig
{
    public const string PlaceholderSecret = "change-me-please";
    public const int MinSecretLength = 8;

    public Role Role { get; set; } = Role.Master;

    /// <summary>Port the slave listens on (TCP, and UDP for mouse movement); the master connects to it by default.</summary>
    public int Port { get; set; } = 47110;

    /// <summary>Pre-shared secret. Must be identical on master and all slaves.</summary>
    public string SharedSecret { get; set; } = PlaceholderSecret;

    /// <summary>Answer discovery broadcasts from other KvmLink PCs (machine name, role and port only).</summary>
    public bool Discoverable { get; set; } = true;

    public ClipboardSettings Clipboard { get; set; } = new();
    public MasterSettings Master { get; set; } = new();
    public SlaveSettings Slave { get; set; } = new();

    /// <summary>False for an empty, short or placeholder secret. The agent refuses to connect or listen with one.</summary>
    [JsonIgnore]
    public bool HasUsableSecret =>
        !string.IsNullOrWhiteSpace(SharedSecret) && SharedSecret.Length >= MinSecretLength && SharedSecret != PlaceholderSecret;

    public static string GenerateSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_');

    /// <summary>Replaces JSON nulls by defaults, so the rest of the code never has to check.</summary>
    internal KvmConfig Normalize()
    {
        SharedSecret ??= "";
        Clipboard ??= new();
        Master ??= new();
        Slave ??= new();
        Slave.AllowedMasters ??= "";
        Master.ReturnMonitor ??= "Middle";
        Master.Slaves = (Master.Slaves ?? new()).Where(s => s is not null).ToList();
        Master.Macros = (Master.Macros ?? new()).Where(m => m is not null).ToList();
        foreach (var s in Master.Slaves) { s.Name ??= ""; s.Host ??= ""; s.Hotkey ??= ""; s.AttachedTo ??= ""; }
        foreach (var m in Master.Macros) { m.Name ??= ""; m.Hotkey ??= ""; m.Target ??= MacroEntry.TargetActive; m.Script ??= ""; }
        return this;
    }
}

public sealed class ClipboardSettings
{
    public const int LimitMegabytes = 256;

    public bool Enabled { get; set; } = true;

    /// <summary>Also transfer copied files and folders (text and images are always included).</summary>
    public bool Files { get; set; } = true;

    /// <summary>Larger clipboard contents are not transferred.</summary>
    public int MaxMegabytes { get; set; } = 64;

    [JsonIgnore] public int MaxBytes => Math.Clamp(MaxMegabytes, 1, LimitMegabytes) * 1024 * 1024;
}

public sealed class MasterSettings
{
    /// <summary>Where the cursor goes when control returns to the master by hotkey / Ctrl+Alt+Del / lock screen.
    /// "Middle" (middle monitor by X position; primary if the monitor count is even), "Primary", or a 1-based monitor number counted left to right.</summary>
    public string ReturnMonitor { get; set; } = "Middle";

    /// <summary>Pressing Ctrl+Alt+Del while controlling a slave returns keyboard and mouse to the master, cursor centred on ReturnMonitor.</summary>
    public bool ReturnOnCtrlAltDel { get; set; } = true;

    /// <summary>Also return when the master switches to a secure desktop (lock screen, UAC prompt, Ctrl+Alt+Del screen).</summary>
    public bool ReturnOnSecureDesktop { get; set; } = true;

    /// <summary>Hotkey that returns control to the master from any slave.</summary>
    public string ReturnHotkey { get; set; } = "Ctrl+Alt+Home";

    /// <summary>Hotkey that sends a real Ctrl+Alt+Del (secure attention sequence) to the active slave (needs the service on the slave).</summary>
    public string SendCtrlAltDelHotkey { get; set; } = "Ctrl+Alt+Insert";

    /// <summary>Mirror keyboard on/off: everything typed goes to the master and to all connected slaves.</summary>
    public string BroadcastHotkey { get; set; } = "Ctrl+Alt+End";

    /// <summary>Mirror mouse on/off: all connected slaves repeat the movements, clicks and scrolling of the master.</summary>
    public string MirrorMouseHotkey { get; set; } = "Ctrl+Alt+PageDown";

    /// <summary>Locks the master and every connected slave.</summary>
    public string LockAllHotkey { get; set; } = "Ctrl+Alt+L";

    /// <summary>The cursor only crosses a screen edge, in either direction, while this key is held. Hotkeys always work.</summary>
    public EdgeKey EdgeSwitchKey { get; set; } = EdgeKey.None;

    /// <summary>Cursor must push against the edge this long before switching (0 = immediate).</summary>
    public int EdgeSwitchDelayMs { get; set; } = 0;

    /// <summary>Hide the parked master cursor while a slave is controlled.</summary>
    public bool HideCursor { get; set; } = true;

    /// <summary>Send mouse movement over UDP (falls back to TCP by itself when UDP does not get through).</summary>
    public bool UdpMouse { get; set; } = true;

    public List<SlaveEntry> Slaves { get; set; } = new();
    public List<MacroEntry> Macros { get; set; } = new();
}

public sealed class SlaveEntry
{
    public string Name { get; set; } = "Slave";
    public string Host { get; set; } = "";
    /// <summary>0 = use the global Port.</summary>
    public int Port { get; set; }
    /// <summary>Name of the slave this one sits next to. Empty = next to the master.</summary>
    public string AttachedTo { get; set; } = "";
    /// <summary>Which edge of the master's screen (or of the AttachedTo slave) leads to this slave.</summary>
    public ScreenEdge Edge { get; set; } = ScreenEdge.Right;
    /// <summary>Optional hotkey that jumps straight to this slave (cursor centred), e.g. "Ctrl+Alt+F1".</summary>
    public string Hotkey { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class MacroEntry
{
    public const string TargetActive = "Active", TargetAll = "All", TargetMaster = "Master";

    public string Name { get; set; } = "Macro";
    public string Hotkey { get; set; } = "";
    /// <summary>"Active" (the PC being controlled), "All" (master and every connected slave), "Master", or a slave name.</summary>
    public string Target { get; set; } = TargetActive;
    /// <summary>Text to type, with keys in braces: "{Win+R}{Wait 300}notepad{Enter}".</summary>
    public string Script { get; set; } = "";
}

public sealed class SlaveSettings
{
    /// <summary>Comma-separated host names or IP addresses allowed to control this PC. Empty = any machine that knows the secret.</summary>
    public string AllowedMasters { get; set; } = "";
}

public static class ConfigStore
{
    /// <summary>Settings and logs. The portable version moves this next to its exe, before anything else runs.</summary>
    public static string DataDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "KvmLink");

    public static string DefaultPath => Path.Combine(DataDir, "config.json");

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Loads the config; creates it with a random secret when it does not exist yet.</summary>
    /// <exception cref="InvalidDataException">The file is not valid JSON.</exception>
    public static KvmConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
        {
            var cfg = new KvmConfig { SharedSecret = KvmConfig.GenerateSecret() };
            try { Save(cfg, path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* read-only location: just use defaults */ }
            return cfg;
        }

        // The file may be mid-write by the tray app; retry briefly.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return (JsonSerializer.Deserialize<KvmConfig>(File.ReadAllText(path), JsonOptions) ?? new KvmConfig()).Normalize();
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"{path} is not valid: {ex.Message}", ex);
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(100);
            }
        }
    }

    public static void Save(KvmConfig cfg, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
