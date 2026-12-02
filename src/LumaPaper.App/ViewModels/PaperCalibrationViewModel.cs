using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LumaPaper.App.Localization;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LumaPaper.App.ViewModels;

public sealed record CalibrationPreset(PaperWhiteProfile? Profile, string Name, string Detail, bool IsNative = false);

public partial class PaperCalibrationViewModel : ObservableObject
{
    private readonly IAdaptationSession _coordinator;
    private readonly HashSet<string> _pendingDeletions = [];
    private readonly DispatcherQueue _queue = DispatcherQueue.GetForCurrentThread();
    private string? _displayId;
    private (double R, double G, double B) _currentWhite = (1, 1, 1);
    private int? _lastDirectKelvin;
    private bool _loadingEditor;
    private bool _tracking;

    public ObservableCollection<CalibrationPreset> Presets { get; } = [];
    [ObservableProperty] private CalibrationPreset? _selectedPreset;
    [ObservableProperty] private string _profileName = string.Empty;
    [ObservableProperty] private double _kelvin = 6500;
    [ObservableProperty] private string _currentDescription = string.Empty;
    [ObservableProperty] private string _targetDescription = string.Empty;
    [ObservableProperty] private string _monitorName = string.Empty;
    [ObservableProperty] private bool _canEdit;
    [ObservableProperty] private Visibility _hdrNoticeVisibility = Visibility.Collapsed;
    [ObservableProperty] private Visibility _deleteVisibility = Visibility.Collapsed;
    [ObservableProperty] private SolidColorBrush _previewBrush = new(Microsoft.UI.Colors.White);
    [ObservableProperty] private string _status = string.Empty;

    private bool UsesNativeWhite => SelectedPreset?.IsNative == true;
    public string KelvinLabel => UsesNativeWhite ? UiLanguage.T("原生", "Native") : $"{Kelvin:0} K";

    public PaperCalibrationViewModel(IAdaptationSession coordinator) => _coordinator = coordinator;

    public void LoadProfiles(string? displayId)
    {
        _displayId = displayId;
        _pendingDeletions.Clear();
        Status = string.Empty;
        SelectedPreset = null;
        Presets.Clear();
        foreach (var profile in _coordinator.PaperProfiles)
        {
            Presets.Add(new(profile, UiLanguage.PaperProfileName(profile), $"{profile.Kelvin} K"));
        }

        var direct = new CalibrationPreset(null, UiLanguage.T("自定义色温", "Custom temperature"), "");
        var native = new CalibrationPreset(null, UiLanguage.T("原生白点", "Native white"), UiLanguage.T("关闭", "Off"), true);
        Presets.Add(direct);
        Presets.Add(native);
        RefreshDisplayState();
        var settings = displayId is null ? null : _coordinator.Profiles.GetValueOrDefault(displayId);
        SelectedPreset = settings?.PaperWhiteEnabled != true ? native : settings.ManualWhitePointKelvin.HasValue ? direct :
            Presets.FirstOrDefault(item => item.Profile?.Id == settings.ActivePaperProfileId) ?? native;
    }

    public void RefreshLanguage()
    {
        var selected = SelectedPreset;
        var name = ProfileName;
        var kelvin = Kelvin;
        var deleted = _pendingDeletions.ToArray();
        LoadProfiles(_displayId);
        foreach (string id in deleted)
        {
            var choice = Presets.FirstOrDefault(p => p.Profile?.Id == id);
            if (choice is null) continue;
            _pendingDeletions.Add(id);
            Presets.Remove(choice);
        }
        SelectedPreset = Presets.FirstOrDefault(p => p.Profile?.Id == selected?.Profile?.Id && p.IsNative == selected?.IsNative) ?? Presets.Last();
        Kelvin = kelvin;
        ProfileName = name;
    }

    public void TrackDisplay(bool track)
    {
        if (_tracking == track) return;
        _tracking = track;
        if (track)
        {
            _coordinator.StateChanged += OnDisplayStateChanged;
            _coordinator.DisplaysUpdated += OnDisplayStateChanged;
            RefreshDisplayState();
        }
        else
        {
            _coordinator.StateChanged -= OnDisplayStateChanged;
            _coordinator.DisplaysUpdated -= OnDisplayStateChanged;
        }
    }

    private void OnDisplayStateChanged(object? sender, EventArgs args) =>
        _queue.TryEnqueue(() => { if (_tracking) RefreshDisplayState(); });

    private void RefreshDisplayState()
    {
        _currentWhite = (1, 1, 1);
        if (_displayId is null || !_coordinator.Displays.TryGetValue(_displayId, out var display) ||
            !_coordinator.Profiles.TryGetValue(_displayId, out var settings))
        {
            CanEdit = false;
            MonitorName = string.Empty;
            HdrNoticeVisibility = Visibility.Collapsed;
            CurrentDescription = "—";
            Status = UiLanguage.T("请从托盘选择已连接的显示器。", "Select a connected display in the tray.");
            RefreshPreview();
            return;
        }

        bool hdr = settings.HdrActive || display.IsHdrActive;
        bool editable = !hdr && !display.IsControlSuspended;
        if (editable && !CanEdit) Status = string.Empty;
        CanEdit = editable;
        MonitorName = display.EdidModel;
        HdrNoticeVisibility = hdr ? Visibility.Visible : Visibility.Collapsed;
        _lastDirectKelvin = settings.ManualWhitePointKelvin;
        var active = _coordinator.PaperProfiles.FirstOrDefault(item => item.Id == settings.ActivePaperProfileId);
        int? applied = _lastDirectKelvin ?? active?.Kelvin;
        if (hdr) CurrentDescription = UiLanguage.T("HDR · 系统白点", "HDR · System white");
        else if (display.IsControlSuspended)
        {
            Status = UiLanguage.T("显示器连接变化，控制已暂停。", "Controls paused while the display connection changes.");
            CurrentDescription = "—";
        }
        else if (settings.LastApplyFailed) CurrentDescription = UiLanguage.T("驱动未确认当前白点", "Current white unconfirmed");
        else if (settings.PaperWhiteEnabled && applied is int kelvin)
        {
            _currentWhite = PaperWhiteMapper.KelvinToRgbMultipliers(kelvin);
            CurrentDescription = $"{kelvin} K";
        }
        else CurrentDescription = UiLanguage.T("显示器原生白点", "Native display white");
        RefreshPreview();
    }

    partial void OnSelectedPresetChanged(CalibrationPreset? value)
    {
        if (value is null || _loadingEditor) return;
        var profile = value.Profile;
        _loadingEditor = true;
        Kelvin = Math.Clamp(profile?.Kelvin ?? (value.IsNative ? 6500 : _lastDirectKelvin ?? 6500),
            PaperWhiteMapper.MinKelvin, PaperWhiteMapper.MaxKelvin);
        ProfileName = profile is { IsBuiltIn: false } ? profile.Name : string.Empty;
        DeleteVisibility = profile is { IsBuiltIn: false } ? Visibility.Visible : Visibility.Collapsed;
        _loadingEditor = false;
        RefreshPreview();
    }

    partial void OnKelvinChanged(double value) => OnDraftEdited();
    partial void OnProfileNameChanged(string value) => OnDraftEdited();

    private void OnDraftEdited()
    {
        if (_loadingEditor) return;
        if (UsesNativeWhite)
        {
            _loadingEditor = true;
            SelectedPreset = Presets.First(p => p.Profile == null && !p.IsNative);
            _loadingEditor = false;
        }
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        if (_loadingEditor) return;
        var target = UsesNativeWhite ? (R: 1d, G: 1d, B: 1d) : PaperWhiteMapper.KelvinToRgbMultipliers((int)Math.Round(Kelvin));
        static byte PreviewChannel(double desired, double current) => (byte)Math.Round(Math.Clamp(desired / current, 0, 1) * 255);
        PreviewBrush = new SolidColorBrush(Color.FromArgb(255, PreviewChannel(target.R, _currentWhite.R),
            PreviewChannel(target.G, _currentWhite.G), PreviewChannel(target.B, _currentWhite.B)));
        TargetDescription = UsesNativeWhite ? UiLanguage.T("显示器原生白点", "Native display white") : KelvinLabel;
        OnPropertyChanged(nameof(KelvinLabel));
    }

    public void StageDeletion()
    {
        if (SelectedPreset?.Profile is not { IsBuiltIn: false } profile) return;
        if (_coordinator.Profiles.Values.Any(p => p.DisplayId != _displayId &&
            p.PaperWhiteEnabled && p.ActivePaperProfileId == profile.Id))
        {
            Status = UiLanguage.T("其他显示器正在使用这个方案。", "Another display is using this profile.");
            return;
        }

        _pendingDeletions.Add(profile.Id);
        Presets.Remove(SelectedPreset);
        var current = _displayId is not null && _coordinator.Profiles.TryGetValue(_displayId, out var p) &&
                      p.PaperWhiteEnabled ? p.ActivePaperProfileId : null;
        SelectedPreset = Presets.FirstOrDefault(item => item.Profile != null && item.Profile.Id == current) ?? Presets.Last();
        Status = UiLanguage.T($"保存时将删除「{profile.Name}」。", $"“{profile.Name}” will be deleted on save.");
    }

    public async Task<bool> SaveAsync()
    {
        var displayId = _displayId;
        if (displayId is null || !_coordinator.Displays.ContainsKey(displayId))
        {
            Status = UiLanguage.T("所选显示器已断开连接。", "The selected display is disconnected.");
            CanEdit = false;
            return false;
        }

        var selected = SelectedPreset?.Profile;
        if (!CanEdit) return false;
        bool useNative = UsesNativeWhite;
        bool direct = !useNative && selected == null && string.IsNullOrWhiteSpace(ProfileName);
        if (!useNative && !direct && NeedsCustomProfile(selected))
        {
            var custom = CreateCustomProfile(selected, displayId);
            if (custom is null) return false;
            await _coordinator.SavePaperProfileAsync(custom);
            var savedChoice = new CalibrationPreset(custom, custom.Name, $"{custom.Kelvin} K");
            var previous = Presets.FirstOrDefault(p => p.Profile?.Id == custom.Id);
            if (previous is null)
                Presets.Insert(Presets.Count - 2, savedChoice);
            else
                Presets[Presets.IndexOf(previous)] = savedChoice;
            SelectedPreset = savedChoice;
            selected = custom;
        }

        if (direct) await _coordinator.SetManualWhitePointAsync(displayId, (int)Math.Round(Kelvin));
        else await _coordinator.SetPaperWhiteAsync(displayId, !useNative, selected?.Id);
        if (!_coordinator.Displays.ContainsKey(displayId) || !_coordinator.Profiles.TryGetValue(displayId, out var settings))
        {
            Status = UiLanguage.T("所选显示器已断开连接。", "The selected display is disconnected.");
            CanEdit = false;
            return false;
        }

        foreach (var id in _pendingDeletions.ToArray())
        {
            if (!await _coordinator.DeletePaperProfileAsync(id))
            {
                LoadProfiles(displayId);
                Status = UiLanguage.T("显示设置已保存。有方案仍在使用，无法删除。", "Display settings saved. A profile is still in use and could not be deleted.");
                return false;
            }
            _pendingDeletions.Remove(id);
        }

        LoadProfiles(displayId);
        if (settings.HdrActive)
        {
            Status = UiLanguage.T("方案已保存。HDR 开启期间使用系统白点。", "Profile saved. Windows controls white while HDR is on.");
            return false;
        }
        if (settings.LastApplyFailed)
        {
            Status = UiLanguage.T("设置已保存，显示驱动未能应用更改。", "Settings saved. The display driver could not apply the change.");
            return false;
        }
        return true;
    }

    private bool NeedsCustomProfile(PaperWhiteProfile? selected) =>
        selected is null || selected.Kelvin != (int)Math.Round(Kelvin) ||
        (selected.IsBuiltIn ? !string.IsNullOrWhiteSpace(ProfileName) : ProfileName.Trim() != selected.Name);

    private PaperWhiteProfile? CreateCustomProfile(PaperWhiteProfile? source, string displayId)
    {
        bool update = source is { IsBuiltIn: false } && !_coordinator.Profiles.Values.Any(
            p => p.DisplayId != displayId && p.ActivePaperProfileId == source.Id);
        string name = ProfileName.Trim();
        bool generateName = string.IsNullOrEmpty(name) || (!update && source?.Name == name);
        if (generateName) name = KelvinLabel;

        bool Taken(string candidate) => Presets.Any(preset => preset.Profile is { } other &&
            (!update || other.Id != source?.Id) && (string.Equals(other.Name, candidate, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset.Name, candidate, StringComparison.OrdinalIgnoreCase)));
        if (generateName)
        {
            string stem = name;
            for (int i = 2; Taken(name); i++) name = $"{stem} ({i})";
        }
        else if (Taken(name))
        {
            Status = UiLanguage.T("已有同名方案，请换一个名称。", "A profile already uses this name. Choose another.");
            return null;
        }

        var profile = new PaperWhiteProfile
        {
            Name = name,
            Kelvin = (int)Math.Round(Kelvin)
        };
        if (update) profile.Id = source!.Id;
        return profile;
    }
}
