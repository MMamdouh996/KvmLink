using KvmLink.Core.Protocol;

namespace KvmLink.Agent;

internal interface IAgentRole : IDisposable
{
    void Start();
    AgentStatus GetStatus();
    event Action? StatusChanged;

    /// <summary>A command from the tray (switch, broadcast, macro...).</summary>
    void Execute(AgentCommand cmd);

    /// <summary>The user copied something on this PC.</summary>
    void OnClipOffered();

    /// <summary>The tray delivers the content asked for with IClipPort.Request().</summary>
    void OnClipData(byte[] blob);
}

/// <summary>Clipboard access. The tray does the real work, because it runs as the user; the agent runs as SYSTEM.</summary>
internal interface IClipPort
{
    /// <summary>Ask for the current clipboard content; the answer arrives in IAgentRole.OnClipData.</summary>
    void Request();
    /// <summary>Put content from another PC on this PC's clipboard.</summary>
    void Deliver(byte[] blob);
}
