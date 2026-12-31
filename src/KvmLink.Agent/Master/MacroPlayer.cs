using KvmLink.Core.Diagnostics;
using KvmLink.Core.Input;
using KvmLink.Core.Protocol;

namespace KvmLink.Agent.Master;

/// <summary>Plays macros one after the other, off the hook thread.</summary>
internal sealed class MacroPlayer : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    public void Play(string name, IReadOnlyList<MacroStep> steps, IReadOnlyList<Action<Msg>> targets) => _ = Task.Run(async () =>
    {
        try
        {
            await _one.WaitAsync(_cts.Token);
            try
            {
                Log.Info($"Playing macro '{name}'");
                foreach (var step in steps)
                {
                    if (step.WaitMs > 0) await Task.Delay(step.WaitMs, _cts.Token);
                    if (step.Message is not null) foreach (var send in targets) send(step.Message);
                    _cts.Token.ThrowIfCancellationRequested();
                }
            }
            finally { _one.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error($"Macro '{name}' failed", ex); }
    });

    public void Dispose() => _cts.Cancel();
}
