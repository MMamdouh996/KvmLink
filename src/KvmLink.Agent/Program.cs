using System.Diagnostics;
using KvmLink.Agent;
using KvmLink.Agent.Native;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;

return AgentProgram.Run(args);

internal static class AgentProgram
{
    internal static int Run(string[] args)
    {

        // KvmLink.Agent
        //   -console          open a console window with live log output (development / testing without the service)
        //   -config <path>    use another config file (default %ProgramData%\KvmLink\config.json)
        //   -data <folder>    folder for settings and logs (portable version)
        //   -configure        create or change the config file and exit: [-role Master|Slave] [-port N]; the secret comes from
        //                     the environment variable KVMLINK_SECRET (a command line is visible to other programs)
        //   Used by the service when it launches the agent as SYSTEM in the user's session:
        //   -parent <pid>     stop when that process ends
        //   -stop-event <n>   stop when that event is set

        bool Has(string name) => args.Any(a => a.TrimStart('-').Equals(name, StringComparison.OrdinalIgnoreCase));
        string? Value(string name)
        {
            int i = Array.FindIndex(args, a => a.StartsWith('-') && a.TrimStart('-').Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        if (Value("data") is { } data) ConfigStore.DataDir = data;
        bool console = Has("console");
        string configPath = Path.GetFullPath(Value("config") ?? ConfigStore.DefaultPath);
        if (Has("configure")) return Configure();

        if (console) Win32.AllocConsole();
        try { Win32.SetProcessDpiAwarenessContext(Win32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }
        Log.Init("agent");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);

        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(true, @"Global\KvmLink.Agent", out bool created);
            if (!created) { Log.Warn("Another KvmLink agent is already running. Exiting."); return 1; }
        }
        catch (UnauthorizedAccessException)
        {
            Log.Warn("Another KvmLink agent (probably the service) is already running. Stop the service to use -console.");
            return 1;
        }

        Win32.ProcessIdToSessionId((uint)Environment.ProcessId, out var session);
        Log.Info($"KvmLink agent {typeof(AgentHost).Assembly.GetName().Version} starting (session {session}, " +
                 $"{(Has("parent") ? "launched by service" : "standalone")}, user {Environment.UserName}, config {configPath})");

        using (var host = new AgentHost(configPath))
        {
            var exit = new ManualResetEvent(false);
            if (console)
            {
                Console.WriteLine("Press Ctrl+C to quit.");
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; exit.Set(); };
            }
            if (int.TryParse(Value("parent"), out int parentId))
            {
                // Without this, an agent whose service crashed would block the one started by the next service.
                try
                {
                    var parent = Process.GetProcessById(parentId);
                    parent.EnableRaisingEvents = true;
                    parent.Exited += (_, _) => exit.Set();
                }
                catch (Exception ex) { Log.Warn($"The service is gone ({ex.Message})"); exit.Set(); }
            }
            var waits = new List<WaitHandle> { exit };
            if (Value("stop-event") is { } ev && EventWaitHandle.TryOpenExisting(ev, out var stop)) waits.Add(stop);

            host.Start();
            WaitHandle.WaitAny(waits.ToArray());
            Log.Info("Agent stopping");
        }
        GC.KeepAlive(mutex);
        return 0;

        int Configure()
        {
            Log.Init("configure");
            try
            {
                var cfg = ConfigStore.Load(configPath);
                if (Value("role") is { } r) cfg.Role = Enum.Parse<Role>(r, ignoreCase: true);
                if (Value("port") is { } p) cfg.Port = int.Parse(p);
                if (Environment.GetEnvironmentVariable("KVMLINK_SECRET") is { Length: > 0 } s) cfg.SharedSecret = s;
                if (!cfg.HasUsableSecret) cfg.SharedSecret = KvmConfig.GenerateSecret();
                ConfigStore.Save(cfg, configPath);
                return 0;
            }
            catch (Exception ex)
            {
                Log.Error("Configure failed", ex);
                return 1;
            }
        }
    }
}
