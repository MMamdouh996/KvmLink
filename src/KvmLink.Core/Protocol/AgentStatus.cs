namespace KvmLink.Core.Protocol;

/// <summary>Status the agent publishes to the tray over the "KvmLink.Status" named pipe.</summary>
public sealed class AgentStatus
{
    public string Role { get; set; } = "";
    public string Machine { get; set; } = Environment.MachineName;
    /// <summary>Master: name of the slave currently controlled, or null. Slave: name of the connected master, or null.</summary>
    public string? Active { get; set; }
    /// <summary>Slave: the master is controlling this PC right now.</summary>
    public bool Controlled { get; set; }
    /// <summary>Master: the keyboard is mirrored to all slaves.</summary>
    public bool Broadcast { get; set; }
    /// <summary>Master: the mouse is mirrored to all slaves.</summary>
    public bool MirrorMouse { get; set; }
    public List<PeerStatus> Peers { get; set; } = new();
    public List<string> Macros { get; set; } = new();
    public string? LastEvent { get; set; }
    /// <summary>A problem the user has to solve (bad config, port in use, unusable secret), or null.</summary>
    public string? Error { get; set; }
}

public sealed class PeerStatus
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public bool Connected { get; set; }
    public double? LatencyMs { get; set; }
    /// <summary>Mouse movement currently travels over UDP.</summary>
    public bool Udp { get; set; }
    public string? Error { get; set; }
}

/// <summary>Tray -> agent.</summary>
public sealed record AgentCommand(string Name, string? Arg = null)
{
    public const string Home = "home", Switch = "switch", Sas = "sas", Broadcast = "broadcast", Macro = "macro", Discover = "discover", LockAll = "lock", MirrorMouse = "mirror-mouse";
}

public static class PipeNames
{
    public const string Status = "KvmLink.Status";
    public const string Service = "KvmLink.Service";
}
