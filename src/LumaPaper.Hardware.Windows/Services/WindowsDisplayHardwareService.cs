using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using LumaPaper.Hardware.Windows.Interop;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

public sealed class WindowsDisplayHardwareService : IDisplayHardwareService
{
    private const uint OutputTechnologyInternal = 0x80000000;
    private const byte VcpLuminance = 0x10;

    private readonly IColorCalibrationService _colorService;
    private readonly bool _ownsColorService;
    private readonly DisplayTopologyWatcher? _topologyWatcher;
    private volatile Dictionary<string, DisplayEntry> _displays = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _preferredVcp = new(StringComparer.OrdinalIgnoreCase);

    private readonly BrightnessWriter _writer;
    private bool _disposed;

    public event EventHandler? DisplayTopologyChanged;

    public WindowsDisplayHardwareService(
        IColorCalibrationService? colorService = null,
        DisplayTopologyWatcher? topologyWatcher = null)
    {
        _ownsColorService = colorService is null;
        _colorService = colorService ?? new WindowsGammaColorService();
        _topologyWatcher = topologyWatcher;

        if (_topologyWatcher is not null)
        {
            _topologyWatcher.TopologyChanged += OnTopologyWatcherChanged;
        }

        _writer = new BrightnessWriter(ApplyBrightnessCore);
    }

    public Task<IReadOnlyList<DisplayIdentity>> EnumerateDisplaysAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run<IReadOnlyList<DisplayIdentity>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var monitors = EnumerateHMonitors();
            var configPaths = QueryActiveDisplayPaths();
            var previousEntries = _displays.Values;
            var entries = new List<DisplayEntry>(monitors.Count);

            foreach (var (hMonitor, gdiDeviceName, primary, resolution) in monitors)
            {
                cancellationToken.ThrowIfCancellationRequested();

                configPaths.TryGetValue(gdiDeviceName, out var pathMeta);
                EdidInfo? edid = pathMeta is not null
                    ? EdidParser.TryReadForDevicePath(pathMeta.MonitorDevicePath)
                    : null;

                bool isInternal = pathMeta?.OutputTechnology is OutputTechnologyInternal or 6 or 11 or 13;
                bool sharedSource = pathMeta?.SharedSource == true;
                string? targetPath = pathMeta?.MonitorDevicePath;
                bool suspended = sharedSource || string.IsNullOrWhiteSpace(targetPath);
                bool isHdrActive = _colorService.IsHdrActive(gdiDeviceName);

                string mfg = edid?.ManufacturerCode ?? "UNK";
                string prod = edid?.ProductCode ?? "0000";
                string serialHash = edid?.SerialNumberHash ?? string.Empty;
                string model = edid is not null && edid.ModelName != "Generic Monitor" ? edid.ModelName
                    : !string.IsNullOrWhiteSpace(pathMeta?.FriendlyName) ? pathMeta.FriendlyName : gdiDeviceName;

                string devicePath = string.IsNullOrWhiteSpace(targetPath) ? gdiDeviceName : targetPath;
                string portHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(devicePath.ToUpperInvariant())))[..16];
                string displayId = !string.IsNullOrEmpty(serialHash)
                    ? $"{mfg}-{prod}-{serialHash}"
                    : $"{mfg}-{prod}-port-{portHash}";

                var previous = suspended ? null : previousEntries.FirstOrDefault(e =>
                    SamePanel(e.DevicePath, e.Identity, targetPath!, mfg, prod, serialHash));
                bool ddcSupported = !suspended &&
                    (GetDdcBrightness(hMonitor, _preferredVcp.GetValueOrDefault(previous?.Identity.DisplayId ?? displayId)).HasValue ||
                     previous?.Identity.DdcSupported == true);
                var wmiPanel = isInternal && !suspended ? FindWmiPanel(targetPath) ?? previous?.Wmi : null;

                var identity = new DisplayIdentity
                {
                    DisplayId = displayId,
                    GdiDeviceName = gdiDeviceName,
                    EdidModel = model,
                    ManufacturerCode = mfg,
                    ProductCode = prod,
                    SerialNumberHash = serialHash,
                    IsLaptop = isInternal,
                    IsHdrCapable = edid?.IsHdrCapable ?? false,
                    IsHdrActive = isHdrActive,
                    Resolution = pathMeta?.PixelResolution ?? resolution,
                    IsPrimary = primary,
                    NativeGamma = edid?.NativeGamma,
                    MaxLuminanceNits = edid?.MaxLuminanceNits ?? 0,
                    MaxHorizontalCm = edid?.MaxHorizontalCm ?? 0,
                    MaxVerticalCm = edid?.MaxVerticalCm ?? 0,
                    ConnectionType = FormatConnectionType(pathMeta?.OutputTechnology ?? uint.MaxValue),
                    IsControlSuspended = suspended,
                    RequiresExplicitControl = !suspended && edid is null,
                    DdcSupported = ddcSupported,
                    WmiSupported = wmiPanel is not null
                };

                entries.Add(new DisplayEntry(hMonitor, identity, portHash, targetPath, wmiPanel));
            }

            var newMap = new Dictionary<string, DisplayEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in entries.GroupBy(e => e.Identity.DisplayId, StringComparer.OrdinalIgnoreCase))
            {
                bool duplicateSerial = group.Count() > 1;
                foreach (var entry in group)
                {
                    string id = duplicateSerial ? $"{group.Key}-{entry.PortHash}" : group.Key;
                    newMap.Add(id, entry with { Identity = entry.Identity with { DisplayId = id } });
                }
            }

            _displays = newMap;
            return newMap.Values.Select(e => e.Identity).ToArray();
        }, cancellationToken);
    }

    public Task<int?> GetBrightnessAsync(string displayId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run<int?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_displays.TryGetValue(displayId, out var entry) || !IsCurrentTarget(entry))
            {
                return null;
            }

            if (entry.Identity.DdcSupported)
            {
                return GetDdcBrightness(entry.HMonitor, _preferredVcp.GetValueOrDefault(displayId));
            }

            if (entry.Wmi is not null)
            {
                return GetWmiBrightness(entry.Wmi);
            }

            // A GDI table or a previous software request is not a hardware backlight reading.
            return null;
        }, cancellationToken);
    }

    public Task<bool> SetBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return _writer.Enqueue(displayId, brightnessPercent, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_topologyWatcher is not null)
        {
            _topologyWatcher.TopologyChanged -= OnTopologyWatcherChanged;
        }

        _writer.Dispose();
        if (_ownsColorService) _colorService.Dispose();
        _displays = new(StringComparer.OrdinalIgnoreCase);
    }

    private void OnTopologyWatcherChanged(object? sender, EventArgs e)
    {
        if (_colorService is WindowsGammaColorService windowsColor) windowsColor.RefreshDimmingTargets();
        DisplayTopologyChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool ApplyBrightnessCore(string displayId, int brightnessPercent)
    {
        if (!_displays.TryGetValue(displayId, out var entry) || !IsCurrentTarget(entry))
        {
            return false;
        }

        if (entry.Identity.DdcSupported)
        {
            return SetDdcBrightness(entry.HMonitor, brightnessPercent, _preferredVcp.GetValueOrDefault(displayId),
                vcp => _preferredVcp[displayId] = vcp);
        }

        if (entry.Wmi is not null)
        {
            return SetWmiBrightness(entry.Wmi, brightnessPercent);
        }

        if (_colorService.IsHdrActive(entry.Identity.GdiDeviceName)) return false;
        var ramp = PaperWhiteMapper.BuildSoftwareBrightnessRamp(brightnessPercent);
        return _colorService.ApplyDimmingRamp(entry.Identity.GdiDeviceName, ramp);
    }

    internal static bool SamePanel(string? previousPath, DisplayIdentity previous, string currentPath,
        string manufacturer, string product, string serial) =>
        !previous.IsControlSuspended && !string.IsNullOrWhiteSpace(currentPath) &&
        string.Equals(previousPath, currentPath, StringComparison.OrdinalIgnoreCase) &&
        previous.ManufacturerCode == manufacturer && previous.ProductCode == product && previous.SerialNumberHash == serial;

    public bool IsCurrentTarget(DisplayIdentity display) =>
        !_disposed && _displays.TryGetValue(display.DisplayId, out var entry) &&
        string.Equals(entry.Identity.GdiDeviceName, display.GdiDeviceName, StringComparison.OrdinalIgnoreCase) &&
        IsCurrentTarget(entry);

    private static bool IsCurrentTarget(DisplayEntry entry)
    {
        if (entry.Identity.IsControlSuspended || string.IsNullOrWhiteSpace(entry.DevicePath)) return false;
        var info = new MONITORINFOEX { cbSize = (uint)Marshal.SizeOf<MONITORINFOEX>() };
        if (!User32Interop.GetMonitorInfo(entry.HMonitor, ref info) ||
            !string.Equals(info.szDevice, entry.Identity.GdiDeviceName, StringComparison.OrdinalIgnoreCase) ||
            !QueryActiveDisplayPaths().TryGetValue(info.szDevice, out var path) || path.SharedSource ||
            !string.Equals(path.MonitorDevicePath, entry.DevicePath, StringComparison.OrdinalIgnoreCase)) return false;
        // DISPLAYn and an HMONITOR can both be reused before the debounced topology event arrives.
        var edid = EdidParser.TryReadForDevicePath(path.MonitorDevicePath);
        return SamePanel(entry.DevicePath, entry.Identity, path.MonitorDevicePath,
            edid?.ManufacturerCode ?? "UNK", edid?.ProductCode ?? "0000", edid?.SerialNumberHash ?? string.Empty);
    }

    private static List<(nint HMonitor, string GdiDeviceName, bool Primary, string Resolution)> EnumerateHMonitors()
    {
        var list = new List<(nint, string, bool, string)>();

        User32Interop.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (nint hMonitor, nint _, ref RECT _, nint _) =>
            {
                var mi = new MONITORINFOEX { cbSize = (uint)Marshal.SizeOf<MONITORINFOEX>() };
                if (User32Interop.GetMonitorInfo(hMonitor, ref mi))
                {
                    list.Add((hMonitor, mi.szDevice, (mi.dwFlags & 1) != 0,
                        $"{mi.rcMonitor.Right - mi.rcMonitor.Left} × {mi.rcMonitor.Bottom - mi.rcMonitor.Top}"));
                }
                return true;
            },
            IntPtr.Zero);

        return list;
    }

    private static unsafe Dictionary<string, DisplayPathMetadata> QueryActiveDisplayPaths()
    {
        var map = new Dictionary<string, DisplayPathMetadata>(StringComparer.OrdinalIgnoreCase);

        if (!DisplayConfiguration.TryRead(out var paths, out var modes)) return map;

        foreach (var path in paths)
        {
            string? gdiName = DisplayConfiguration.SourceName(path);
            if (string.IsNullOrWhiteSpace(gdiName)) continue;

            var targetName = new DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = WinConstants.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                    adapterId = path.targetInfo.adapterId,
                    id = path.targetInfo.id
                }
            };

            string friendlyName = string.Empty;
            string devicePath = string.Empty;

            if (User32Interop.DisplayConfigGetDeviceInfo(ref targetName) == 0)
            {
                friendlyName = new string(targetName.monitorFriendlyDeviceName).TrimEnd('\0');
                devicePath = new string(targetName.monitorDevicePath).TrimEnd('\0');
            }

            string? resolution = null;
            uint sourceIndex = path.sourceInfo.modeInfoIdx;
            if (sourceIndex < modes.Length && modes[sourceIndex].infoType == 1)
            {
                // DISPLAYCONFIG_SOURCE_MODE starts with pixel width and height. Unlike the
                // HMONITOR rectangle these values are independent of the caller's DPI context.
                var sourceMode = modes[sourceIndex];
                var dimensions = new ReadOnlySpan<uint>(sourceMode.modeInfoUnion, 2);
                if (dimensions[0] > 0 && dimensions[1] > 0)
                    resolution = $"{dimensions[0]} × {dimensions[1]}";
            }

            map[gdiName] = new DisplayPathMetadata(
                path.targetInfo.outputTechnology,
                friendlyName,
                devicePath,
                resolution, map.ContainsKey(gdiName));
        }

        return map;
    }

    private static T WithPhysicalMonitors<T>(nint hMonitor, T unavailable, Func<nint, T> operation)
    {
        if (!Dxva2Interop.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count != 1)
            return unavailable;

        var monitors = new PHYSICAL_MONITOR[count];
        if (!Dxva2Interop.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, monitors))
            return unavailable;

        // A single HMONITOR cannot address one member of a mirrored physical group.
        try { return operation(monitors[0].hPhysicalMonitor); }
        finally { Dxva2Interop.DestroyPhysicalMonitors(count, monitors); }
    }

    private static int? GetDdcBrightness(nint hMonitor, bool preferVcp = false) =>
        WithPhysicalMonitors<int?>(hMonitor, null, handle => ReadDdcBrightness(preferVcp, vcp => ReadRange(handle, vcp)));

    internal static int? ReadDdcBrightness(bool preferVcp, Func<bool, BrightnessRange?> read) =>
        (read(preferVcp) ?? read(!preferVcp))?.Percent;

    private static bool SetDdcBrightness(nint hMonitor, int percent, bool preferVcp, Action<bool> verified) =>
        WithPhysicalMonitors(hMonitor, false, handle => WriteDdcBrightness(percent,
            useVcp => ReadRange(handle, useVcp),
            (useVcp, target) => useVcp ? Dxva2Interop.SetVCPFeature(handle, VcpLuminance, target) :
                                          Dxva2Interop.SetMonitorBrightness(handle, target), preferVcp, verified));

    internal static bool WriteDdcBrightness(int percent, Func<bool, BrightnessRange?> read, Func<bool, uint, bool> write,
        bool preferVcp = false, Action<bool>? verified = null)
    {
        bool TryWrite(bool useVcp)
        {
            if (read(useVcp) is not { } range) return false;
            uint target = range.FromPercent(percent);
            return range.Current == target ||
                   (write(useVcp, target) && ConfirmBrightness(() => read(useVcp)?.Current == target));
        }
        bool channel = preferVcp;
        if (!TryWrite(channel))
        {
            channel = !channel;
            if (!TryWrite(channel)) return false;
        }
        // Read future samples through the same channel that verified the change.
        verified?.Invoke(channel);
        return true;
    }

    private static BrightnessRange? ReadRange(nint handle, bool useVcp)
    {
        bool valid = useVcp ? TryVcpRange(handle, out var range) : TryHighLevelRange(handle, out range);
        return valid ? range : null;
    }

    internal static bool ConfirmBrightness(Func<bool> readTarget)
    {
        // Drivers can acknowledge a command before the backlight has changed.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) Thread.Sleep(50 * attempt);
            if (readTarget()) return true;
        }
        return false;
    }

    internal readonly record struct BrightnessRange(uint Min, uint Current, uint Max)
    {
        public bool IsValid => Max > Min && Current >= Min && Current <= Max;
        public int Percent => (int)Math.Round((Current - Min) * 100.0 / (Max - Min));
        public uint FromPercent(int percent) => (uint)Math.Round(Min + (Max - Min) * (percent / 100.0));
    }

    private static bool TryHighLevelRange(nint handle, out BrightnessRange range)
    {
        bool ok = Dxva2Interop.GetMonitorBrightness(handle, out uint min, out uint current, out uint max);
        range = new(min, current, max);
        return ok && range.IsValid;
    }

    private static bool TryVcpRange(nint handle, out BrightnessRange range)
    {
        bool ok = Dxva2Interop.GetVCPFeatureAndVCPFeatureReply(handle, VcpLuminance, out uint type, out uint current, out uint max);
        range = new(0, current, max);
        return ok && type == 1 && range.IsValid; // MC_SET_PARAMETER
    }

    private static WmiPanel? FindWmiPanel(string? devicePath)
    {
        // DISPLAY#model#instance#{GUID} maps to WMI DISPLAY\model\instance_0.
        string[]? parts = devicePath?.Split('#');
        if (parts is not { Length: >= 3 }) return null;
        string target = $@"DISPLAY\{parts[1]}\{parts[2]}";
        try
        {
            using var wmi = WmiSession.Open();
            using var row = wmi.First("SELECT InstanceName, CurrentBrightness, Level FROM WmiMonitorBrightness WHERE Active = TRUE", item =>
            {
                if (item.String("InstanceName") is not string name || item.Byte("CurrentBrightness") is not <= 100) return false;
                int suffix = name.LastIndexOf('_');
                string instance = suffix >= 0 && int.TryParse(name.AsSpan(suffix + 1), out _) ? name[..suffix] : name;
                return instance.Equals(target, StringComparison.OrdinalIgnoreCase);
            });
            if (row?.String("InstanceName") is not string id) return null;
            using var methods = wmi.First(InstanceQuery("WmiMonitorBrightnessMethods", id));
            return methods?.String("__RELPATH") is string ? new WmiPanel(id, row.Bytes("Level")) : null;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); return null; }
    }

    private static string InstanceQuery(string className, string instanceName)
    {
        string escaped = instanceName.Replace("\\", "\\\\").Replace("'", "\\'");
        return $"SELECT * FROM {className} WHERE Active = TRUE AND InstanceName = '{escaped}'";
    }

    private static int? GetWmiBrightness(WmiPanel panel)
    {
        try
        {
            using var wmi = WmiSession.Open();
            return ReadWmiBrightness(wmi, panel);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); return null; }
    }

    private static int? ReadWmiBrightness(WmiSession wmi, WmiPanel panel)
    {
        using var row = wmi.First(InstanceQuery("WmiMonitorBrightness", panel.InstanceName));
        return row?.Byte("CurrentBrightness") is byte brightness && brightness <= 100 ? brightness : null;
    }

    private static bool SetWmiBrightness(WmiPanel panel, int percent)
    {
        try
        {
            using var wmi = WmiSession.Open();
            using var methods = wmi.First(InstanceQuery("WmiMonitorBrightnessMethods", panel.InstanceName));
            if (methods?.String("__RELPATH") is not string path) return false;
            byte target = (byte)Math.Clamp(percent, 0, 100);
            if (panel.Levels.Length > 0) target = panel.Levels.MinBy(value => Math.Abs(value - target));
            if (ReadWmiBrightness(wmi, panel) == target) return true;
            using var output = wmi.Invoke("WmiMonitorBrightnessMethods", path, "WmiSetBrightness", input =>
            {
                input.PutUint32("Timeout", 0);
                input.PutByte("Brightness", target);
            });
            return (output?.MethodSucceeded() ?? true) && ConfirmBrightness(() => ReadWmiBrightness(wmi, panel) == target);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); return false; }
    }

    private static string FormatConnectionType(uint outputTechnology) => outputTechnology switch
    {
        0 => "VGA",
        4 => "DVI",
        5 => "HDMI",
        6 => "LVDS",
        10 => "DisplayPort",
        11 => "DisplayPort (Embedded)",
        12 => "UDI",
        13 => "UDI (Embedded)",
        15 => "Miracast",
        16 => "Indirect (Wired)",
        17 => "Indirect (Virtual)",
        18 => "DisplayPort (USB Tunnel)",
        0x80000000 => "Internal (eDP/LVDS)",
        _ => "Unknown"
    };

    private sealed record DisplayEntry(nint HMonitor, DisplayIdentity Identity, string PortHash, string? DevicePath, WmiPanel? Wmi);
    private sealed record WmiPanel(string InstanceName, byte[] Levels);
    private sealed record DisplayPathMetadata(uint OutputTechnology, string FriendlyName, string MonitorDevicePath, string? PixelResolution, bool SharedSource);
}
