using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LumaPaper.App.Localization;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using Microsoft.UI.Dispatching;
using static LumaPaper.App.Localization.UiLanguage;

namespace LumaPaper.App.ViewModels;

public sealed record DisplayChoice(string DisplayId, string DisplayName, BrightnessProtocol Protocol);

public partial class TrayFlyoutViewModel : ObservableObject, IDisposable
{
    private enum EditKind { Brightness, AdjustBrightness, ResetBrightness, Mode, WhitePoint, EnableWhite }
    private sealed record Edit(string DisplayId, EditKind Kind, int Value, int Preview);
    private readonly LinkedList<Edit> _edits = new();
    private LinkedListNode<Edit>? _writing;
    private Task _deviceWrites = Task.CompletedTask;
    private Task _selectionWrite = Task.CompletedTask;
    private readonly IAdaptationSession _coordinator;
    private readonly DispatcherQueue _queue = DispatcherQueue.GetForCurrentThread();
    private readonly Action _openCalibration;
    private readonly Action _openHardwareInspector;
    private readonly Action _exitApplication;
    private readonly Func<string?, Task> _selectDisplay;
    private readonly string? _initialDisplayId;
    private bool _syncingDisplays;
    private bool _disposed;
    private string? _failedDisplayId;

    public ObservableCollection<DisplayChoice> Displays { get; } = [];
    [ObservableProperty] private DisplayChoice? _selectedDisplay;
    [ObservableProperty] private bool _hasDisplay;
    [ObservableProperty] private bool _canAdjustBrightness;
    [ObservableProperty] private bool _canSelectAuto;
    [ObservableProperty] private bool _canUsePaperWhite;
    [ObservableProperty] private bool _isSolarScheduleMode;
    [ObservableProperty] private bool _isPaperWhiteEnabled;
    [ObservableProperty] private int _brightnessPercent;
    [ObservableProperty] private int _minimumBrightness;
    [ObservableProperty] private int _whitePointKelvin = 6500;
    [ObservableProperty] private int _hardwareDefaultBrightness;
    [ObservableProperty] private string _hardwareDefaultLabel = "—";
    [ObservableProperty] private string _modeStatusText = "";
    [ObservableProperty] private string _whitePointStatus = "";
    [ObservableProperty] private string _warningText = "";
    public string BrightnessLabel => HasDisplay ? $"{BrightnessPercent}%" : "—";
    public bool HasWarning => WarningText.Length != 0;

    public TrayFlyoutViewModel(IAdaptationSession coordinator, Action openCalibration,
        Action openHardwareInspector, Action exitApplication, string? initialDisplayId, Func<string?, Task> selectDisplay)
    {
        _coordinator = coordinator;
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
        if (_syncingDisplays || value is null) return;
        SyncState();
        _selectionWrite = SaveSelectionAsync(_selectionWrite, value.DisplayId);
    }

    private async Task SaveSelectionAsync(Task previous, string displayId)
    {
        try { await previous; await _selectDisplay(displayId); }
        catch (Exception ex) { ReportFailure(displayId, ex); SyncState(); }
    }

    private void ReportFailure(string id, Exception ex)
    {
        System.Diagnostics.Debug.WriteLine(ex);
        _failedDisplayId = id;
    }

    public void SetBrightness(int value)
    {
        if (CanAdjustBrightness) Enqueue(EditKind.Brightness, Math.Clamp(value, MinimumBrightness, 100));
    }

    public void SetWhitePoint(int kelvin)
    {
        if (CanUsePaperWhite && IsPaperWhiteEnabled)
            Enqueue(EditKind.WhitePoint, Math.Clamp(kelvin, PaperWhiteMapper.MinKelvin, PaperWhiteMapper.MaxKelvin));
    }

    public void SetWhiteEnabled(bool enabled)
    {
        if (CanUsePaperWhite && enabled != IsPaperWhiteEnabled) Enqueue(EditKind.EnableWhite, enabled ? 1 : 0);
    }

    public void SetAuto(bool automatic)
    {
        if (CanAdjustBrightness && (!automatic || CanSelectAuto) && automatic != IsSolarScheduleMode)
            Enqueue(EditKind.Mode, automatic ? 1 : 0);
    }

    [RelayCommand] private void StepDown() { if (CanAdjustBrightness) Enqueue(EditKind.AdjustBrightness, -5); }
    [RelayCommand] private void StepUp() { if (CanAdjustBrightness) Enqueue(EditKind.AdjustBrightness, 5); }
    [RelayCommand] private void ResetToHardwareDefault()
    {
        if (CanAdjustBrightness) Enqueue(EditKind.ResetBrightness, HardwareDefaultBrightness);
    }

    public void ApplyPreset(string id)
    {
        var preset = ScenePreset.BuiltInPresets.FirstOrDefault(p => p.Id == id);
        if (preset is not null) SetBrightness(preset.TargetBrightness);
    }

    // Keep gesture order across both sections. Coalesce only adjacent slider samples for the same device.
    private void Enqueue(EditKind kind, int value)
    {
        if (_disposed || SelectedDisplay is null) return;
        int preview = kind == EditKind.AdjustBrightness ? Math.Clamp(BrightnessPercent + value, MinimumBrightness, 100) : value;
        var edit = new Edit(SelectedDisplay.DisplayId, kind, value, preview);
        if (kind is EditKind.Brightness or EditKind.WhitePoint && _edits.Last is { } last && last != _writing &&
            last.Value.DisplayId == edit.DisplayId && last.Value.Kind == kind) last.Value = edit;
        else _edits.AddLast(edit);
        if (_deviceWrites.IsCompleted) _deviceWrites = DrainAsync();
        SyncState();
    }

    private async Task DrainAsync()
    {
        await Task.Yield();
        while (!_disposed && _edits.First is { } node)
        {
            if (node.Value.Kind is EditKind.Brightness or EditKind.WhitePoint) await Task.Delay(65);
            if (_disposed) return;
            _writing = node;
            var (id, kind, value, _) = node.Value;
            try
            {
                await (kind switch
                {
                    EditKind.Brightness => _coordinator.SetManualBrightnessAsync(id, value),
                    EditKind.AdjustBrightness => _coordinator.AdjustBrightnessAsync(id, value),
                    EditKind.ResetBrightness => _coordinator.ResetToHardwareDefaultAsync(id),
                    EditKind.Mode => _coordinator.SetDisplayModeAsync(id, value == 1 ? AdaptationMode.SolarSchedule : AdaptationMode.Manual),
                    EditKind.WhitePoint => _coordinator.SetManualWhitePointAsync(id, value),
                    EditKind.EnableWhite => _coordinator.SetPaperWhiteAsync(id, value == 1),
                    _ => throw new InvalidOperationException()
                });
                if (_failedDisplayId == id) _failedDisplayId = null;
            }
            catch (Exception ex) { ReportFailure(id, ex); }
            _edits.Remove(node);
            _writing = null;
            SyncState();
        }
    }

    public Task FinishPendingChangesAsync() => Task.WhenAll(_deviceWrites, _selectionWrite);

    [RelayCommand] private async Task OpenCalibrationAsync()
    {
        await FinishPendingChangesAsync();
        if (!_disposed) _openCalibration();
    }
    [RelayCommand] private void OpenHardwareInspector() => _openHardwareInspector();
    [RelayCommand] private void Exit() => _exitApplication();

    private void OnStateChanged(object? sender, EventArgs e) => Dispatch(SyncState);
    private void OnDisplaysUpdated(object? sender, EventArgs e) => Dispatch(SyncFromCoordinator);
    private void Dispatch(Action action)
    {
        if (_queue.HasThreadAccess) action();
        else _queue.TryEnqueue(() => action());
    }

    public void SyncFromCoordinator()
    {
        if (_disposed) return;
        _syncingDisplays = true;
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
            string? primary = screens.FirstOrDefault(d => d.IsPrimary)?.DisplayId;
            SelectedDisplay = Displays.FirstOrDefault(d => d.DisplayId == previousId) ??
                Displays.FirstOrDefault(d => d.DisplayId == primary) ?? Displays.FirstOrDefault();
        }
        finally { _syncingDisplays = false; }
        SyncState();
    }

    private void SyncState()
    {
        if (_disposed) return;
        string id = SelectedDisplay?.DisplayId ?? "";
        _coordinator.Displays.TryGetValue(id, out var display);
        _coordinator.Profiles.TryGetValue(id, out var profile);
        var paper = _coordinator.PaperProfiles.FirstOrDefault(p => p.Id == profile?.ActivePaperProfileId);
        HasDisplay = display != null && profile != null;
        bool hdr = display?.IsHdrActive == true || profile?.HdrActive == true;
        bool suspended = display?.IsControlSuspended == true;
        CanAdjustBrightness = HasDisplay && !suspended && display!.ActiveProtocol != BrightnessProtocol.Unavailable &&
            !(hdr && display.ActiveProtocol == BrightnessProtocol.SoftwareGamma);
        CanSelectAuto = CanAdjustBrightness && display?.RequiresExplicitControl != true;
        MinimumBrightness = display?.ActiveProtocol == BrightnessProtocol.SoftwareGamma ? PaperWhiteMapper.MinSoftwareBrightness : 0;
        CanUsePaperWhite = HasDisplay && !hdr && !suspended;
        bool automatic = HasDisplay && _coordinator.GetDisplayState(id) == CoordinatorState.SolarTracking;
        int brightness = profile?.CurrentBrightness ?? 0;
        bool enabled = profile?.PaperWhiteEnabled == true;
        int? direct = profile?.ManualWhitePointKelvin;
        foreach (var edit in _edits)
        {
            if (edit.DisplayId != id) continue;
            switch (edit.Kind)
            {
                case EditKind.Mode: automatic = edit.Value == 1; break;
                case EditKind.Brightness:
                case EditKind.AdjustBrightness:
                case EditKind.ResetBrightness: brightness = edit.Preview; automatic = false; break;
                case EditKind.EnableWhite: enabled = edit.Value == 1; break;
                case EditKind.WhitePoint: direct = edit.Value; enabled = true; break;
            }
        }
        IsSolarScheduleMode = automatic;
        BrightnessPercent = brightness;
        OnPropertyChanged(nameof(BrightnessLabel));
        HardwareDefaultBrightness = profile?.HardwareDefaultBrightness ?? 0;
        HardwareDefaultLabel = HasDisplay ? T($"恢复到 {HardwareDefaultBrightness}%", $"Restore {HardwareDefaultBrightness}%") : "—";
        ModeStatusText = !HasDisplay ? T("等待连接显示器", "Waiting for a display")
            : automatic ? T("按日照调节，手调亮度将切到手动", "Following the sun schedule. Adjust brightness to switch to Manual.")
            : T("保持当前亮度", "Holding the current brightness");
        WarningText = !HasDisplay ? "" : suspended ? T("显示器连接变化，控制已暂停。", "Controls paused while the display connection changes.")
            : !CanAdjustBrightness ? T("当前输出不支持调节亮度。", "Brightness is unavailable on this output.")
            : profile?.LastApplyFailed == true || _failedDisplayId == id ? T("驱动未确认上次更改。", "The driver did not confirm the last change.")
            : !CanSelectAuto ? T("显示器身份未确认，仅可手动调节。", "Display identity unconfirmed. Use manual controls.") : "";
        OnPropertyChanged(nameof(HasWarning));
        IsPaperWhiteEnabled = CanUsePaperWhite && enabled;
        WhitePointKelvin = direct ?? paper?.Kelvin ?? 6500;
        WhitePointStatus = !HasDisplay ? "—" : hdr ? T("系统 HDR 管理白点", "Windows HDR manages the white point")
            : !enabled ? T("显示器原生白点", "Native display white")
            : direct != null || paper == null ? $"{WhitePointKelvin} K"
            : $"{UiLanguage.PaperProfileName(paper)} · {WhitePointKelvin} K";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _coordinator.StateChanged -= OnStateChanged;
        _coordinator.DisplaysUpdated -= OnDisplaysUpdated;
    }
}
