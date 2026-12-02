using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Ipc;
using LumaPaper.Core.Models;
using System.Collections.Concurrent;
using Xunit;

namespace LumaPaper.Core.Tests;

public partial class AdaptationCoordinatorTests
{
    private async Task<AdaptationCoordinator> CreatePipeTestHostAsync()
    {
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "one", GdiDeviceName = "panel", DdcSupported = true });
        _hardware.Displays.Add(new DisplayIdentity { DisplayId = "two", GdiDeviceName = "secondary" });
        var core = new AdaptationCoordinator(_hardware, _color, _storage, _ambient);
        await core.InitializeAsync();
        return core;
    }

    private static string TestPipeName() => $"LumaPaperTests-{Guid.NewGuid():N}";

    [Fact]
    public async Task PerDisplayModeAndIndependentWhitePointRoundTripThroughTheRealPipe()
    {
        using var core = await CreatePipeTestHostAsync();
        var name = TestPipeName();
        await using var server = new SessionPipeServer(core, name);
        server.Start();
        using var ui = new RemoteSession(name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await ui.ConnectAsync(timeout.Token);
        await ui.SetDisplayModeAsync("one", AdaptationMode.SolarSchedule, timeout.Token);
        await ui.SetManualWhitePointAsync("one", 4300, timeout.Token);
        Assert.Equal(4300, ui.Profiles["one"].ManualWhitePointKelvin);
        Assert.Equal(CoordinatorState.SolarTracking, ui.GetDisplayState("one"));
        Assert.Equal(CoordinatorState.Manual, ui.GetDisplayState("two"));
        await ui.SetManualBrightnessAsync("one", 37, timeout.Token);
        await ui.SetManualWhitePointAsync("one", null, timeout.Token);
        Assert.False(ui.Profiles["one"].PaperWhiteEnabled);
        Assert.Equal(4300, ui.Profiles["one"].ManualWhitePointKelvin);
        Assert.Equal(37, ui.Profiles["one"].CurrentBrightness);
        Assert.Equal(CoordinatorState.Manual, ui.GetDisplayState("one"));
        await ui.SetPaperWhiteAsync("one", true, "prof-warm-lamp-01", timeout.Token);
        Assert.Null(ui.Profiles["one"].ManualWhitePointKelvin);
    }

    [Fact]
    public async Task PipeRunsHardwareWorkAndContinuationsOnTheResidentThread()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var core = await CreatePipeTestHostAsync();
        using var context = new ResidentTestContext();
        string name = TestPipeName();
        await using var server = new SessionPipeServer(core, name);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ => { server.Start(); started.SetResult(); }, null);
        await started.Task.WaitAsync(limit.Token);
        using var ui = new RemoteSession(name);
        await ui.ConnectAsync(limit.Token);
        var threads = new List<int>();
        _hardware.BeforeSet = async _ =>
        {
            threads.Add(Environment.CurrentManagedThreadId);
            await Task.Yield();
            threads.Add(Environment.CurrentManagedThreadId);
        };
        await ui.SetManualBrightnessAsync("one", 61, limit.Token);
        Assert.Equal(new[] { context.ThreadId, context.ThreadId }, threads);
    }

    private sealed class ResidentTestContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;
        public int ThreadId => _thread.ManagedThreadId;

        public ResidentTestContext()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var item in _queue.GetConsumingEnumerable()) item.Callback(item.State);
            }) { IsBackground = true };
            _thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));
        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join();
            _queue.Dispose();
        }
    }

    [Fact]
    public async Task PipeAcknowledgesOrderedWritesWithPersistedAndDetachedState()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var core = await CreatePipeTestHostAsync();
        string name = TestPipeName();
        await using var server = new SessionPipeServer(core, name) { TrayIconGuid = Guid.NewGuid(), TrayIconId = 39 };
        var bindings = new HotkeyBinding[]
        {
            new(HotkeyAction.BrightnessUp, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x26, true),
            new(HotkeyAction.BrightnessDown, HotkeyModifiers.Windows | HotkeyModifiers.Alt, 0x28, false),
            new(HotkeyAction.TogglePaperWhite, HotkeyModifiers.Windows | HotkeyModifiers.Alt, 0x50, false),
            new(HotkeyAction.ResetDefault, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x78, true)
        };
        server.SetHotkeyBindings(bindings);
        server.Start();
        using var ui = new RemoteSession(name);
        await ui.ConnectAsync(limit.Token);
        Assert.Equal(server.TrayIconGuid, ui.TrayIconGuid);
        Assert.Equal(39u, ui.TrayIconId);
        Assert.True(ui.HotkeysAvailable);
        Assert.Equal(bindings, ui.HotkeyBindings);
        server.SetHotkeyBindings(bindings[..2]);
        while (ui.HotkeysAvailable) await Task.Delay(20, limit.Token);
        Assert.Equal(bindings[..2], ui.HotkeyBindings);
        Assert.Equal(new[] { 64, 128, 192, 255 }, ui.GetNativeGammaSamples("one")!.Select(s => s.Index));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hardware.BeforeSet = async value =>
        {
            if (value != 42) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(limit.Token);
        };
        var setting = ui.SetManualBrightnessAsync("one", 42, limit.Token);
        await entered.Task.WaitAsync(limit.Token);
        Assert.False(setting.IsCompleted);
        var step = ui.AdjustBrightnessAsync("one", 5, limit.Token);
        release.SetResult();
        await Task.WhenAll(setting, step).WaitAsync(limit.Token);
        Assert.Equal(47, ui.Profiles["ONE"].CurrentBrightness);
        Assert.Equal(47, (await _storage.LoadDisplayProfilesAsync()).Single(p => p.DisplayId == "one").CurrentBrightness);
        ui.Profiles["one"].CurrentBrightness = 0;
        ui.Config.Language = "altered copy";
        Assert.Equal(47, ui.Profiles["one"].CurrentBrightness);
        Assert.NotEqual("altered copy", ui.Config.Language);
        _color.RejectRamp = true;
        await ui.SetManualBrightnessAsync("two", 57, limit.Token);
        Assert.True(ui.Profiles["two"].LastApplyFailed);
        Assert.False(ui.Profiles["one"].LastApplyFailed);
    }

    [Fact]
    public async Task PipeReportsRequestErrorsAndCancellationAndKeepsServing()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var core = await CreatePipeTestHostAsync();
        string name = TestPipeName();
        await using var server = new SessionPipeServer(core, name);
        server.Start();
        using var ui = new RemoteSession(name);
        await ui.ConnectAsync(limit.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ui.SetPaperWhiteAsync("one", true, "missing", limit.Token));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hardware.BeforeEnumerate = async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var refresh = ui.RefreshDisplaysAsync(false, operation.Token);
        await entered.Task.WaitAsync(limit.Token);
        operation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh.WaitAsync(limit.Token));
        var invalid = ui.Config;
        invalid.ActiveMode = (AdaptationMode)999;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ui.SaveConfigAsync(invalid, limit.Token));
        await ui.SetLanguageAsync("en", limit.Token);
        await ui.SetScheduleAsync(new(7, 0), new(19, 30), 25, limit.Token);
        Assert.Equal("en", ui.Config.Language);
        Assert.Equal(new TimeOnly(7, 0), ui.Config.SolarLocation.ManualSunrise);
        Assert.Equal(25, (await _storage.LoadAppConfigAsync()).OverrideCooldownMinutes);
    }

    [Fact]
    public async Task PipePushesHostHotkeyChangesAndDeliversOrderedIntentsBeforeDetach()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var core = await CreatePipeTestHostAsync();
        string name = TestPipeName();
        await using var server = new SessionPipeServer(core, name);
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.UiConnected += (_, _) => connected.TrySetResult();
        server.ExitRequested += (_, _) => exit.TrySetResult();
        server.Start();
        using var ui = new RemoteSession(name);
        var intents = new List<UiIntent>();
        ui.IntentReceived += (_, intent) => intents.Add(intent);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.StateChanged += (_, _) =>
        {
            if (ui.Profiles.TryGetValue("one", out var p) && p.CurrentBrightness == 81) updated.TrySetResult();
        };
        await ui.ConnectAsync(limit.Token);
        await connected.Task.WaitAsync(limit.Token);
        await ui.SelectDisplayAsync("two", limit.Token);
        Assert.Equal("two", server.SelectedDisplayId);
        Assert.Equal("two", ui.SelectedDisplayId);
        await core.SetManualBrightnessAsync("one", 81, limit.Token);
        await updated.Task.WaitAsync(limit.Token);
        foreach (var kind in Enum.GetValues<UiIntentKind>())
            Assert.True(await server.SendIntentAsync(kind, "two", limit.Token));
        Assert.Equal(Enum.GetValues<UiIntentKind>(), intents.Select(i => i.Kind));
        Assert.All(intents, i => Assert.Equal("two", i.DisplayId));
        ui.RejectNewIntents();
        Assert.False(await server.SendIntentAsync(UiIntentKind.Toggle, cancellationToken: limit.Token));
        await ui.SetLanguageAsync("en", limit.Token);
        await ui.RequestExitAsync(limit.Token);
        await exit.Task.WaitAsync(limit.Token);
        await ui.DetachAsync(limit.Token);
        Assert.False(await server.SendIntentAsync(UiIntentKind.Show, cancellationToken: limit.Token));
    }

    [Fact]
    public async Task PipeDisconnectFailsPendingRequestAndANewClientReceivesCommittedState()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var core = await CreatePipeTestHostAsync();
        string name = TestPipeName();
        await using var server = new SessionPipeServer(core, name);
        server.Start();
        using var first = new RemoteSession(name);
        await first.ConnectAsync(limit.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hardware.BeforeSet = async value =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(limit.Token);
        };
        var pending = first.SetManualBrightnessAsync("one", 39, limit.Token);
        await entered.Task.WaitAsync(limit.Token);
        first.Dispose();
        await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(limit.Token));
        release.SetResult();
        using var second = new RemoteSession(name);
        await second.ConnectAsync(limit.Token);
        Assert.Equal(39, second.Profiles["one"].CurrentBrightness);
    }
}
