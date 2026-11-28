using LumaPaper.App.Helpers;
using LumaPaper.App.Localization;
using LumaPaper.App.ViewModels;
using LumaPaper.App.Views;
using LumaPaper.Core.Ipc;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LumaPaper.App;

public sealed partial class App : Application
{
    private readonly DispatcherQueue _queue;
    private readonly RemoteSession _coordinator;
    private readonly Queue<UiIntent> _pendingIntents = new();
    private TrayFlyoutWindow? _flyout;
    private PaperCalibrationDialog? _calibration;
    private HardwareInspectorWindow? _inspector;
    private string? _calibrationTarget;
    private bool _ready;
    private bool _exiting;
    private int _visibilityVersion;
    private Task _languageChange = Task.CompletedTask;

    public App()
    {
        InitializeComponent();
        _queue = DispatcherQueue.GetForCurrentThread();
        _coordinator = new RemoteSession(Program.PipeName);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        _coordinator.IntentReceived += OnIntentReceived;
        _coordinator.Disconnected += OnDisconnected;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await _coordinator.ConnectAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            if (!_exiting) CloseClient();
            return;
        }
        if (_exiting) return;
        UiLanguage.Initialize(_coordinator.Config.Language);
        UiLanguage.Changed += OnLanguageChanged;
        _coordinator.StateChanged += OnStateChanged;
        _coordinator.DisplaysUpdated += OnStateChanged;
        _flyout = new TrayFlyoutWindow(new TrayFlyoutViewModel(_coordinator,
            () => ShowCalibration(), ShowInspector, () => _ = ExitClientAsync(true),
            _coordinator.SelectedDisplayId, id => _coordinator.SelectDisplayAsync(id)));
        AttachWindow(_flyout);
        _ready = true;
        while (_pendingIntents.TryDequeue(out var intent)) HandleIntent(intent.Kind, intent.DisplayId);
        if (!AnyWindowVisible && !_exiting)
            _ = RetireWhenHiddenAsync(_visibilityVersion, 3000);
    }

    private void OnIntentReceived(object? sender, UiIntent intent)
    {
        if (_exiting) return;
        if (!_ready) { _pendingIntents.Enqueue(intent); return; }
        HandleIntent(intent.Kind, intent.DisplayId);
    }

    private void HandleIntent(UiIntentKind kind, string? displayId)
    {
        if (_exiting) return;
        switch (kind)
        {
            case UiIntentKind.Show: ShowFlyout(); break;
            case UiIntentKind.Toggle: ToggleFlyout(); break;
            case UiIntentKind.Calibrate: ShowCalibration(displayId); break;
            case UiIntentKind.Inspect: ShowInspector(displayId); break;
            case UiIntentKind.Quit: _ = ExitClientAsync(false); break;
        }
    }

    private void OnDisconnected(object? sender, EventArgs e) => _ = ExitClientAsync(false);

    private void AttachWindow(Window window)
    {
        Localize(window);
        window.AppWindow.Changed += (_, args) =>
        {
            if (args.DidVisibilityChange) QueueIdleCheck();
        };
    }

    private bool AnyWindowVisible => _flyout?.AppWindow.IsVisible == true ||
        _calibration?.AppWindow.IsVisible == true || _inspector?.AppWindow.IsVisible == true;

    private void QueueIdleCheck()
    {
        int revision = ++_visibilityVersion;
        if (_ready && !_exiting && !AnyWindowVisible)
            _ = RetireWhenHiddenAsync(revision);
    }

    private async Task RetireWhenHiddenAsync(int revision, int delay = 180)
    {
        // A tray click, a nested flyout or a window switch can briefly deactivate the panel.
        await Task.Delay(delay);
        bool StillHidden() => !_exiting && revision == _visibilityVersion && !AnyWindowVisible;
        if (!StillHidden()) return;
        await Task.WhenAll(FinishWindowOperationsAsync(), _languageChange);
        if (StillHidden()) await ExitClientAsync(false);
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

        NativeWindowHelper.PositionFlyoutNearTray(_flyout, TrayFlyoutWindow.FlyoutWidthDip,
            TrayFlyoutWindow.FlyoutHeightDip, (nint)_coordinator.TrayOwnerHwnd, _coordinator.TrayIconId, _coordinator.TrayIconGuid);
        _flyout.AppWindow.Show();
        NativeWindowHelper.BringToForeground(_flyout);
    }

    private void ShowCalibration(string? displayId = null)
    {
        if (_exiting) return;
        string? target = displayId ?? _flyout?.ViewModel.SelectedDisplay?.DisplayId;
        if (_calibration is null)
        {
            _calibration = new PaperCalibrationDialog(new PaperCalibrationViewModel(_coordinator));
            AttachWindow(_calibration);
        }
        if (_calibration.PendingSave.IsCompleted && (!_calibration.AppWindow.IsVisible || _calibrationTarget != target))
        {
            _calibrationTarget = target;
            _calibration.ViewModel.LoadProfiles(target);
        }
        if (_calibrationTarget != null && _coordinator.Displays.TryGetValue(_calibrationTarget, out var display))
            NativeWindowHelper.CenterOnDisplay(_calibration, display.GdiDeviceName);
        _calibration.AppWindow.Show();
        NativeWindowHelper.BringToForeground(_calibration);
    }

    private void ShowInspector() => ShowInspector(null);

    private void ShowInspector(string? displayId)
    {
        if (_exiting) return;
        if (_inspector is null)
        {
            _inspector = new HardwareInspectorWindow(new HardwareInspectorViewModel(_coordinator), ShowCalibration);
            AttachWindow(_inspector);
            displayId ??= _flyout?.ViewModel.SelectedDisplay?.DisplayId;
        }
        _inspector.ViewModel.RefreshTelemetry(_coordinator.HotkeyBindings);
        if (displayId is not null) _inspector.RestoreSelection(_inspector.ActiveSection, displayId);
        _inspector.AppWindow.Show();
        NativeWindowHelper.BringToForeground(_inspector);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _queue.TryEnqueue(() =>
        {
            if (!_exiting)
                _languageChange = RefreshLanguageAsync(_languageChange, sender);
        });
    }

    private async Task RefreshLanguageAsync(Task previous, object? origin)
    {
        await previous;
        if (_exiting) return;
        await FinishWindowOperationsAsync();
        if (_exiting) return;
        var oldPanel = _flyout!;
        bool showInspector = _inspector?.AppWindow.IsVisible == true;
        bool showCalibration = _calibration?.AppWindow.IsVisible == true;
        var inspectorModel = _inspector?.ViewModel;
        var inspectorSection = _inspector?.ActiveSection;
        var calibrationModel = _calibration?.ViewModel;
        var inspectorId = inspectorModel?.SelectedDisplay?.DisplayId;

        oldPanel.ViewModel.SyncFromCoordinator();
        _flyout = new TrayFlyoutWindow(oldPanel.ViewModel);
        AttachWindow(_flyout);
        CloseSecondaryWindows();
        oldPanel.AllowClose = true;
        oldPanel.Close();
        if (inspectorModel != null)
        {
            _inspector = new HardwareInspectorWindow(inspectorModel, ShowCalibration);
            AttachWindow(_inspector);
            inspectorModel.RefreshTelemetry(_coordinator.HotkeyBindings);
            _inspector.RestoreSelection(inspectorSection, inspectorId);
            if (showInspector) _inspector.AppWindow.Show();
        }
        if (calibrationModel != null)
        {
            calibrationModel.RefreshLanguage();
            _calibration = new PaperCalibrationDialog(calibrationModel);
            AttachWindow(_calibration);
            if (showCalibration)
            {
                if (_calibrationTarget != null && _coordinator.Displays.TryGetValue(_calibrationTarget, out var display))
                    NativeWindowHelper.CenterOnDisplay(_calibration, display.GdiDeviceName);
                _calibration.AppWindow.Show();
            }
        }
        if (origin is HardwareInspectorWindow && showInspector) NativeWindowHelper.BringToForeground(_inspector!);
        else ShowFlyout();

        try { await _coordinator.SetLanguageAsync(UiLanguage.Tag); }
        catch (Exception ex)
        {
            if (_exiting) return;
            var root = (origin is HardwareInspectorWindow ? _inspector?.Content : _flyout.Content)?.XamlRoot;
            if (root is not null)
            {
                var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
                {
                    XamlRoot = root, Title = UiLanguage.T("未能保存语言设置", "Could not save the language setting"),
                    Content = ex.Message, CloseButtonText = UiLanguage.T("关闭", "Close")
                };
                _ = dialog.ShowAsync();
            }
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (!_queue.HasThreadAccess) { _queue.TryEnqueue(RefreshInspector); return; }
        RefreshInspector();
    }

    private void RefreshInspector()
    {
        if (!_exiting && _inspector?.AppWindow.IsVisible == true)
            _inspector.ViewModel.RefreshTelemetry(_coordinator.HotkeyBindings);
    }

    private Task FinishWindowOperationsAsync() => Task.WhenAll(
        _flyout?.ViewModel.FinishPendingChangesAsync() ?? Task.CompletedTask,
        _calibration?.PendingSave ?? Task.CompletedTask,
        _inspector?.ViewModel.FinishPendingChangesAsync() ?? Task.CompletedTask);

    private void CloseSecondaryWindows()
    {
        if (_calibration is { } calibration)
        {
            _calibration = null;
            calibration.AllowClose = true;
            calibration.Close();
        }
        if (_inspector is { } inspector)
        {
            _inspector = null;
            inspector.AllowClose = true;
            inspector.Close();
        }
    }

    private async Task ExitClientAsync(bool exitResident)
    {
        if (_exiting) return;
        _coordinator.RejectNewIntents();
        _exiting = true;
        _flyout?.AppWindow.Hide();
        _calibration?.AppWindow.Hide();
        _inspector?.AppWindow.Hide();
        try
        {
            await Task.WhenAll(FinishWindowOperationsAsync(), _languageChange);
            if (exitResident) await _coordinator.RequestExitAsync();
            else await _coordinator.DetachAsync();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        finally { CloseClient(); }
    }

    private void CloseClient()
    {
        _exiting = true;
        UiLanguage.Changed -= OnLanguageChanged;
        _coordinator.IntentReceived -= OnIntentReceived;
        _coordinator.Disconnected -= OnDisconnected;
        _coordinator.StateChanged -= OnStateChanged;
        _coordinator.DisplaysUpdated -= OnStateChanged;
        _flyout?.ViewModel.Dispose();
        CloseSecondaryWindows();
        _coordinator.Dispose();
        if (_flyout is not null)
        {
            _flyout.AllowClose = true;
            _flyout.Close();
        }
        Exit();
    }
}
