using System.Collections.Concurrent;

namespace LumaPaper.Tray;

internal sealed class ResidentDispatcher : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));

    internal void Run(Func<Task> run)
    {
        SetSynchronizationContext(this);
        Task main = run();
        main.ContinueWith(_ => _queue.CompleteAdding(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        foreach (var item in _queue.GetConsumingEnumerable())
            item.Callback(item.State);
        main.GetAwaiter().GetResult();
    }
}
