using KvmLink.Agent.Ipc;
using KvmLink.Agent.Master;
using KvmLink.Agent.Native;
using KvmLink.Agent.Slave;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Net;
using KvmLink.Core.Protocol;

namespace KvmLink.Agent;

/// <summary>Runs the configured role, restarts it when the config file changes, and connects it to the tray.</summary>
internal sealed class AgentHost : IDisposable
{
    private readonly string _configPath;
    private readonly object _gate = new();
    private readonly AgentPipeServer _tray;
    private readonly FileSystemWatcher? _watcher;
    private readonly Timer _reloadTimer;
    private volatile IAgentRole? _role;
    private KvmConfig _cfg = new();
    private CancellationTokenSource? _discovery;
    private string? _configError;
    private bool _disposed;
    private int _searching;

    public AgentHost(string configPath)
    {
        _configPath = configPath;
        _tray = new AgentPipeServer(GetStatus);
        _tray.CommandReceived += OnCommand;
        _tray.ClipOffered += () => _role?.OnClipOffered();
        _tray.ClipDataReceived += blob => _role?.OnClipData(blob);
        _reloadTimer = new Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);

        var dir = Path.GetDirectoryName(configPath)!;
        try
        {
            Directory.CreateDirectory(dir);
            _watcher = new FileSystemWatcher(dir, "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            FileSystemEventHandler onChange = (_, e) =>
            {
                if (string.Equals(e.FullPath, _configPath, StringComparison.OrdinalIgnoreCase))
                    try { _reloadTimer.Change(700, Timeout.Infinite); } catch (ObjectDisposedException) { } // debounce
            };
            _watcher.Changed += onChange;
            _watcher.Created += onChange;
            _watcher.Renamed += (s, e) => onChange(s, e);
        }
        catch (Exception ex) { Log.Warn($"Config watcher disabled: {ex.Message}"); }
    }

    public void Start()
    {
        _tray.Start();
        if (_watcher is not null) _watcher.EnableRaisingEvents = true;
        Reload();
    }

    private AgentStatus GetStatus()
    {
        var st = _role?.GetStatus() ?? new AgentStatus();
        st.Error = _configError ?? st.Error;
        return st;
    }

    private void Reload()
    {
        lock (_gate)
        {
            if (_disposed) return;
            KvmConfig cfg;
            try { cfg = ConfigStore.Load(_configPath); }
            catch (Exception ex)
            {
                // Keep running with the previous settings.
                _configError = $"Settings not loaded: {ex.Message}";
                Log.Error(_configError);
                _tray.Publish();
                return;
            }

            try
            {
                _configError = null;
                _cfg = cfg;
                foreach (var issue in ConfigValidator.Validate(cfg)) Log.Warn($"Config: {issue.Message}");

                _role?.Dispose();
                _role = null;
                IAgentRole role = cfg.Role == Role.Master
                    ? new MasterController(cfg, new WindowsMasterPlatform(), _tray)
                    : new SlaveController(cfg, new WindowsInputSink("SlaveInput"), _tray);
                role.StatusChanged += _tray.Publish;
                _role = role;
                role.Start();
                Log.Info($"Running as {cfg.Role}");

                _discovery?.Cancel();
                _discovery = new CancellationTokenSource();
                if (cfg.Discoverable)
                {
                    var ct = _discovery.Token;
                    _ = Task.Run(() => Discovery.RespondAsync(cfg, ct));
                }
            }
            catch (Exception ex)
            {
                _configError = $"Could not start as {cfg.Role}: {ex.Message}";
                Log.Error("Start failed", ex);
            }
        }
        _tray.Publish();
    }

    private void OnCommand(AgentCommand cmd)
    {
        if (cmd.Name != AgentCommand.Discover) { _role?.Execute(cmd); return; }
        if (Interlocked.Exchange(ref _searching, 1) == 1) return; // the running search answers everyone
        _ = Task.Run(async () =>
        {
            var found = new List<DiscoveredPeer>();
            try { found = await Discovery.FindAsync(_cfg.SharedSecret, TimeSpan.FromSeconds(2.5), CancellationToken.None); }
            catch (Exception ex) { Log.Warn($"Search failed: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _searching, 0); }
            _tray.SendAll(PipeFrameType.Discovered, PipeFrame.ToJson(found));
        });
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _reloadTimer.Dispose();
        lock (_gate)
        {
            _disposed = true;
            _discovery?.Cancel();
            _role?.Dispose();
            _role = null;
        }
        _tray.Dispose();
    }
}
