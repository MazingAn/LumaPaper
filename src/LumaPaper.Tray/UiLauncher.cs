using System.Diagnostics;
using System.Runtime.InteropServices;
using LumaPaper.Core.Ipc;

namespace LumaPaper.Tray;

// All process and queue state lives on the resident dispatcher.
internal sealed class UiLauncher : IDisposable
{
    private readonly SessionPipeServer _server;
    private readonly SynchronizationContext _dispatcher;
    private readonly Queue<UiIntentKind> _requests = new();
    private Process? _child;
    private bool _sending, _stopping, _hasConnected;

    public UiLauncher(SessionPipeServer server, SynchronizationContext dispatcher)
    {
        _server = server;
        _dispatcher = dispatcher;
        _server.UiConnected += OnConnected;
    }

    public void Open(UiIntentKind kind)
    {
        if (_stopping) return;
        _requests.Enqueue(kind);
        if (_child is null) Launch();
        else if (_server.IsUiConnected) _ = SendPendingAsync();
    }

    private void Launch()
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "LumaPaper.UI.exe"))
        {
            UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory
        };
        info.ArgumentList.Add("--client");
        try
        {
            var child = Process.Start(info) ?? throw new InvalidOperationException("Could not start LumaPaper.UI.");
            _child = child;
            _hasConnected = false;
            child.Exited += (_, _) => _dispatcher.Post(_ => OnExited(child), null);
            child.EnableRaisingEvents = true;
            AllowSetForegroundWindow(child.Id);
        }
        catch (Exception ex) { Trace.WriteLine(ex); _requests.Clear(); }
    }

    private void OnConnected(object? sender, EventArgs e) => _dispatcher.Post(_ =>
    {
        _hasConnected = true;
        if (!_stopping) _ = SendPendingAsync();
    }, null);

    private void OnExited(Process child)
    {
        if (_child != child) return;
        _child = null;
        child.Dispose();
        // A failed launch must not start an endless crash loop.
        if (!_hasConnected) _requests.Clear();
        if (!_stopping && !_sending && _requests.Count > 0) Launch();
    }

    private async Task SendPendingAsync()
    {
        if (_sending || _stopping) return;
        _sending = true;
        try
        {
            while (!_stopping && _requests.TryPeek(out var kind) && _server.IsUiConnected)
            {
                if (_child is { HasExited: false } child) AllowSetForegroundWindow(child.Id);
                if (!await _server.SendIntentAsync(kind)) break;
                _requests.Dequeue();
            }
        }
        catch (IOException ex) { Trace.WriteLine(ex); }
        finally
        {
            _sending = false;
            if (!_stopping && _child is null && _requests.Count > 0) Launch();
        }
    }

    public async Task CloseAsync()
    {
        _stopping = true;
        // A just-started UI still needs to handshake before it can receive Quit.
        var child = _child;
        if (child is null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            while (!_server.IsUiConnected && !child.HasExited && !_hasConnected)
                await Task.Delay(40, timeout.Token);
            if (_server.IsUiConnected) await _server.SendIntentAsync(UiIntentKind.Quit, cancellationToken: timeout.Token);
            if (!child.HasExited) await child.WaitForExitAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        { Trace.WriteLine(ex); }
    }

    public void Dispose()
    {
        _stopping = true;
        _server.UiConnected -= OnConnected;
        _child?.Dispose();
    }

    [DllImport("user32")] private static extern bool AllowSetForegroundWindow(int processId);
}
