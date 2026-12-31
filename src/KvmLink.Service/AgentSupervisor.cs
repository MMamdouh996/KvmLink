using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Protocol;
using static KvmLink.Service.ServiceNative;

namespace KvmLink.Service;

/// <summary>
/// Keeps exactly one KvmLink.Agent running as LocalSystem inside the active console session
/// (relaunching on crash, logon/logoff and fast-user-switching), and serves Ctrl+Alt+Del requests.
/// Running the agent as SYSTEM in the user's session is what allows it to attach to the Winlogon
/// desktop and inject input on the lock screen, UAC prompts and the Ctrl+Alt+Del screen.
/// </summary>
internal sealed class AgentSupervisor
{
    private readonly string _agentPath = Path.Combine(AppContext.BaseDirectory, "KvmLink.Agent.exe");
    private readonly AutoResetEvent _poke = new(false);
    private volatile bool _stopping;
    private Thread? _loop, _sasThread;
    private Process? _agent;
    private EventWaitHandle? _agentStop;
    private bool _exitReported;
    private uint _agentSession = INVALID_SESSION;
    private DateTime _lastLaunch = DateTime.MinValue;

    public void Start()
    {
        _loop = new Thread(Loop) { IsBackground = true, Name = "AgentSupervisor" };
        _loop.Start();
        _sasThread = new Thread(SasServer) { IsBackground = true, Name = "SasPipe" };
        _sasThread.Start();
    }

    /// <summary>Called on session change notifications to react immediately.</summary>
    public void Poke() => _poke.Set();

    public void Stop()
    {
        _stopping = true;
        _poke.Set();
        _loop?.Join(9000);
    }

    private void Loop()
    {
        Log.Info($"Supervisor started; agent = {_agentPath}");
        while (!_stopping)
        {
            try { EnsureAgent(); }
            catch (Exception ex) { Log.Error("Supervisor error", ex); }
            _poke.WaitOne(2000);
        }
        KillAgent();
        Log.Info("Supervisor stopped");
    }

    private void EnsureAgent()
    {
        uint session = WTSGetActiveConsoleSessionId();
        if (session == INVALID_SESSION) return; // switching sessions right now

        bool alive = _agent is { HasExited: false };
        if (alive && _agentSession == session) return;

        if (alive) { Log.Info($"Console session changed {_agentSession} -> {session}; restarting agent"); KillAgent(); }
        else if (_agent is not null && !_exitReported) { _exitReported = true; Log.Warn($"Agent exited (code {SafeExitCode(_agent)}); restarting"); }

        if (DateTime.UtcNow - _lastLaunch < TimeSpan.FromSeconds(3)) return; // crash-loop throttle
        _lastLaunch = DateTime.UtcNow;
        Launch(session);
    }

    private void Launch(uint session)
    {
        if (!File.Exists(_agentPath)) { Log.Error($"Agent not found at {_agentPath}"); return; }

        IntPtr token = IntPtr.Zero, dup = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ALL_ACCESS, out token)) throw new Win32Exception();
            if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out dup)) throw new Win32Exception();
            if (!SetTokenInformation(dup, TokenSessionId, ref session, sizeof(uint))) throw new Win32Exception();

            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
            // The random name keeps other programs from finding or occupying the event; only SYSTEM and administrators may set it.
            var stopName = $@"Global\KvmLink.Stop.{Guid.NewGuid():N}";
            _agentStop?.Dispose();
            _agentStop = new EventWaitHandle(false, EventResetMode.ManualReset, stopName);
            var cmd = $"\"{_agentPath}\" -parent {Environment.ProcessId} -stop-event {stopName}";
            if (!CreateProcessAsUser(dup, _agentPath, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, AppContext.BaseDirectory, ref si, out var pi))
                throw new Win32Exception();

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            _agent = Process.GetProcessById(pi.dwProcessId);
            _agentSession = session;
            _exitReported = false;
            Log.Info($"Agent started in session {session} (pid {pi.dwProcessId})");
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to launch agent in session {session}", ex);
        }
        finally
        {
            if (dup != IntPtr.Zero) CloseHandle(dup);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    private void KillAgent()
    {
        if (_agent is null) return;
        try
        {
            if (!_agent.HasExited)
            {
                // Ask first: a clean stop releases keys that are still pressed on the slave.
                _agentStop?.Set();
                if (!_agent.WaitForExit(4000)) { Log.Warn("Agent did not stop in time"); _agent.Kill(); _agent.WaitForExit(3000); }
            }
        }
        catch (Exception ex) { Log.Warn($"Could not stop agent: {ex.Message}"); }
        _agent.Dispose();
        _agent = null;
        _agentSession = INVALID_SESSION;
    }

    private static string SafeExitCode(Process p) { try { return p.ExitCode.ToString(); } catch { return "?"; } }

    /// <summary>The agent (running as SYSTEM) writes "SAS" here to get a real Ctrl+Alt+Del on this PC.
    /// Default pipe DACL: only SYSTEM/Administrators may write, everyone else read-only.</summary>
    private void SasServer()
    {
        while (!_stopping)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeNames.Service, PipeDirection.In, 1, PipeTransmissionMode.Byte);
                pipe.WaitForConnection();
                using var r = new StreamReader(pipe);
                var cmd = r.ReadLine();
                if (cmd == "SAS")
                {
                    Log.Info("Generating Ctrl+Alt+Del (SendSAS)");
                    SendSAS(false);
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"SAS pipe: {ex.Message}");
                Thread.Sleep(1000);
            }
        }
    }
}
