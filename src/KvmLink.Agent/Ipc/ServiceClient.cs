using System.IO.Pipes;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Protocol;

namespace KvmLink.Agent.Ipc;

/// <summary>Asks the KvmLink service (session 0, LocalSystem) to do things only a service may do.</summary>
internal static class ServiceClient
{
    /// <summary>Generate a real Ctrl+Alt+Del on this PC. Windows only allows SendSAS from a service.</summary>
    public static void RequestSas()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeNames.Service, PipeDirection.Out);
            pipe.Connect(1000);
            using var w = new StreamWriter(pipe);
            w.WriteLine("SAS");
            w.Flush();
            Log.Info("Requested Ctrl+Alt+Del from service");
        }
        catch (Exception ex)
        {
            Log.Warn($"Cannot send Ctrl+Alt+Del: KvmLink service not reachable ({ex.Message}). Install the service to use this feature.");
        }
    }
}
