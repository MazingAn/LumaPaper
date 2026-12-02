using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using Microsoft.Win32.SafeHandles;

namespace LumaPaper.Core.Ipc;

public sealed class SessionPipeServer(AdaptationCoordinator coordinator, string? pipeName = null) : IAsyncDisposable
{
    public static string DefaultPipeName { get; } = CreatePipeName();
    private readonly string _name = pipeName ?? DefaultPipeName;
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;
    private SynchronizationContext? _hostContext;
    private volatile Connection? _peer;
    private volatile string? _selected;

    private static readonly int HotkeyCount = Enum.GetValues<HotkeyAction>().Length;
    private volatile HotkeyBinding[] _hotkeys = [];

    public void SetHotkeyBindings(IReadOnlyList<HotkeyBinding> bindings)
    {
        _hotkeys = bindings.ToArray();
        _peer?.Notify();
    }
    public Guid TrayIconGuid { get; set; }
    public long TrayOwnerHwnd { get; set; }
    public uint TrayIconId { get; set; }
    public bool IsUiConnected => _peer is { Ready: true };
    public string? SelectedDisplayId => _selected;

    public event EventHandler? UiConnected;
    public event EventHandler? ExitRequested;
    public event Action<string?>? SelectedDisplayChanged;

    private static string CreatePipeName()
    {
        string user = Environment.UserDomainName + "/" + Environment.UserName;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user)))[..16];
        using var process = Process.GetCurrentProcess();
        return $"LumaPaper.Session.v1.{hash}.{process.SessionId}";
    }

    public void Start()
    {
        if (_listener is not null) throw new InvalidOperationException("Session listener already started.");
        _hostContext = SynchronizationContext.Current;
        coordinator.StateChanged += OnStateChanged;
        coordinator.DisplaysUpdated += OnStateChanged;
        _listener = Task.Run(ListenAsync);
    }

    public Task<bool> SendIntentAsync(UiIntentKind kind, string? displayId = null, CancellationToken cancellationToken = default)
    {
        var peer = _peer;
        return peer is { Ready: true } ? peer.SendIntentAsync(new(kind, displayId), cancellationToken) : Task.FromResult(false);
    }

    private void OnStateChanged(object? sender, EventArgs args) => _peer?.Notify();
    private HostInfo GetHostInfo()
    {
        var hotkeys = _hotkeys;
        return new(_selected, hotkeys.Length == HotkeyCount, TrayIconGuid, TrayOwnerHwnd, TrayIconId, hotkeys);
    }

    private async Task<T> OnHostAsync<T>(Func<Task<T>> work, CancellationToken token)
    {
        if (_hostContext is null || ReferenceEquals(SynchronizationContext.Current, _hostContext))
            return await work().ConfigureAwait(false);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        using var cancelled = token.Register(() =>
        {
            if (Interlocked.CompareExchange(ref started, 1, 0) == 0) completion.TrySetCanceled(token);
        });
        _hostContext.Post(async _ =>
        {
            if (Interlocked.CompareExchange(ref started, 1, 0) != 0) return;
            try { completion.TrySetResult(await work()); }
            catch (OperationCanceledException e) { completion.TrySetCanceled(e.CancellationToken); }
            catch (Exception e) { completion.TrySetException(e); }
        }, null);
        return await completion.Task.ConfigureAwait(false);
    }

    private void PostHostEvent(EventHandler? handler)
    {
        if (handler is null) return;
        void Raise(object? _) { try { handler(this, EventArgs.Empty); } catch (Exception e) { Trace.WriteLine(e); } }
        if (_hostContext is not null) _hostContext.Post(Raise, null);
        else ThreadPool.QueueUserWorkItem(Raise);
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                if (OperatingSystem.IsWindows() && !IsLocalSession(pipe)) continue;
                var peer = new Connection(this, coordinator, new SessionWire(pipe), _stop.Token);
                _peer = peer;
                try { await peer.RunAsync().ConfigureAwait(false); }
                finally { _peer = null; }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                Trace.WriteLine($"LumaPaper session: {error.Message}");
                if (!_stop.IsCancellationRequested)
                    try { await Task.Delay(80, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
            }
        }
    }

    private static bool IsLocalSession(NamedPipeServerStream pipe)
    {
        // Local clients have no remote computer name. Windows reports ERROR_PIPE_LOCAL.
        const int ErrorPipeLocal = 229;
        if (GetNamedPipeClientComputerNameW(pipe.SafePipeHandle, out _, 1) != 0 ||
            Marshal.GetLastWin32Error() != ErrorPipeLocal) return false;
        using var process = Process.GetCurrentProcess();
        return GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint sessionId) != 0 && sessionId == process.SessionId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetNamedPipeClientComputerNameW(SafePipeHandle pipe, out ushort name, uint bufferLength);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    public async ValueTask DisposeAsync()
    {
        coordinator.StateChanged -= OnStateChanged;
        coordinator.DisplaysUpdated -= OnStateChanged;
        _stop.Cancel();
        if (_listener is not null) await _listener.ConfigureAwait(false);
        _stop.Dispose();
    }

    private sealed class Connection(SessionPipeServer server, AdaptationCoordinator core, SessionWire wire, CancellationToken shutdown)
    {
        private readonly CancellationTokenSource _end = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        private readonly Channel<Packet> _requests = Channel.CreateBounded<Packet>(128);
        private readonly Channel<bool> _updates = Channel.CreateBounded<bool>(1);
        private readonly ConcurrentDictionary<long, CancellationTokenSource> _requestsById = new();
        private readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> _intents = new();
        private long _intentId;
        public volatile bool Ready;

        public void Notify()
        {
            if (Ready) _updates.Writer.TryWrite(true);
        }

        public async Task<bool> SendIntentAsync(UiIntent intent, CancellationToken token)
        {
            if (!Ready) return false;
            long id = Interlocked.Increment(ref _intentId);
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _intents[id] = ack;
            try
            {
                if (!Ready) return false;
                await wire.WriteAsync(new(PacketKind.Intent, id, Intent: intent), token).ConfigureAwait(false);
                return await ack.Task.WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { return false; }
            finally { _intents.TryRemove(id, out _); }
        }

        public async Task RunAsync()
        {
            var requests = ProcessRequestsAsync();
            var updates = PublishUpdatesAsync();
            using var close = _end.Token.Register(wire.Dispose);
            try
            {
                while (!_end.IsCancellationRequested)
                {
                    var packet = await wire.ReadAsync(_end.Token).ConfigureAwait(false);
                    switch (packet.Kind)
                    {
                        case PacketKind.IntentAck:
                            if (_intents.TryGetValue(packet.Id, out var ack)) ack.TrySetResult(packet.Result);
                            break;
                        case PacketKind.Cancel:
                            if (_requestsById.TryGetValue(packet.Id, out var cancelled))
                            {
                                try { cancelled.Cancel(); } catch (ObjectDisposedException) { }
                            }
                            break;
                        case PacketKind.Request when packet.Request is not null && packet.Id > 0:
                            var pending = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
                            if (!_requestsById.TryAdd(packet.Id, pending))
                            {
                                pending.Dispose();
                                throw new InvalidDataException("Duplicate request ID.");
                            }
                            if (!_requests.Writer.TryWrite(packet)) throw new InvalidDataException("Session request queue is full.");
                            break;
                        default: throw new InvalidDataException("Unexpected client message.");
                    }
                }
            }
            finally
            {
                Ready = false;
                _end.Cancel();
                _requests.Writer.TryComplete();
                _updates.Writer.TryComplete();
                foreach (var ack in _intents.Values) ack.TrySetResult(false);
                try { await Task.WhenAll(requests, updates).ConfigureAwait(false); }
                finally
                {
                    foreach (var pending in _requestsById.Values) pending.Dispose();
                    _end.Dispose();
                }
            }
        }

        private async Task PublishUpdatesAsync()
        {
            try
            {
                await foreach (var _ in _updates.Reader.ReadAllAsync(_end.Token).ConfigureAwait(false))
                {
                    if (!Ready) continue;
                    var snapshot = await server.OnHostAsync(() => core.CaptureSnapshotAsync(_end.Token), _end.Token).ConfigureAwait(false);
                    await wire.WriteAsync(new(PacketKind.Update, Snapshot: snapshot, Host: server.GetHostInfo()), _end.Token).ConfigureAwait(false);
                }
            }
            finally { _end.Cancel(); }
        }

        private async Task ProcessRequestsAsync()
        {
            try
            {
                await foreach (var packet in _requests.Reader.ReadAllAsync(_end.Token).ConfigureAwait(false))
                {
                    using var pending = _requestsById[packet.Id];
                    try { await ProcessOneAsync(packet, pending.Token).ConfigureAwait(false); }
                    finally { _requestsById.TryRemove(packet.Id, out _); }
                }
            }
            finally { _end.Cancel(); }
        }

        private async Task ProcessOneAsync(Packet packet, CancellationToken token)
        {
            var request = packet.Request!;
            var op = request.Operation;
            Packet response;
            try
            {
                token.ThrowIfCancellationRequested();
                if (op != Operation.Hello && !Ready) throw new InvalidOperationException("Session has not connected.");
                if (op == Operation.Hello && Ready) throw new InvalidOperationException("Session is already connected.");
                response = await server.OnHostAsync(async () =>
                {
                    bool result = await ExecuteAsync(request, token);
                    var snapshot = op == Operation.Detach ? null : await core.CaptureSnapshotAsync(_end.Token);
                    return new Packet(PacketKind.Response, packet.Id, Snapshot: snapshot, Host: server.GetHostInfo(), Result: result);
                }, token).ConfigureAwait(false);
            }
            catch (Exception e) when (!_end.IsCancellationRequested)
            {
                response = new(PacketKind.Response, packet.Id, Error: e.Message, Cancelled: e is OperationCanceledException);
            }
            await wire.WriteAsync(response, _end.Token).ConfigureAwait(false);
            if (response.Error is not null) return;
            if (op == Operation.Hello)
            {
                Ready = true;
                server.PostHostEvent(server.UiConnected);
                // Covers a hardware event occurring between the initial snapshot and activation.
                Notify();
            }
            if (op == Operation.Exit) server.PostHostEvent(server.ExitRequested);
        }

        private async Task<bool> ExecuteAsync(SessionRequest r, CancellationToken token)
        {
            string display = r.DisplayId ?? string.Empty;
            switch (r.Operation)
            {
                case Operation.Hello: break;
                case Operation.Refresh: await core.RefreshDisplaysAsync(r.Flag, token); break;
                case Operation.Brightness: await core.SetManualBrightnessAsync(display, r.Number, token); break;
                case Operation.Adjust: await core.AdjustBrightnessAsync(display, r.Number, token); break;
                case Operation.Reset: await core.ResetToHardwareDefaultAsync(display, token); break;
                case Operation.DisplayMode: await core.SetDisplayModeAsync(display, r.Mode, token); break;
                case Operation.WhitePoint: await core.SetManualWhitePointAsync(display, r.Flag ? r.Number : null, token); break;
                case Operation.Mode:
                    if (!Enum.IsDefined(r.Mode)) throw new ArgumentOutOfRangeException(nameof(r.Mode));
                    await core.SetAdaptationModeAsync(r.Mode, token); break;
                case Operation.Paper: await core.SetPaperWhiteAsync(display, r.Flag, r.Text, token); break;
                case Operation.SavePaper: await core.SavePaperProfileAsync(r.Paper ?? throw new InvalidDataException("Missing paper profile."), token); break;
                case Operation.DeletePaper: return await core.DeletePaperProfileAsync(r.Text ?? "", token);
                case Operation.SaveConfig:
                    if (r.Config?.SolarLocation is null || r.Config.Hotkeys is null || !Enum.IsDefined(r.Config.ActiveMode))
                        throw new InvalidDataException("Invalid application settings.");
                    await core.SaveConfigAsync(r.Config, token);
                    break;
                case Operation.Language: await core.SetLanguageAsync(r.Text ?? throw new InvalidDataException("Missing language."), token); break;
                case Operation.Schedule: await core.SetScheduleAsync(r.Sunrise, r.Sunset, r.Number, token); break;
                case Operation.Evaluate: await core.EvaluateSolarStepAsync(token); break;
                case Operation.Select:
                    server._selected = r.DisplayId;
                    server.SelectedDisplayChanged?.Invoke(r.DisplayId);
                    break;
                case Operation.Exit: break;
                case Operation.Detach: Ready = false; break;
                default: throw new InvalidDataException("Unknown session operation.");
            }
            return true;
        }
    }
}
