using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;

namespace KvmLink.Portable;

/// <summary>
/// The portable version: one exe that is the tray app, and that starts itself a second time as the agent.
/// Two processes, because a busy window must never delay the keyboard and mouse hooks.
/// </summary>
internal static class Program
{
    private const string AgentSwitch = "-agent";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains(AgentSwitch)) return AgentProgram.Run(args);

        // After "Restart as administrator": let the old one finish first.
        int w = Array.IndexOf(args, "-wait");
        if (w >= 0 && w + 1 < args.Length && int.TryParse(args[w + 1], out int old))
            try { using var p = Process.GetProcessById(old); p.WaitForExit(15_000); } catch (ArgumentException) { /* already gone */ }

        // An installed KvmLink has its own agent and its own settings; two at once would fight over the mouse.
        if (Process.GetProcessesByName("KvmLink.Agent").Length > 0)
        {
            MessageBox.Show("KvmLink is already installed and running on this PC. Use its tray icon, or uninstall it before you use the portable version.",
                "KvmLink", MessageBoxButton.OK, MessageBoxImage.Information);
            return 1;
        }

        ConfigStore.DataDir = FindDataDir();
        var app = new KvmLink.Tray.App { StartAgent = () => new AgentProcess(ConfigStore.DataDir) };
        app.InitializeComponent();
        return app.Run();
    }

    /// <summary>"KvmLink-Data" next to the exe, or in the user's profile when that place is read-only.</summary>
    private static string FindDataDir()
    {
        var dir = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "KvmLink-Data");
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return dir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KvmLink");
        }
    }

    /// <summary>Keeps the agent running until disposed. The agent also stops by itself when this process ends.</summary>
    private sealed class AgentProcess : IDisposable
    {
        private readonly string _dataDir;
        private readonly string _stopName = $@"Local\KvmLink.Stop.{Guid.NewGuid():N}";
        private readonly EventWaitHandle _stop;
        private readonly Thread _thread;

        public AgentProcess(string dataDir)
        {
            _dataDir = dataDir;
            _stop = new EventWaitHandle(false, EventResetMode.ManualReset, _stopName);
            _thread = new Thread(Loop) { IsBackground = true, Name = "AgentProcess" };
            _thread.Start();
        }

        private void Loop()
        {
            do
            {
                try
                {
                    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                    foreach (var a in new[] { AgentSwitch, "-data", _dataDir, "-parent", Environment.ProcessId.ToString(), "-stop-event", _stopName })
                        start.ArgumentList.Add(a);
                    using var p = Process.Start(start)!;
                    p.WaitForExit();
                    if (!_stop.WaitOne(0)) Log.Warn($"Agent exited (code {p.ExitCode}); restarting");
                }
                catch (Exception ex) { Log.Error("Agent could not be started", ex); }
            }
            while (!_stop.WaitOne(3000));
        }

        public void Dispose()
        {
            _stop.Set();
            _thread.Join(6000); // gives the agent time to release keys on the slave
        }
    }
}
