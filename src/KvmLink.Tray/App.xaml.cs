using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Protocol;

namespace KvmLink.Tray;

public partial class App : Application
{
    private const string ShowSettingsEvent = @"Local\KvmLink.ShowSettings";

    /// <summary>Set by the portable version: starts its agent, and stops it again on exit.</summary>
    internal Func<IDisposable>? StartAgent { get; init; }
    internal bool Portable => StartAgent is not null;

    private IDisposable? _ownAgent;
    private EventWaitHandle? _showSettings;
    private Mutex? _mutex;
    private TrayIcon? _tray;
    private AgentClient? _agent;
    private ClipboardBridge? _clipboard;
    private SettingsWindow? _settings;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, @"Local\KvmLink.Tray", out bool created);
        _showSettings = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSettingsEvent);
        if (!created)
        {
            _showSettings.Set(); // already running: open its settings instead
            Shutdown();
            return;
        }
        ThreadPool.RegisterWaitForSingleObject(_showSettings, (_, _) => Dispatcher.BeginInvoke(ShowSettings), null, Timeout.Infinite, executeOnlyOnce: false);

        Log.Init("tray");
        DispatcherUnhandledException += (_, a) => { Log.Error("Tray error", a.Exception); a.Handled = true; };

        bool firstRun = Portable && !File.Exists(ConfigStore.DefaultPath);
        if (firstRun) SettingsModel.Load(); // creates the file before the agent looks for it
        _ownAgent = StartAgent?.Invoke();

        _agent = new AgentClient();
        _tray = new TrayIcon(this, _agent);
        _clipboard = new ClipboardBridge(_agent, Dispatcher);
        _agent.StatusUpdated += s => Dispatcher.BeginInvoke(() =>
        {
            _tray?.Update(s);
            _settings?.UpdateStatus(s);
        });
        _agent.Start();

        if (firstRun || e.Args.Any(a => a.TrimStart('-').Equals("settings", StringComparison.OrdinalIgnoreCase)))
            ShowSettings();
    }

    public void ShowSettings()
    {
        if (_settings is null)
        {
            _settings = new SettingsWindow(SettingsModel.Load(), _agent);
            _settings.Closed += (_, _) => _settings = null;
            _settings.UpdateStatus(_agent?.Last);
        }
        _settings.Show();
        if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
        _settings.Activate();
    }

    public void ExitApp()
    {
        _clipboard?.Dispose();
        _tray?.Dispose();
        _agent?.Dispose();
        _ownAgent?.Dispose();
        Shutdown();
    }

    /// <summary>Portable version: administrator programs only accept input from a program with the same rights.</summary>
    internal void RestartAsAdministrator()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"-wait {Environment.ProcessId}") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception) { return; } // the user said no
        ExitApp();
    }
}
