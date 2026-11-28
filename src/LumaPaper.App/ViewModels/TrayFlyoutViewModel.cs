using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LumaPaper.App.Localization;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using static LumaPaper.App.Localization.UiLanguage;

namespace LumaPaper.App.ViewModels;

public sealed record DisplayChoice(string DisplayId, string DisplayName, BrightnessProtocol Protocol);

public partial class TrayFlyoutViewModel : ObservableObject, IDisposable
{
    private readonly IAdaptationSession _coordinator;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Action _openCalibration;
    private readonly Action _openHardwareInspector;
    private readonly Action _exitApplication;
    private readonly Func<string?, Task> _selectDisplay;
    private readonly string? _initialDisplayId;
    private readonly Dictionary<string, int> _pendingBrightness = new(StringComparer.OrdinalIgnoreCase);
    private Task _brightnessWrites = Task.CompletedTask;
    private Task _selectionWrite = Task.CompletedTask;
    private bool _isSyncing;
    private bool _disposed;
    private string? _failedDisplayId;

    public ObservableCollection<DisplayChoice> Displays { get; } = [];

    [ObservableProperty] private DisplayChoice? _selectedDisplay;
    [ObservableProperty] private bool _hasDisplay;
    [ObservableProperty] private bool _canAdjustBrightness;
    [ObservableProperty] private bool _canUsePaperWhite;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BrightnessLabel))]
    private int _brightnessPercent;

    public string BrightnessLabel => HasDisplay ? $"{BrightnessPercent}%" : "—";

    [ObservableProperty] private int _hardwareDefaultBrightness;
    [ObservableProperty] private string _hardwareDefaultLabel = "—";
    [ObservableProperty] private bool _isSolarScheduleMode;
    [ObservableProperty] private string _modeStatusText = "";
    [ObservableProperty] private bool _hasWarning;
    [ObservableProperty] private bool _isPaperWhiteEnabled;
    [ObservableProperty] private string _activePaperProfileName = "—";
    [ObservableProperty] private string _paperTargetDetails = "—";
    [ObservableProperty] private string _paperDescription = "";
    [ObservableProperty] private SolidColorBrush _paperSwatch = new(Color.FromArgb(255, 238, 226, 205));
    [ObservableProperty] private string _protocolBadgeText = "";

    public TrayFlyoutViewModel(IAdaptationSession coordinator, Action openCalibration,
        Action openHardwareInspector, Action exitApplication, string? initialDisplayId, Func<string?, Task> selectDisplay)
    {
        _coordinator = coordinator;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _openCalibration = openCalibration;
        _openHardwareInspector = openHardwareInspector;
        _exitApplication = exitApplication;
        _initialDisplayId = initialDisplayId;
        _selectDisplay = selectDisplay;
        _coordinator.StateChanged += OnStateChanged;
        _coordinator.DisplaysUpdated += OnDisplaysUpdated;
        SyncFromCoordinator();
    }

    partial void OnSelectedDisplayChanged(DisplayChoice? value)
    {
        if (_isSyncing) return;
        SyncState();
        if (value is not null) _selectionWrite = SaveSelectionAsync(_selectionWrite, value.DisplayId);
    }

    private async Task SaveSelectionAsync(Task previous, string displayId)
    {
        try
        {
            await previous;
            await _selectDisplay(displayId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            _failedDisplayId = displayId;
            SyncState();
        }
    }

    partial void OnBrightnessPercentChanged(int value)
    {
        if (_isSyncing || !CanAdjustBrightness || SelectedDisplay is null) return;
        // Each target stays attached to the display that received the gesture.
        _pendingBrightness[SelectedDisplay.DisplayId] = value;
        if (_brightnessWrites.IsCompleted) _brightnessWrites = DrainBrightnessAsync();
    }

    private async Task DrainBrightnessAsync()
    {
        while (!_disposed && _pendingBrightness.Count > 0)
        {
            // Slider events can arrive faster than a monitor can accept DDC writes.
            await Task.Delay(75);
            if (_disposed) return;
            var (id, level) = _pendingBrightness.First();
            try
            {
                await _coordinator.SetManualBrightnessAsync(id, level);
                if (_failedDisplayId == id) _failedDisplayId = null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                _failedDisplayId = id;
            }

            if (_disposed) return;
            if (_pendingBrightness[id] == level) _pendingBrightness.Remove(id);
            SyncState();
        }
    }

    public Task FinishBrightnessChangesAsync() => _brightnessWrites;

    public Task FinishPendingChangesAsync() => Task.WhenAll(_brightnessWrites, _selectionWrite,
        TogglePaperWhiteCommand.ExecutionTask ?? Task.CompletedTask, ToggleModeCommand.ExecutionTask ?? Task.CompletedTask);

    [RelayCommand]
    private void StepDown() => SetBrightness(BrightnessPercent - 5);

    [RelayCommand]
    private void StepUp() => SetBrightness(BrightnessPercent + 5);

    [RelayCommand]
    private void ResetToHardwareDefault() => SetBrightness(HardwareDefaultBrightness);

    public void ApplyPreset(string id)
    {
        var preset = ScenePreset.BuiltInPresets.FirstOrDefault(p => p.Id == id);
        if (preset is not null) SetBrightness(preset.TargetBrightness);
    }

    private void SetBrightness(int value)
    {
        if (CanAdjustBrightness) BrightnessPercent = Math.Clamp(value, 0, 100);
    }

    [RelayCommand]
    private async Task ToggleModeAsync()
    {
        await FinishBrightnessChangesAsync();
        var mode = IsSolarScheduleMode ? AdaptationMode.Manual : AdaptationMode.SolarSchedule;
        await ApplySettingAsync(SelectedDisplay?.DisplayId, () => _coordinator.SetAdaptationModeAsync(mode));
    }

    [RelayCommand]
    private async Task TogglePaperWhiteAsync()
    {
        if (!CanUsePaperWhite || SelectedDisplay is null) return;
        string id = SelectedDisplay.DisplayId;
        bool enable = !IsPaperWhiteEnabled;
        await FinishBrightnessChangesAsync();
        await ApplySettingAsync(id, () => _coordinator.SetPaperWhiteAsync(id, enable));
    }

    private async Task ApplySettingAsync(string? id, Func<Task> write)
    {
        if (_disposed) return;
        try
        {
            await write();
            if (_failedDisplayId == id) _failedDisplayId = null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            _failedDisplayId = id;
        }
        SyncState();
    }

    [RelayCommand] private void OpenCalibration() => _openCalibration();
    [RelayCommand] private void OpenHardwareInspector() => _openHardwareInspector();
    [RelayCommand] private void Exit() => _exitApplication();

    private void OnStateChanged(object? sender, EventArgs e) => Dispatch(SyncState);
    private void OnDisplaysUpdated(object? sender, EventArgs e) => Dispatch(SyncFromCoordinator);

    private void Dispatch(Action action)
    {
        if (_dispatcherQueue.HasThreadAccess) action();
        else _dispatcherQueue.TryEnqueue(() => action());
    }

    public void SyncFromCoordinator()
    {
        if (_disposed) return;
        _isSyncing = true;
        try
        {
            string? previousId = SelectedDisplay?.DisplayId ?? _initialDisplayId;
            var screens = _coordinator.Displays.Values.ToArray();
            var choices = screens.Select(d =>
            {
                string name = string.IsNullOrWhiteSpace(d.EdidModel) || d.EdidModel == "Generic Monitor"
                    ? T("显示器", "Monitor") : d.EdidModel;
                if (screens.Count(other => other.EdidModel == d.EdidModel) > 1)
                    name += $" · {d.GdiDeviceName.Split('\\').Last()}";
                if (d.IsPrimary) name += T("（主显示器）", " (Primary)");
                return new DisplayChoice(d.DisplayId, name, d.ActiveProtocol);
            }).ToArray();

            if (!Displays.SequenceEqual(choices))
            {
                Displays.Clear();
                foreach (var choice in choices) Displays.Add(choice);
            }
            string? primaryId = screens.FirstOrDefault(d => d.IsPrimary)?.DisplayId;
            SelectedDisplay = Displays.FirstOrDefault(d => d.DisplayId == previousId)
                ?? Displays.FirstOrDefault(d => d.DisplayId == primaryId) ?? Displays.FirstOrDefault();
        }
        finally { _isSyncing = false; }
        SyncState();
    }

    private void SyncState()
    {
        if (_disposed) return;
        _isSyncing = true;
        try
        {
            string id = SelectedDisplay?.DisplayId ?? "";
            _coordinator.Displays.TryGetValue(id, out var display);
            _coordinator.Profiles.TryGetValue(id, out var profile);
            HasDisplay = display is not null && profile is not null;
            bool hdr = display?.IsHdrActive == true || profile?.HdrActive == true;
            CanAdjustBrightness = HasDisplay && !(hdr && display!.ActiveProtocol == BrightnessProtocol.SoftwareGamma);
            CanUsePaperWhite = HasDisplay && !hdr;
            IsSolarScheduleMode = _coordinator.Config.ActiveMode == AdaptationMode.SolarSchedule;
            BrightnessPercent = _pendingBrightness.TryGetValue(id, out int pending)
                ? pending : profile?.CurrentBrightness ?? 0;
            OnPropertyChanged(nameof(BrightnessLabel));
            HardwareDefaultBrightness = profile?.HardwareDefaultBrightness ?? 0;
            HardwareDefaultLabel = HasDisplay
                ? T($"硬件默认 {HardwareDefaultBrightness}%", $"{HardwareDefaultBrightness}% hardware default")
                : "—";

            bool failed = profile?.LastApplyFailed == true || _failedDisplayId == id;
            HasWarning = HasDisplay && (failed || !CanAdjustBrightness);
            ModeStatusText = !HasDisplay ? T("等待连接显示器", "Waiting for a display")
                : failed ? T("显示器设置未能应用", "Display settings could not be applied")
                : !CanAdjustBrightness ? T("HDR 下无法软件调光", "Software dimming unavailable in HDR")
                : _coordinator.GetDisplayState(id) switch
                {
                    CoordinatorState.SolarTracking => T("日照模式", "Solar schedule"),
                    CoordinatorState.ManualOverrideActive => T("日照模式 · 手动覆盖", "Solar schedule · manual override"),
                    CoordinatorState.EasingBackToSolar => T("正在恢复日照模式", "Returning to solar schedule"),
                    _ => T("手动模式", "Manual mode")
                };
            ProtocolBadgeText = display?.ActiveProtocol switch
            {
                BrightnessProtocol.DdcCi => "DDC/CI",
                BrightnessProtocol.Wmi => "WMI",
                BrightnessProtocol.SoftwareGamma => T("软件调光", "Software dimming"),
                _ => ""
            };

            IsPaperWhiteEnabled = CanUsePaperWhite && profile?.PaperWhiteEnabled == true;
            PaperDescription = hdr
                ? T("HDR 已开启。关闭系统 HDR 后即可匹配纸白。", "Turn off Windows HDR to match the display to paper.")
                : T("在当前光线下，将屏幕白色与桌上的纸张进行比较。", "Compare screen white with a sheet of paper under your current lighting.");
            var paper = HasDisplay ? _coordinator.PaperProfiles.FirstOrDefault(p => p.Id == profile!.ActivePaperProfileId)
                ?? _coordinator.PaperProfiles.FirstOrDefault() : null;
            ActivePaperProfileName = paper is null ? T("无纸白配置", "No paper profile") : UiLanguage.PaperProfileName(paper);
            PaperTargetDetails = paper is null ? "—" : $"{paper.Kelvin} K · {paper.LuminanceNits} cd/m²";
            var rgb = PaperWhiteMapper.KelvinToRgbMultipliers(paper?.Kelvin ?? 6500);
            var tint = Color.FromArgb(255, (byte)Math.Round(rgb.R * 255), (byte)Math.Round(rgb.G * 255), (byte)Math.Round(rgb.B * 255));
            if (PaperSwatch.Color != tint) PaperSwatch = new SolidColorBrush(tint);
        }
        finally { _isSyncing = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _coordinator.StateChanged -= OnStateChanged;
        _coordinator.DisplaysUpdated -= OnDisplaysUpdated;
    }
}
