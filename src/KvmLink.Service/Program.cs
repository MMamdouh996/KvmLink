using System.Runtime.InteropServices;
using KvmLink.Core.Diagnostics;
using KvmLink.Service;
using static KvmLink.Service.ServiceNative;

// KvmLink.Service — a minimal native Windows service host (no NuGet packages).
// Installed by scripts\install.ps1 as "KvmLink" (LocalSystem, automatic start).

Log.Init("service");
AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);

var host = new ServiceHost();
var table = new[]
{
    new SERVICE_TABLE_ENTRY { lpServiceName = ServiceHost.Name, lpServiceProc = Marshal.GetFunctionPointerForDelegate(host.MainProc) },
    new SERVICE_TABLE_ENTRY { lpServiceName = null, lpServiceProc = IntPtr.Zero },
};

if (!StartServiceCtrlDispatcher(table))
{
    int err = Marshal.GetLastWin32Error();
    Log.Error($"StartServiceCtrlDispatcher failed ({err}). This program must be started by the Service Control Manager (run scripts\\install.ps1).");
    return err;
}
GC.KeepAlive(host);
return 0;

internal sealed class ServiceHost
{
    public const string Name = "KvmLink";

    public readonly ServiceMainProc MainProc;
    private readonly HandlerExProc _handlerProc;
    private readonly ManualResetEventSlim _stopEvent = new();
    private readonly AgentSupervisor _supervisor = new();
    private IntPtr _statusHandle;
    private SERVICE_STATUS _status = new() { dwServiceType = SERVICE_WIN32_OWN_PROCESS };

    public ServiceHost()
    {
        MainProc = ServiceMain;
        _handlerProc = Handler;
    }

    private void ServiceMain(uint argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(Name, _handlerProc, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero) { Log.Error("RegisterServiceCtrlHandlerEx failed"); return; }

        SetState(SERVICE_START_PENDING, 0);
        Log.Info("Service starting");
        _supervisor.Start();
        SetState(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_SESSIONCHANGE);

        _stopEvent.Wait();

        _supervisor.Stop();
        Log.Info("Service stopped");
        SetState(SERVICE_STOPPED, 0);
    }

    private uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                SetState(SERVICE_STOP_PENDING, 0, waitHintMs: 12000);
                _stopEvent.Set();
                break;
            case SERVICE_CONTROL_SESSIONCHANGE:
                _supervisor.Poke();
                break;
            case SERVICE_CONTROL_INTERROGATE:
                break;
        }
        return 0; // NO_ERROR
    }

    private void SetState(uint state, uint accepted, uint waitHintMs = 0)
    {
        _status.dwCurrentState = state;
        _status.dwControlsAccepted = accepted;
        _status.dwWaitHint = waitHintMs;
        _status.dwCheckPoint = state is SERVICE_RUNNING or SERVICE_STOPPED ? 0 : _status.dwCheckPoint + 1;
        SetServiceStatus(_statusHandle, ref _status);
    }
}
