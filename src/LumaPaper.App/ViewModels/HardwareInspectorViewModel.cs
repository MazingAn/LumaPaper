using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LumaPaper.App.Localization;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using static LumaPaper.App.Localization.UiLanguage;

namespace LumaPaper.App.ViewModels;

public sealed record InspectorDisplay(string DisplayId, string Label);
public sealed record InspectorShortcut(string ActionLabel, string ShortcutLabel);

public sealed record DisplayTelemetry
{
    public string Model { get; init; } = "—";
    public string Manufacturer { get; init; } = "—";
    public string Resolution { get; init; } = "—";
    public string Protocol { get; init; } = "—";
    public string Luminance { get; init; } = "—";
    public string Gamma { get; init; } = "—";
    public string Baseline { get; init; } = "—";
    public string Status { get; init; } = "—";
    public string Connection { get; init; } = "—";
    public string Device { get; init; } = "—";
    public string Product { get; init; } = "—";
    public string SerialHash { get; init; } = "—";
    public string Size { get; init; } = "—";
    public string Hdr { get; init; } = "—";
    public string Brightness { get; init; } = "—";
    public string Paper { get; init; } = "—";
    public string Ramp { get; init; } = "—";
}

public partial class HardwareInspectorViewModel : ObservableObject
{
    private readonly IAdaptationSession _coordinator;
    private IReadOnlyList<HotkeyBinding> _hotkeys = [];
    private string? _offsetDisplayId;
    private int _lastOffset;
    private bool _updatingDisplays;

    public ObservableCollection<InspectorDisplay> Displays { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDisplay), nameof(NoDisplays))]
    private InspectorDisplay? _selectedDisplay;

    public bool HasDisplay => SelectedDisplay != null;
    public bool NoDisplays => !HasDisplay;
    public bool MultipleDisplays => Displays.Count > 1;

    [ObservableProperty] private DisplayTelemetry _telemetry = new();
    [ObservableProperty] private double _minimumOffset = -20;
    [ObservableProperty] private double _maximumOffset = 20;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OffsetLabel))]
    [NotifyCanExecuteChangedFor(nameof(ApplyOffsetCommand))]
    private double _offset;

    public string OffsetLabel => FormatOffset(Offset);
    public string FormatOffset(double value) => value.ToString("+0;-0;0") + "%";

    private DisplayIdentity? SelectedHardware => SelectedDisplay is { } choice ? _coordinator.Displays.GetValueOrDefault(choice.DisplayId) : null;
    public bool CanSetMode => SelectedHardware is { IsControlSuspended: false } d && d.ActiveProtocol != BrightnessProtocol.Unavailable &&
        !(d.IsHdrActive && d.ActiveProtocol == BrightnessProtocol.SoftwareGamma);
    public bool CanUseAuto => CanSetMode && SelectedHardware?.RequiresExplicitControl != true;
    public bool CanCalibrate => SelectedHardware is { IsControlSuspended: false, IsHdrActive: false };
    public bool IsSolarMode => SelectedDisplay is { } choice && _coordinator.GetDisplayState(choice.DisplayId) == CoordinatorState.SolarTracking;
    public bool IsManualMode => HasDisplay && !IsSolarMode;

    public Task FinishPendingChangesAsync() => Task.WhenAll(ApplyOffsetCommand.ExecutionTask ?? Task.CompletedTask,
        SelectModeCommand.ExecutionTask ?? Task.CompletedTask, RefreshCommand.ExecutionTask ?? Task.CompletedTask,
        SaveScheduleCommand.ExecutionTask ?? Task.CompletedTask);

    [ObservableProperty] private TimeSpan _sunrise;
    [ObservableProperty] private TimeSpan _sunset;
    [ObservableProperty] private string _scheduleFeedback = "";
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty] private bool _hasError;

    public IReadOnlyList<InspectorShortcut> ShortcutRows =>
    [
        Shortcut(HotkeyAction.BrightnessUp, T("提高亮度", "Increase brightness")),
        Shortcut(HotkeyAction.BrightnessDown, T("降低亮度", "Decrease brightness")),
        Shortcut(HotkeyAction.TogglePaperWhite, T("切换纸白", "Toggle paper white")),
        Shortcut(HotkeyAction.ResetDefault, T("恢复亮度基线", "Restore brightness baseline"))
    ];

    private InspectorShortcut Shortcut(HotkeyAction action, string label)
    {
        var binding = _hotkeys.FirstOrDefault(b => b.Action == action);
        if (binding is null) return new(label, T("未注册", "Unavailable"));
        List<string> keys = [];
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Windows)) keys.Add("Win");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Control)) keys.Add("Ctrl");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Alt)) keys.Add("Alt");
        if (binding.Modifiers.HasFlag(HotkeyModifiers.Shift)) keys.Add("Shift");
        keys.Add(binding.VirtualKey switch
        {
            0x26 => "↑",
            0x28 => "↓",
            >= 0x41 and <= 0x5A => ((char)binding.VirtualKey).ToString(),
            >= 0x70 and <= 0x87 => $"F{binding.VirtualKey - 0x6F}",
            _ => $"VK 0x{binding.VirtualKey:X2}"
        });
        string shortcut = string.Join(" + ", keys);
        if (binding.IsFallback) shortcut += T("（备用）", " (alternate)");
        return new(label, shortcut);
    }

    public HardwareInspectorViewModel(IAdaptationSession coordinator)
    {
        _coordinator = coordinator;
        var times = SolarScheduleEngine.ResolveSunTimes(DateTime.Today, coordinator.Config.SolarLocation);
        Sunrise = times.Sunrise.ToTimeSpan();
        Sunset = times.Sunset.ToTimeSpan();
        RefreshTelemetry();
    }

    partial void OnSelectedDisplayChanged(InspectorDisplay? value)
    {
        if (!_updatingDisplays)
            UpdateSelectedTelemetry();
    }

    public void RefreshTelemetry(IReadOnlyList<HotkeyBinding>? hotkeys = null)
    {
        if (hotkeys != null && !_hotkeys.SequenceEqual(hotkeys))
        {
            _hotkeys = hotkeys;
            OnPropertyChanged(nameof(ShortcutRows));
        }
        string? previousId = SelectedDisplay?.DisplayId;
        var next = _coordinator.Displays.Values.Select(display =>
            new InspectorDisplay(display.DisplayId, display.EdidModel + " · " + display.GdiDeviceName)).ToList();
        if (!Displays.SequenceEqual(next))
        {
            _updatingDisplays = true;
            try
            {
                Displays.Clear();
                foreach (var display in next)
                    Displays.Add(display);
                SelectedDisplay = Displays.FirstOrDefault(d => d.DisplayId == previousId) ?? Displays.FirstOrDefault();
            }
            finally { _updatingDisplays = false; }
            OnPropertyChanged(nameof(MultipleDisplays));
        }

        UpdateSelectedTelemetry();
    }

    private void UpdateSelectedTelemetry()
    {
        OnPropertyChanged(nameof(IsSolarMode));
        OnPropertyChanged(nameof(IsManualMode));
        OnPropertyChanged(nameof(CanSetMode));
        OnPropertyChanged(nameof(CanUseAuto));
        OnPropertyChanged(nameof(CanCalibrate));
        if (SelectedDisplay == null ||
            !_coordinator.Displays.TryGetValue(SelectedDisplay.DisplayId, out var display) ||
            !_coordinator.Profiles.TryGetValue(SelectedDisplay.DisplayId, out var profile))
        {
            Telemetry = new();
            _offsetDisplayId = null;
            ApplyOffsetCommand.NotifyCanExecuteChanged();
            return;
        }

        string unknown = T("未报告", "Not reported");
        string protocol = display.ActiveProtocol switch
        {
            BrightnessProtocol.DdcCi => "DDC/CI",
            BrightnessProtocol.Wmi => "WMI",
            BrightnessProtocol.SoftwareGamma => T("SDR 软件调光", "SDR software dimming"),
            _ => T("不可用", "Unavailable")
        };
        var paper = _coordinator.PaperProfiles.FirstOrDefault(p => p.Id == profile.ActivePaperProfileId);
        Telemetry = new DisplayTelemetry
        {
            Model = display.EdidModel,
            Resolution = display.Resolution ?? unknown,
            Manufacturer = display.ManufacturerCode == "UNK" ? unknown : display.ManufacturerCode,
            Product = display.ProductCode == "0000" && display.ManufacturerCode == "UNK" ? unknown : display.ProductCode,
            Protocol = protocol,
            Luminance = display.MaxLuminanceNits > 0 ? $"{display.MaxLuminanceNits} nit" : unknown,
            Gamma = display.NativeGamma?.ToString("0.##") ?? unknown,
            Baseline = $"{profile.HardwareDefaultBrightness}%",
            Status = display.IsControlSuspended ? T("等待稳定连接", "Waiting for a stable connection") : display.RequiresExplicitControl ? T("仅手动控制", "Manual controls only") : profile.LastApplyFailed ? T("上次应用失败", "Last apply failed") : T("已连接", "Connected"),
            Connection = display.ConnectionType switch
            {
                "Internal (eDP/LVDS)" => T("内置 eDP/LVDS", "Internal eDP/LVDS"),
                "DisplayPort (Embedded)" => T("内嵌 DisplayPort", "Embedded DisplayPort"),
                "Digital" => T("数字连接", "Digital"),
                "Unknown" => unknown,
                _ => display.ConnectionType
            },
            Device = display.GdiDeviceName,
            SerialHash = string.IsNullOrEmpty(display.SerialNumberHash) ? unknown : display.SerialNumberHash,
            Size = display.MaxHorizontalCm > 0 && display.MaxVerticalCm > 0
                ? $"{display.MaxHorizontalCm} × {display.MaxVerticalCm} cm" : unknown,
            Hdr = display.IsHdrActive ? T("HDR 已启用", "HDR on")
                : display.IsHdrCapable ? T("支持 HDR，当前为 SDR", "HDR capable · SDR active") : "SDR",
            Brightness = $"{profile.CurrentBrightness}%",
            Paper = display.IsHdrActive ? T("HDR · 系统白点", "HDR · System white") :
                !profile.PaperWhiteEnabled ? T("显示器原生白点", "Native display white") :
                (profile.ManualWhitePointKelvin ?? paper?.Kelvin) is int k ? $"{k} K" : "—",
            Ramp = GetRampPreview(display, profile, paper)
        };

        int floor = display.ActiveProtocol == BrightnessProtocol.SoftwareGamma ? PaperWhiteMapper.MinSoftwareBrightness : 0;
        int minOffset = Math.Max(floor - profile.HardwareDefaultBrightness, Math.Min(-20, profile.UserOffset));
        if (_offsetDisplayId != display.DisplayId || profile.UserOffset != _lastOffset || MinimumOffset != minOffset)
        {
            _offsetDisplayId = display.DisplayId;
            _lastOffset = profile.UserOffset;
            MinimumOffset = minOffset;
            MaximumOffset = Math.Min(100 - profile.HardwareDefaultBrightness, Math.Max(20, _lastOffset));
            Offset = Math.Clamp(_lastOffset, MinimumOffset, MaximumOffset);
        }
        ApplyOffsetCommand.NotifyCanExecuteChanged();
    }

    private string GetRampPreview(DisplayIdentity display, DisplayProfile profile, PaperWhiteProfile? paper)
    {
        if (display.IsHdrActive)
            return T("HDR 已启用，系统旁路 SDR 伽马表。", "HDR is active. The SDR gamma ramp is bypassed.");

        bool software = display.ActiveProtocol == BrightnessProtocol.SoftwareGamma;
        GammaRamp? ramp = null;
        if (profile.PaperWhiteEnabled && (profile.ManualWhitePointKelvin ?? paper?.Kelvin) is int kelvin)
            ramp = PaperWhiteMapper.BuildGammaRamp(kelvin, 1, software ? profile.CurrentBrightness : null);
        else if (software)
            ramp = PaperWhiteMapper.BuildSoftwareBrightnessRamp(profile.CurrentBrightness);
        var samples = ramp is null ? _coordinator.GetNativeGammaSamples(display.DisplayId)
            : new[] { 64, 128, 192, 255 }.Select(i => new GammaSample(i, ramp.Red[i], ramp.Green[i], ramp.Blue[i])).ToArray();
        if (samples is null || samples.Count == 0)
            return T("未读取到伽马表", "Gamma ramp unavailable");
        return "        R     G     B\n" + string.Join("\n", samples.Select(point =>
            $"{(int)Math.Round(point.Index * 100.0 / 255),3}%  {point.Red,5} {point.Green,5} {point.Blue,5}"));
    }

    private bool CanApplyOffset() => CanSetMode && SelectedDisplay is { } selected &&
        _coordinator.Displays.TryGetValue(selected.DisplayId, out var display) &&
        !(display.IsHdrActive && display.ActiveProtocol == BrightnessProtocol.SoftwareGamma) &&
        (int)Math.Round(Offset) != _lastOffset;

    [RelayCommand(CanExecute = nameof(CanApplyOffset))]
    private async Task ApplyOffsetAsync()
    {
        if (SelectedDisplay == null || !_coordinator.Profiles.TryGetValue(SelectedDisplay.DisplayId, out var profile))
            return;
        await RunAsync(() => _coordinator.SetManualBrightnessAsync(profile.DisplayId,
            profile.HardwareDefaultBrightness + (int)Math.Round(Offset)));
    }

    [RelayCommand]
    private async Task SelectModeAsync(string mode)
    {
        var requested = mode == "Solar" ? AdaptationMode.SolarSchedule : AdaptationMode.Manual;
        if (SelectedDisplay is not { } selected || !CanSetMode || (requested == AdaptationMode.SolarSchedule && !CanUseAuto)) return;
        if (IsSolarMode != (requested == AdaptationMode.SolarSchedule))
            await RunAsync(() => _coordinator.SetDisplayModeAsync(selected.DisplayId, requested));
    }

    [RelayCommand]
    private Task RefreshAsync() => RunAsync(() => _coordinator.RefreshDisplaysAsync(applyDefaults: false));

    [RelayCommand]
    private async Task SaveScheduleAsync()
    {
        int transitionMinutes = SolarScheduleEngine.SunriseWindowMinutes + SolarScheduleEngine.SunsetWindowMinutes;
        if (Sunset - Sunrise < TimeSpan.FromMinutes(transitionMinutes))
        {
            ScheduleFeedback = T($"日落时间须比日出至少晚 {transitionMinutes} 分钟。", $"Sunset must be at least {transitionMinutes} minutes after sunrise.");
            return;
        }

        await RunAsync(async () =>
        {
            await _coordinator.SetScheduleAsync(TimeOnly.FromTimeSpan(Sunrise), TimeOnly.FromTimeSpan(Sunset), _coordinator.Config.OverrideCooldownMinutes);
            ScheduleFeedback = T("日程已保存", "Schedule saved");
        });
    }

    partial void OnSunriseChanged(TimeSpan value) => ScheduleFeedback = "";
    partial void OnSunsetChanged(TimeSpan value) => ScheduleFeedback = "";

    private async Task RunAsync(Func<Task> action)
    {
        HasError = false;
        try { await action(); }
        catch (Exception ex)
        {
            ErrorMessage = T("操作未完成。", "The operation could not be completed. ") + ex.Message;
            HasError = true;
        }
        RefreshTelemetry();
    }
}
