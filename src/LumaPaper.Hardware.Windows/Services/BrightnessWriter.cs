using System.Threading.Channels;

namespace LumaPaper.Hardware.Windows.Services;

public sealed record BrightnessRequest(string DisplayId, int BrightnessPercent, TaskCompletionSource<bool> Completion)
{
    internal CancellationToken Cancellation { get; init; }
}

internal sealed class BrightnessWriter : IDisposable
{
    private readonly Channel<BrightnessRequest> _queue = Channel.CreateUnbounded<BrightnessRequest>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly Func<string, int, bool> _apply;

    public BrightnessWriter(Func<string, int, bool> apply)
    {
        _apply = apply;
        _worker = Task.Run(ProcessAsync);
    }

    public Task<bool> Enqueue(string id, int percent, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return Task.FromCanceled<bool>(cancellation);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new BrightnessRequest(id, Math.Clamp(percent, 0, 100), completion) { Cancellation = cancellation };
        if (!_queue.Writer.TryWrite(request)) completion.TrySetResult(false);
        return completion.Task.WaitAsync(cancellation);
    }

    private async Task ProcessAsync()
    {
        var pending = new Dictionary<string, List<BrightnessRequest>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                // Wait before draining so slider events in this interval share one hardware operation.
                await Task.Delay(50, _stop.Token).ConfigureAwait(false);
                while (_queue.Reader.TryRead(out var request))
                {
                    if (!pending.TryGetValue(request.DisplayId, out var group))
                        pending[request.DisplayId] = group = [];
                    group.Add(request);
                }

                foreach (var (id, requests) in pending)
                {
                    _stop.Token.ThrowIfCancellationRequested();
                    var latest = requests.FindLast(r => !r.Cancellation.IsCancellationRequested);
                    bool success = false;
                    if (latest is not null)
                    {
                        try { success = _apply(id, latest.BrightnessPercent); }
                        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                    }
                    foreach (var r in requests) r.Completion.TrySetResult(success);
                }
                pending.Clear();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            foreach (var group in pending.Values)
                foreach (var r in group) r.Completion.TrySetCanceled();
            while (_queue.Reader.TryRead(out var r)) r.Completion.TrySetCanceled();
        }
    }

    public void Dispose()
    {
        if (!_queue.Writer.TryComplete()) return;
        _stop.Cancel();
        _worker.GetAwaiter().GetResult();
        _stop.Dispose();
    }
}
