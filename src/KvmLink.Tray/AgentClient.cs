using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using KvmLink.Core.Net;
using KvmLink.Core.Protocol;
using Microsoft.Win32.SafeHandles;

namespace KvmLink.Tray;

/// <summary>Connection to the agent over \\.\pipe\KvmLink.Status; reconnects forever. Events are raised on a background thread.</summary>
public sealed class AgentClient(string pipeName = PipeNames.Status) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private volatile Channel<(PipeFrameType, byte[])>? _out;

    /// <summary>Null = agent not running.</summary>
    public event Action<AgentStatus?>? StatusUpdated;
    public event Action? ClipRequested;
    public event Action<byte[]>? ClipReceived;
    public event Action<List<DiscoveredPeer>>? Discovered;
    public AgentStatus? Last { get; private set; }

    public void Start() => Task.Run(() => LoopAsync(_cts.Token));

    /// <returns>False when the agent is not running.</returns>
    public bool Send(PipeFrameType type, byte[]? payload = null) => _out?.Writer.TryWrite((type, payload ?? Array.Empty<byte>())) == true;
    public bool Send(AgentCommand cmd) => Send(PipeFrameType.Command, PipeFrame.ToJson(cmd));

    private async Task LoopAsync(CancellationToken ct)
    {
        bool reportedDown = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2000, ct);
                // The clipboard goes through this pipe: only talk to an agent of our own Windows session.
                if (!GetNamedPipeServerSessionId(pipe.SafePipeHandle, out uint session) || session != (uint)Process.GetCurrentProcess().SessionId)
                    throw new IOException("Not our agent");

                var queue = Channel.CreateUnbounded<(PipeFrameType, byte[])>();
                _out = queue;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var writer = Task.Run(async () =>
                {
                    await foreach (var (type, payload) in queue.Reader.ReadAllAsync(cts.Token))
                        await PipeFrame.WriteAsync(pipe, type, payload, cts.Token);
                });
                var reader = ReadAsync(pipe, () => reportedDown = false, cts.Token);
                var first = await Task.WhenAny(reader, writer);
                cts.Cancel();
                try { await Task.WhenAll(reader, writer); } catch { }
                await first;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch { /* agent not running yet, or restarting */ }
            finally { _out = null; }

            if (!reportedDown)
            {
                Last = null;
                StatusUpdated?.Invoke(null);
                reportedDown = true;
            }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReadAsync(Stream pipe, Action alive, CancellationToken ct)
    {
        while (true)
        {
            var (type, payload) = await PipeFrame.ReadAsync(pipe, ct);
            alive();
            switch (type)
            {
                case PipeFrameType.Status: Last = PipeFrame.FromJson<AgentStatus>(payload); StatusUpdated?.Invoke(Last); break;
                case PipeFrameType.ClipRequest: ClipRequested?.Invoke(); break;
                case PipeFrameType.ClipData: ClipReceived?.Invoke(payload); break;
                case PipeFrameType.Discovered: Discovered?.Invoke(PipeFrame.FromJson<List<DiscoveredPeer>>(payload) ?? new()); break;
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);

    public void Dispose() => _cts.Cancel();
}
