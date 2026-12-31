using System.ComponentModel;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using KvmLink.Agent.Native;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Protocol;

namespace KvmLink.Agent.Ipc;

/// <summary>
/// The local connection between agent and tray (\\.\pipe\KvmLink.Status): status and clipboard out, commands and clipboard in.
/// The agent runs as SYSTEM, so the pipe ACL explicitly lets logged-on users connect; but because clipboard content and
/// commands pass through, only programs in the same Windows session are served, never another user's or a remote one.
/// Every client has its own queue, so a client that hangs cannot hold up anything else.
/// </summary>
internal sealed class AgentPipeServer : IClipPort, IDisposable
{
    private sealed class Client(NamedPipeServerStream pipe)
    {
        public readonly NamedPipeServerStream Pipe = pipe;
        public readonly Channel<(PipeFrameType, byte[])> Out = Channel.CreateBounded<(PipeFrameType, byte[])>(
            new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest });
        public bool SentClip; // clipboard content is only accepted from a client that offered it
    }

    private readonly Func<AgentStatus?> _getStatus;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _dirty = new(0, 1);
    private readonly List<Client> _clients = new();
    private readonly uint _session;
    private readonly string _pipeName;

    public event Action<AgentCommand>? CommandReceived;
    public event Action? ClipOffered;
    public event Action<byte[]>? ClipDataReceived;

    public AgentPipeServer(Func<AgentStatus?> getStatus, string pipeName = PipeNames.Status)
    {
        _getStatus = getStatus;
        _pipeName = pipeName;
        Win32.ProcessIdToSessionId((uint)Environment.ProcessId, out _session);
    }

    public void Start()
    {
        _ = Task.Run(AcceptLoopAsync);
        _ = Task.Run(PublishLoopAsync);
    }

    public void Publish()
    {
        try { _dirty.Release(); } catch (SemaphoreFullException) { /* already pending */ }
    }

    public void Request()
    {
        // Only the program that reported the copy is asked for it.
        lock (_clients) _clients.LastOrDefault(c => c.SentClip)?.Out.Writer.TryWrite((PipeFrameType.ClipRequest, Array.Empty<byte>()));
    }

    public void Deliver(byte[] blob) => SendAll(PipeFrameType.ClipData, blob);

    public void SendAll(PipeFrameType type, byte[] payload)
    {
        lock (_clients) foreach (var c in _clients) c.Out.Writer.TryWrite((type, payload));
    }

    private async Task PublishLoopAsync()
    {
        try
        {
            while (true)
            {
                await _dirty.WaitAsync(2000, _cts.Token); // also republish periodically
                lock (_clients) if (_clients.Count == 0) continue;
                try { SendAll(PipeFrameType.Status, PipeFrame.ToJson(_getStatus() ?? new AgentStatus())); }
                catch (Exception ex) { Log.Error("Status", ex); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(ct);
                if (!Win32.GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session)) throw new Win32Exception();
                if (session != _session) { pipe.Dispose(); continue; }
                var client = new Client(pipe);
                lock (_clients) _clients.Add(client);
                _ = Task.Run(() => ServeAsync(client));
                Publish();
            }
            catch (OperationCanceledException) { pipe?.Dispose(); }
            catch (Exception ex)
            {
                pipe?.Dispose();
                Log.Warn($"Tray pipe: {ex.Message}");
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { }
            }
        }
    }

    private async Task ServeAsync(Client c)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var writer = Task.Run(async () =>
        {
            await foreach (var (type, payload) in c.Out.Reader.ReadAllAsync(cts.Token))
                await PipeFrame.WriteAsync(c.Pipe, type, payload, cts.Token);
        });
        var reader = Task.Run(async () =>
        {
            while (true)
            {
                var (type, payload) = await PipeFrame.ReadAsync(c.Pipe, cts.Token);
                switch (type)
                {
                    case PipeFrameType.Command: if (PipeFrame.FromJson<AgentCommand>(payload) is { } cmd) CommandReceived?.Invoke(cmd); break;
                    case PipeFrameType.ClipOffer: lock (_clients) c.SentClip = true; ClipOffered?.Invoke(); break;
                    case PipeFrameType.ClipData: if (payload.Length > 0) ClipDataReceived?.Invoke(payload); break;
                }
            }
        });
        var first = await Task.WhenAny(reader, writer);
        cts.Cancel();
        lock (_clients) _clients.Remove(c);
        c.Pipe.Dispose();
        try { await first; }
        catch (Exception ex) when (ex is OperationCanceledException or IOException) { /* tray closed */ }
        catch (Exception ex) { Log.Warn($"Tray connection: {ex.Message}"); }
        try { await Task.WhenAll(reader, writer); } catch { }
    }

    private NamedPipeServerStream CreatePipe()
    {
        var sec = new PipeSecurity();
        void Rule(WellKnownSidType who, PipeAccessRights rights, AccessControlType type) =>
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(who, null), rights, type));
        Rule(WellKnownSidType.NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny);
        Rule(WellKnownSidType.LocalSystemSid, PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(WellKnownSidType.BuiltinAdministratorsSid, PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(WellKnownSidType.InteractiveSid, PipeAccessRights.ReadWrite, AccessControlType.Allow);
        // When running in -console mode as a normal user, also allow ourselves.
        using var me = WindowsIdentity.GetCurrent();
        sec.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 64 * 1024, 64 * 1024, sec);
    }

    public void Dispose() => _cts.Cancel();
}
