using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO.Pipes;
using System.Threading.Channels;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;

namespace LumaPaper.Core.Ipc;

public sealed class RemoteSession(string? pipeName = null) : IAdaptationSession, IDisposable
{
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly string _pipeName = pipeName ?? SessionPipeServer.DefaultPipeName;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> _pending = new();
    private readonly Channel<Packet> _intents = Channel.CreateUnbounded<Packet>(new() { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _life = new();
    private volatile RemoteView _view = new(new(0, new AppConfig(), CoordinatorState.Manual, [], [], [], []), new(null, false, Guid.Empty, 0, 0));
    private volatile SessionWire? _wire;
    private long _requestId;
    private int _started, _closed, _detaching;
    private volatile NamedPipeClientStream? _client;

    private sealed class RemoteView(SessionSnapshot snapshot, HostInfo host)
    {
        public SessionSnapshot Snapshot { get; } = snapshot;
        public HostInfo Host { get; } = host;
        public IReadOnlyDictionary<string, DisplayIdentity> Displays { get; } = new ReadOnlyDictionary<string, DisplayIdentity>(
            snapshot.Displays.ToDictionary(d => d.DisplayId, StringComparer.OrdinalIgnoreCase));
        public Dictionary<string, ScreenRuntime> Screens { get; } = snapshot.Screens.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
    }

    public bool HotkeysAvailable => _view.Host.HotkeysAvailable;
    public IReadOnlyList<HotkeyBinding> HotkeyBindings => _view.Host.HotkeyBindings?.ToArray() ?? [];
    public Guid TrayIconGuid => _view.Host.TrayIconGuid;
    public long TrayOwnerHwnd => _view.Host.TrayOwnerHwnd;
    public uint TrayIconId => _view.Host.TrayIconId;
    public string? SelectedDisplayId => _view.Host.SelectedDisplayId;
    public AppConfig Config => _view.Snapshot.Config.Copy();
    public CoordinatorState State => _view.Snapshot.State;
    public IReadOnlyDictionary<string, DisplayIdentity> Displays => _view.Displays;

    public IReadOnlyDictionary<string, DisplayProfile> Profiles
    {
        get
        {
            var view = _view;
            return view.Snapshot.Profiles.ToDictionary(p => p.DisplayId, p =>
            {
                var copy = p.Copy();
                copy.LastApplyFailed = view.Screens.TryGetValue(p.DisplayId, out var screen) && screen.LastApplyFailed;
                return copy;
            }, StringComparer.OrdinalIgnoreCase);
        }
    }

    public IReadOnlyList<PaperWhiteProfile> PaperProfiles => _view.Snapshot.Papers.Select(p => p.Copy()).ToArray();
    public int? GetScheduledKelvin(string displayId) => _view.Screens.GetValueOrDefault(displayId)?.Kelvin;
    public IReadOnlyList<GammaSample>? GetNativeGammaSamples(string displayId) => _view.Screens.GetValueOrDefault(displayId)?.Gamma?.ToArray();
    public CoordinatorState GetDisplayState(string displayId)
    {
        var view = _view;
        return view.Screens.GetValueOrDefault(displayId)?.State ?? CoordinatorState.Manual;
    }

    public event EventHandler? StateChanged;
    public event EventHandler? DisplaysUpdated;
    public event EventHandler<UiIntent>? IntentReceived;
    public event EventHandler? Disconnected;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Session already started.");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _client = pipe;
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _life.Token);
            await pipe.ConnectAsync(attempt.Token).ConfigureAwait(false);
            var wire = new SessionWire(pipe);
            _wire = wire;
            _ = ReceiveAsync(wire);
            _ = HandleIntentsAsync(wire);
            await RequestAsync(new(Operation.Hello), cancellationToken).ConfigureAwait(false);
        }
        catch { Dispose(); throw; }
    }

    private async Task ReceiveAsync(SessionWire wire)
    {
        Exception failure = new IOException("The LumaPaper host disconnected.");
        try
        {
            while (true)
            {
                var p = await wire.ReadAsync(_life.Token).ConfigureAwait(false);
                if (p.Snapshot is not null && p.Host is not null) ApplySnapshot(p.Snapshot, p.Host);
                switch (p.Kind)
                {
                    case PacketKind.Response:
                        if (_pending.TryGetValue(p.Id, out var pending))
                        {
                            if (p.Cancelled) pending.TrySetCanceled();
                            else if (p.Error is not null) pending.TrySetException(new InvalidOperationException(p.Error));
                            else pending.TrySetResult(p.Result);
                        }
                        break;
                    case PacketKind.Update: break;
                    case PacketKind.Intent when p.Intent is not null:
                        if (!_intents.Writer.TryWrite(p)) throw new IOException("Intent queue closed.");
                        break;
                    default: throw new InvalidDataException("Unexpected host message.");
                }
            }
        }
        catch (Exception e) { failure = new IOException("The LumaPaper host connection was closed.", e); }
        finally { Close(failure); }
    }

    private void ApplySnapshot(SessionSnapshot snapshot, HostInfo host)
    {
        var previous = _view;
        if (snapshot.Revision <= previous.Snapshot.Revision) return;
        _view = new(snapshot, host);
        bool topology = !previous.Snapshot.Displays.SequenceEqual(snapshot.Displays);
        Post(() =>
        {
            if (topology) DisplaysUpdated?.Invoke(this, EventArgs.Empty);
            StateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void Post(Action action)
    {
        void SafeRun(object? _) { try { action(); } catch (Exception e) { System.Diagnostics.Trace.WriteLine(e); } }
        if (_context is not null) _context.Post(SafeRun, null);
        else ThreadPool.QueueUserWorkItem(SafeRun);
    }

    private async Task HandleIntentsAsync(SessionWire wire)
    {
        try
        {
            await foreach (var packet in _intents.Reader.ReadAllAsync(_life.Token).ConfigureAwait(false))
            {
                var handled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Post(() =>
                {
                    bool accepted = Volatile.Read(ref _detaching) == 0 && Volatile.Read(ref _closed) == 0 && IntentReceived is not null;
                    try { if (accepted) IntentReceived?.Invoke(this, packet.Intent!); }
                    catch { accepted = false; throw; }
                    finally { handled.TrySetResult(accepted); }
                });
                bool accepted = await handled.Task.WaitAsync(_life.Token).ConfigureAwait(false);
                await wire.WriteAsync(new(PacketKind.IntentAck, packet.Id, Result: accepted), _life.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) { Close(new IOException("The host intent channel was closed.", e)); }
    }

    private async Task<bool> RequestAsync(SessionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var wire = _wire ?? throw new InvalidOperationException("The LumaPaper host is not connected.");
        if (Volatile.Read(ref _closed) != 0) throw new IOException("The LumaPaper host is disconnected.");
        long id = Interlocked.Increment(ref _requestId);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = pending;
        try
        {
            await wire.WriteAsync(new(PacketKind.Request, id, Request: request), token).ConfigureAwait(false);
            using var cancel = token.Register(() => _ = SendCancelAsync(wire, id));
            return await pending.Task.ConfigureAwait(false);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private static async Task SendCancelAsync(SessionWire wire, long id)
    {
        try { await wire.WriteAsync(new(PacketKind.Cancel, id)).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public Task RefreshDisplaysAsync(bool applyDefaults = false, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Refresh, Flag: applyDefaults), cancellationToken);
    public Task SetManualBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Brightness, displayId, Number: brightnessPercent), cancellationToken);
    public Task AdjustBrightnessAsync(string displayId, int deltaPercent, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Adjust, displayId, Number: deltaPercent), cancellationToken);
    public Task ResetToHardwareDefaultAsync(string displayId, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Reset, displayId), cancellationToken);
    public Task SetAdaptationModeAsync(AdaptationMode mode, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Mode, Mode: mode), cancellationToken);
    public Task SetDisplayModeAsync(string displayId, AdaptationMode mode, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.DisplayMode, displayId, Mode: mode), cancellationToken);
    public Task SetManualWhitePointAsync(string displayId, int? kelvin, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.WhitePoint, displayId, Number: kelvin ?? 0, Flag: kelvin.HasValue), cancellationToken);
    public Task SetPaperWhiteAsync(string displayId, bool enabled, string? paperProfileId = null, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Paper, displayId, Flag: enabled, Text: paperProfileId), cancellationToken);
    public Task SavePaperProfileAsync(PaperWhiteProfile profile, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.SavePaper, Paper: profile), cancellationToken);
    public Task<bool> DeletePaperProfileAsync(string profileId, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.DeletePaper, Text: profileId), cancellationToken);
    public Task SaveConfigAsync(AppConfig config, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.SaveConfig, Config: config), cancellationToken);
    public Task SetLanguageAsync(string language, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Language, Text: language), cancellationToken);
    public Task SetScheduleAsync(TimeOnly sunrise, TimeOnly sunset, int cooldownMinutes, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Schedule, Number: cooldownMinutes, Sunrise: sunrise, Sunset: sunset), cancellationToken);
    public Task EvaluateSolarStepAsync(CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Evaluate), cancellationToken);
    public Task SelectDisplayAsync(string? displayId, CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Select, displayId), cancellationToken);
    public Task RequestExitAsync(CancellationToken cancellationToken = default)
        => RequestAsync(new(Operation.Exit), cancellationToken);

    public void RejectNewIntents() => Interlocked.Exchange(ref _detaching, 1);

    public Task DetachAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RejectNewIntents();
        return RequestAsync(new(Operation.Detach), cancellationToken);
    }

    private void Close(Exception error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _life.Cancel();
        _client?.Dispose();
        _intents.Writer.TryComplete();
        foreach (var request in _pending.Values) request.TrySetException(error);
        Post(() => Disconnected?.Invoke(this, EventArgs.Empty));
    }

    public void Dispose() => Close(new IOException("The LumaPaper client closed the session."));
}
