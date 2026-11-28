using LumaPaper.App.Helpers;
using LumaPaper.App.Localization;
using LumaPaper.App.ViewModels;
using LumaPaper.App.Views;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Services;
using LumaPaper.Hardware.Windows.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LumaPaper.App;

public sealed partial class App : Application
{
    private readonly ServiceProvider _services;
    private readonly DispatcherQueue _queue;
    private readonly AdaptationCoordinator _coordinator;
    private readonly IHotkeyService _hotkeys;
    private TrayIconManager? _tray;
    private TrayFlyoutWindow? _flyout;
    private PaperCalibrationDialog? _calibration;
    private HardwareInspectorWindow? _inspector;
    private RegisteredWaitHandle? _activation;
    private string? _calibrationTarget;
    private bool _exiting;

    public App()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        _services = new ServiceCollection()
            .AddSingleton<IProfileStorageService, ProfileStorageService>()
            .AddSingleton<IAmbientLightProvider, SensorFreeAmbientLightProvider>()
            .AddSingleton<IColorCalibrationService, WindowsGammaColorService>()
            .AddSingleton<DisplayTopologyWatcher>()
            .AddSingleton<IDisplayHardwareService, WindowsDisplayHardwareService>()
            .AddSingleton<IHotkeyService, GlobalHotkeyService>()
            .AddSingleton<AdaptationCoordinator>().BuildServiceProvider();
        _coordinator = _services.GetRequiredService<AdaptationCoordinator>();
        _hotkeys = _services.GetRequiredService<IHotkeyService>();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        await _coordinator.InitializeAsync();
        UiLanguage.Initialize(_coordinator.Config.Language);
        UiLanguage.Changed += OnLanguageChanged;
        _hotkeys.HotkeyPressed += OnHotkey;
        UiLanguage.HotkeysAvailable = _hotkeys.RegisterDefaultHotkeys();
        _coordinator.StateChanged += OnStateChanged;
        _coordinator.DisplaysUpdated += OnStateChanged;
        CreatePanel();
        _tray = new TrayIconManager(ToggleFlyout, () => ShowCalibration(), ShowInspector, ExitApplication);
        _tray.Initialize();
        _activation = ThreadPool.RegisterWaitForSingleObject(Program.Activation!,
            (_, _) => _queue.TryEnqueue(ShowFlyout), null, Timeout.Infinite, false);
        ShowFlyout();
    }

    private void CreatePanel()
    {
        _flyout = new TrayFlyoutWindow(new TrayFlyoutViewModel(_coordinator,
            () => ShowCalibration(), ShowInspector, ExitApplication));
        Localize(_flyout);
    }

    private static void Localize(Window window)
    {
        if (window.Content is FrameworkElement root)
            root.Language = UiLanguage.Tag;
    }

    private void ToggleFlyout()
    {
        if (_flyout?.AppWindow.IsVisible == true)
            _flyout.AppWindow.Hide();
        else
            ShowFlyout();
    }

    private void ShowFlyout()
    {
        if (_exiting || _flyout is null) return;
        var (handle, id, guid) = _tray?.GetIconIdentifier() ?? (0, 0u, Guid.Empty);
        NativeWindowHelper.PositionFlyoutNearTray(_flyout, TrayFlyoutWindow.FlyoutWidthDip,
            TrayFlyoutWindow.FlyoutHeightDip, handle, id, guid);
        _flyout.AppWindow.Show();
        NativeWindowHelper.BringToForeground(_flyout);
    }

    private void ShowCalibration(string? displayId = null)
    {
        _calibrationTarget = displayId ?? _flyout?.ViewModel.SelectedDisplay?.DisplayId;
        _calibration ??= new PaperCalibrationDialog(new PaperCalibrationViewModel(_coordinator));
        Localize(_calibration);
        _calibration.ViewModel.LoadProfiles(_calibrationTarget);
        if (_calibrationTarget != null && _coordinator.Displays.TryGetValue(_calibrationTarget, out var display))
            NativeWindowHelper.CenterOnDisplay(_calibration, display.GdiDeviceName);
        _calibration.AppWindow.Show();
        NativeWindowHelper.BringToForeground(_calibration);
    }

    private void ShowInspector()
    {
        _inspector ??= new HardwareInspectorWindow(new HardwareInspectorViewModel(
            _coordinator, _services.GetRequiredService<IColorCalibrationService>()), ShowCalibration);
        Localize(_inspector);
        _inspector.ViewModel.RefreshTelemetry();
        _inspector.AppWindow.Show();
        NativeWindowHelper.BringToForeground(_inspector);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // Rebuild after the originating button click completes.
        _queue.TryEnqueue(async () =>
        {
            if (_exiting) return;
            _coordinator.Config.Language = UiLanguage.Tag;
            var oldPanel = _flyout!;
            string? displayId = oldPanel.ViewModel.SelectedDisplay?.DisplayId;
            bool inspectorVisible = _inspector?.AppWindow.IsVisible == true;
            bool calibrationVisible = _calibration?.AppWindow.IsVisible == true;
            var inspectorSection = _inspector?.ActiveSection;
            var inspectorDisplayId = _inspector?.ViewModel.SelectedDisplay?.DisplayId;
            var previousTarget = _calibrationTarget;
            CreatePanel();
            if (_flyout!.ViewModel.Displays.FirstOrDefault(d => d.DisplayId == displayId) is { } selected)
                _flyout.ViewModel.SelectedDisplay = selected;
            CloseSecondaryWindows();
            oldPanel.ViewModel.Dispose();
            oldPanel.AllowClose = true;
            oldPanel.Close();
            _tray!.RefreshLanguage();
            if (inspectorVisible)
            {
                ShowInspector();
                if (inspectorSection != null) _inspector!.RestoreSelection(inspectorSection, inspectorDisplayId);
            }
            if (calibrationVisible) ShowCalibration(previousTarget);
            if (!inspectorVisible && !calibrationVisible) ShowFlyout();
            await _coordinator.SaveConfigAsync(_coordinator.Config);
        });
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (_inspector?.AppWindow.IsVisible == true) _inspector.ViewModel.RefreshTelemetry();
    }

    private void OnHotkey(object? sender, HotkeyAction action)
    {
        _queue.TryEnqueue(() =>
        {
            if (_exiting || _flyout is null) return;
            var vm = _flyout.ViewModel;
            var command = action switch
            {
                HotkeyAction.BrightnessUp => vm.StepUpCommand,
                HotkeyAction.BrightnessDown => vm.StepDownCommand,
                HotkeyAction.TogglePaperWhite => (System.Windows.Input.ICommand)vm.TogglePaperWhiteCommand,
                HotkeyAction.ResetDefault => vm.ResetToHardwareDefaultCommand,
                _ => null
            };
            if (command?.CanExecute(null) == true) command.Execute(null);
        });
    }

    private void CloseSecondaryWindows()
    {
        if (_calibration is not null)
        {
            _calibration.AllowClose = true;
            _calibration.Close();
            _calibration = null;
        }
        if (_inspector is not null)
        {
            _inspector.AllowClose = true;
            _inspector.Close();
            _inspector = null;
        }
    }

    private async void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        if (_flyout != null) await _flyout.ViewModel.FinishBrightnessChangesAsync();
        _activation?.Unregister(null);
        UiLanguage.Changed -= OnLanguageChanged;
        _coordinator.StateChanged -= OnStateChanged;
        _coordinator.DisplaysUpdated -= OnStateChanged;
        _hotkeys.HotkeyPressed -= OnHotkey;
        _flyout?.ViewModel.Dispose();
        CloseSecondaryWindows();
        _tray?.Dispose();
        _services.Dispose();
        if (_flyout is not null)
        {
            _flyout.AllowClose = true;
            _flyout.Close();
        }
        Exit();
    }
}
