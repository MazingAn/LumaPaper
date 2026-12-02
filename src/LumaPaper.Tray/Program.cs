using System.Globalization;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Ipc;
using LumaPaper.Core.Models;
using LumaPaper.Core.Services;
using LumaPaper.Hardware.Windows.Services;

namespace LumaPaper.Tray;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        bool startup = args.Contains("--startup", StringComparer.OrdinalIgnoreCase);
        bool exit = args.Contains("--exit", StringComparer.OrdinalIgnoreCase);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LumaPaper.Show");
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LumaPaper.Exit");
        using var instance = new Mutex(true, @"Local\LumaPaper.Instance", out bool first);
        if (!first)
        {
            if (exit) quit.Set();
            else if (!startup) show.Set();
            return;
        }
        try
        {
            if (exit) return;
            var dispatcher = new ResidentDispatcher();
            dispatcher.Run(() => RunAsync(startup, show, quit, dispatcher));
        }
        finally { instance.ReleaseMutex(); }
    }

    private static async Task RunAsync(bool startup, EventWaitHandle show, EventWaitHandle quit, ResidentDispatcher dispatcher)
    {
        using var gamma = new WindowsGammaColorService();
        using var topology = new DisplayTopologyWatcher();
        using var hardware = new WindowsDisplayHardwareService(gamma, topology);
        using var hotkeys = new GlobalHotkeyService();
        using var coordinator = new AdaptationCoordinator(hardware, gamma, new ProfileStorageService(), new SensorFreeAmbientLightProvider());
        await coordinator.InitializeAsync();
        bool Chinese() => coordinator.Config.Language switch
        {
            "zh-CN" => true, "en-US" => false, _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh"
        };

        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new SessionPipeServer(coordinator);
        using var ui = new UiLauncher(server, dispatcher);
        void Perform(TrayAction action)
        {
            if (stopping.Task.IsCompleted) return;
            if (action == TrayAction.Exit) { stopping.TrySetResult(); return; }
            ui.Open(action switch
            {
                TrayAction.Toggle => UiIntentKind.Toggle, TrayAction.Calibrate => UiIntentKind.Calibrate,
                TrayAction.Inspect => UiIntentKind.Inspect, _ => UiIntentKind.Show
            });
        }

        using var tray = new WindowsTrayIcon(Chinese(), action => dispatcher.Post(_ => Perform(action), null));
        void UpdateTrayLanguage(object? sender, EventArgs args) => tray.SetLanguage(Chinese());
        coordinator.StateChanged += UpdateTrayLanguage;
        server.TrayIconGuid = WindowsTrayIcon.IconGuid;
        server.TrayOwnerHwnd = (long)tray.Handle;
        server.TrayIconId = WindowsTrayIcon.IconId;
        server.ExitRequested += (_, _) => stopping.TrySetResult();

        Task keyWork = Task.CompletedTask;
        async Task ApplyKeyAsync(Task previous, HotkeyAction key)
        {
            await previous;
            if (stopping.Task.IsCompleted) return;
            try
            {
                DisplayIdentity? display;
                if (server.SelectedDisplayId is string id)
                {
                    // A disconnected selection must not redirect its next key press to a different monitor.
                    if (!coordinator.Displays.TryGetValue(id, out display)) return;
                }
                else display = coordinator.Displays.Values.FirstOrDefault(d => d.IsPrimary) ?? coordinator.Displays.Values.FirstOrDefault();
                if (display is null || display.IsControlSuspended || !coordinator.Profiles.TryGetValue(display.DisplayId, out var profile)) return;
                bool hdr = display.IsHdrActive || profile.HdrActive;
                if (key == HotkeyAction.TogglePaperWhite)
                {
                    if (!hdr) await coordinator.SetPaperWhiteAsync(display.DisplayId, !profile.PaperWhiteEnabled);
                }
                else if (!hdr || display.ActiveProtocol != BrightnessProtocol.SoftwareGamma)
                {
                    if (key == HotkeyAction.ResetDefault) await coordinator.ResetToHardwareDefaultAsync(display.DisplayId);
                    else await coordinator.AdjustBrightnessAsync(display.DisplayId, key == HotkeyAction.BrightnessUp ? 5 : -5);
                }
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
        }
        hotkeys.HotkeyPressed += (_, key) => dispatcher.Post(_ => keyWork = ApplyKeyAsync(keyWork, key), null);
        hotkeys.RegisterDefaultHotkeys();
        server.SetHotkeyBindings(hotkeys.RegisteredBindings);
        server.Start();
        var activation = ThreadPool.RegisterWaitForSingleObject(show, (_, _) =>
            dispatcher.Post(_ => Perform(TrayAction.Open), null), null, Timeout.Infinite, false);
        var termination = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => stopping.TrySetResult(), null, Timeout.Infinite, false);
        try
        {
            if (!startup) Perform(TrayAction.Open);
            await stopping.Task;
            await ui.CloseAsync();
            await keyWork;
        }
        finally
        {
            coordinator.StateChanged -= UpdateTrayLanguage;
            activation.Unregister(null);
            termination.Unregister(null);
        }
    }
}
