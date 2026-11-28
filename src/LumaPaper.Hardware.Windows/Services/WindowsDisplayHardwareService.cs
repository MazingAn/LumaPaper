using System.Collections.Concurrent;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using LumaPaper.Core.Engines;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using LumaPaper.Hardware.Windows.Interop;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

public sealed record BrightnessRequest(
    string DisplayId,
    int BrightnessPercent,
    TaskCompletionSource<bool> Completion);

public sealed class WindowsDisplayHardwareService : IDisplayHardwareService
{
    private const int DebounceMs = 50;
    private const uint OutputTechnologyInternal = 0x80000000;
    private const byte VcpLuminance = 0x10;

    private readonly IColorCalibrationService _colorService;
    private readonly DisplayTopologyWatcher? _topologyWatcher;
    private volatile Dictionary<string, DisplayEntry> _displays = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _softwareBrightness = new(StringComparer.OrdinalIgnoreCase);

    private readonly Channel<BrightnessRequest> _brightnessChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;
    private bool _disposed;

    public event EventHandler? DisplayTopologyChanged;

    public WindowsDisplayHardwareService(
        IColorCalibrationService? colorService = null,
        DisplayTopologyWatcher? topologyWatcher = null)
    {
        _colorService = colorService ?? new WindowsGammaColorService();
        _topologyWatcher = topologyWatcher;

        if (_topologyWatcher is not null)
        {
            _topologyWatcher.TopologyChanged += OnTopologyWatcherChanged;
        }

        _brightnessChannel = Channel.CreateUnbounded<BrightnessRequest>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        _workerTask = Task.Run(() => ProcessBrightnessRequestsAsync(_cts.Token));
    }

    public Task<IReadOnlyList<DisplayIdentity>> EnumerateDisplaysAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run<IReadOnlyList<DisplayIdentity>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var monitors = EnumerateHMonitors();
            var configPaths = QueryActiveDisplayPaths();
            var entries = new List<DisplayEntry>(monitors.Count);

            foreach (var (hMonitor, gdiDeviceName, primary, resolution) in monitors)
            {
                cancellationToken.ThrowIfCancellationRequested();

                configPaths.TryGetValue(gdiDeviceName, out var pathMeta);
                EdidInfo? edid = pathMeta is not null
                    ? EdidParser.TryReadForDevicePath(pathMeta.MonitorDevicePath)
                    : null;

                bool isInternal = pathMeta?.OutputTechnology is OutputTechnologyInternal or 6 or 11 or 13;
                bool ddcSupported = GetDdcBrightness(hMonitor).HasValue;
                var wmiPanel = isInternal ? FindWmiPanel(pathMeta?.MonitorDevicePath) : null;
                bool isHdrActive = _colorService.IsHdrActive(gdiDeviceName);

                string mfg = edid?.ManufacturerCode ?? "UNK";
                string prod = edid?.ProductCode ?? "0000";
                string serialHash = edid?.SerialNumberHash ?? string.Empty;
                string model = edid is not null && edid.ModelName != "Generic Monitor" ? edid.ModelName
                    : !string.IsNullOrWhiteSpace(pathMeta?.FriendlyName) ? pathMeta.FriendlyName : gdiDeviceName;

                string devicePath = string.IsNullOrWhiteSpace(pathMeta?.MonitorDevicePath)
                    ? gdiDeviceName : pathMeta.MonitorDevicePath;
                string portHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(devicePath.ToUpperInvariant())))[..16];
                string displayId = !string.IsNullOrEmpty(serialHash)
                    ? $"{mfg}-{prod}-{serialHash}"
                    : $"{mfg}-{prod}-port-{portHash}";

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
                    DdcSupported = ddcSupported,
                    WmiSupported = wmiPanel is not null
                };

                entries.Add(new DisplayEntry(hMonitor, identity, portHash, wmiPanel));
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

            if (!_displays.TryGetValue(displayId, out var entry))
            {
                return null;
            }

            if (entry.Identity.DdcSupported)
            {
                return GetDdcBrightness(entry.HMonitor);
            }

            if (entry.Wmi is not null)
            {
                return GetWmiBrightness(entry.Wmi);
            }

            return _softwareBrightness.TryGetValue(displayId, out int sw) ? sw : null;
        }, cancellationToken);
    }

    public Task<bool> SetBrightnessAsync(string displayId, int brightnessPercent, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int clamped = Math.Clamp(brightnessPercent, 0, 100);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (cancellationToken.CanBeCanceled)
        {
            cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        }

        if (!_brightnessChannel.Writer.TryWrite(new BrightnessRequest(displayId, clamped, tcs)))
        {
            tcs.TrySetResult(false);
        }

        return tcs.Task;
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

        _brightnessChannel.Writer.TryComplete();
        _cts.Cancel();

        try
        {
            _workerTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Ignore shutdown exceptions
        }

        _cts.Dispose();
        _displays = new(StringComparer.OrdinalIgnoreCase);
    }

    private void OnTopologyWatcherChanged(object? sender, EventArgs e)
    {
        DisplayTopologyChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ProcessBrightnessRequestsAsync(CancellationToken ct)
    {
        var pending = new Dictionary<string, List<BrightnessRequest>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            while (await _brightnessChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_brightnessChannel.Reader.TryRead(out var req))
                {
                    if (!pending.TryGetValue(req.DisplayId, out var list))
                    {
                        list = [];
                        pending[req.DisplayId] = list;
                    }
                    list.Add(req);
                }

                // 50ms debounce window to coalesce rapid slider / hotkey updates
                await Task.Delay(DebounceMs, ct).ConfigureAwait(false);

                while (_brightnessChannel.Reader.TryRead(out var req))
                {
                    if (!pending.TryGetValue(req.DisplayId, out var list))
                    {
                        list = [];
                        pending[req.DisplayId] = list;
                    }
                    list.Add(req);
                }

                foreach (var (displayId, requests) in pending)
                {
                    if (requests.Count == 0)
                    {
                        continue;
                    }

                    BrightnessRequest latest = requests[^1];
                    bool success = ApplyBrightnessCore(displayId, latest.BrightnessPercent);

                    foreach (var r in requests)
                    {
                        r.Completion.TrySetResult(success);
                    }
                }

                pending.Clear();
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var list in pending.Values)
            {
                foreach (var r in list)
                {
                    r.Completion.TrySetCanceled();
                }
            }
        }
    }

    private bool ApplyBrightnessCore(string displayId, int brightnessPercent)
    {
        if (!_displays.TryGetValue(displayId, out var entry))
        {
            return false;
        }

        if (entry.Identity.DdcSupported)
        {
            return SetDdcBrightness(entry.HMonitor, brightnessPercent);
        }

        if (entry.Wmi is not null)
        {
            return SetWmiBrightness(entry.Wmi, brightnessPercent);
        }

        if (_colorService.IsHdrActive(entry.Identity.GdiDeviceName)) return false;
        var ramp = PaperWhiteMapper.BuildSoftwareBrightnessRamp(brightnessPercent);
        bool applied = _colorService.ApplyGammaRamp(entry.Identity.GdiDeviceName, ramp);
        if (applied) _softwareBrightness[displayId] = brightnessPercent;
        return applied;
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

        uint flags = WinConstants.QDC_ONLY_ACTIVE_PATHS;
        if (User32Interop.GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount) != 0)
        {
            return map;
        }

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        if (User32Interop.QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
        {
            return map;
        }

        for (int i = 0; i < pathCount; i++)
        {
            var sourceName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = WinConstants.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                    adapterId = paths[i].sourceInfo.adapterId,
                    id = paths[i].sourceInfo.id
                }
            };

            if (User32Interop.DisplayConfigGetDeviceInfo(ref sourceName) != 0)
            {
                continue;
            }

            string gdiName = new string(sourceName.viewGdiDeviceName).TrimEnd('\0');

            var targetName = new DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = WinConstants.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                    adapterId = paths[i].targetInfo.adapterId,
                    id = paths[i].targetInfo.id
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
            uint sourceIndex = paths[i].sourceInfo.modeInfoIdx;
            if (sourceIndex < modeCount && modes[sourceIndex].infoType == 1)
            {
                // DISPLAYCONFIG_SOURCE_MODE starts with pixel width and height. Unlike the
                // HMONITOR rectangle these values are independent of the caller's DPI context.
                var sourceMode = modes[sourceIndex];
                var dimensions = new ReadOnlySpan<uint>(sourceMode.modeInfoUnion, 2);
                if (dimensions[0] > 0 && dimensions[1] > 0)
                    resolution = $"{dimensions[0]} × {dimensions[1]}";
            }

            map[gdiName] = new DisplayPathMetadata(
                paths[i].targetInfo.outputTechnology,
                friendlyName,
                devicePath,
                resolution);
        }

        return map;
    }

    private static T WithPhysicalMonitors<T>(nint hMonitor, T unavailable, Func<PHYSICAL_MONITOR[], T> operation)
    {
        if (!Dxva2Interop.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
            return unavailable;

        var monitors = new PHYSICAL_MONITOR[count];
        if (!Dxva2Interop.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, monitors))
            return unavailable;

        try { return operation(monitors); }
        finally { Dxva2Interop.DestroyPhysicalMonitors(count, monitors); }
    }

    private static int? GetDdcBrightness(nint hMonitor) =>
        WithPhysicalMonitors<int?>(hMonitor, null, monitors =>
        {
            int? first = null;
            foreach (var monitor in monitors)
            {
                nint handle = monitor.hPhysicalMonitor;
                // Some monitors reject the capabilities string yet answer luminance reads.
                if (!TryHighLevelRange(handle, out var range) && !TryVcpRange(handle, out range))
                    return null;
                first ??= (int)Math.Round((range.Current - range.Min) * 100.0 / (range.Max - range.Min));
            }
            return first;
        });

    private static bool SetDdcBrightness(nint hMonitor, int percent) =>
        WithPhysicalMonitors(hMonitor, false, monitors =>
        {
            bool allApplied = true;
            foreach (var monitor in monitors)
            {
                nint handle = monitor.hPhysicalMonitor;
                if (TryHighLevelRange(handle, out var range))
                {
                    uint level = range.FromPercent(percent);
                    if (range.Current == level || (Dxva2Interop.SetMonitorBrightness(handle, level) &&
                        ConfirmDdcWrite(handle, level, useVcp: false)))
                        continue;
                }
                if (!TryVcpRange(handle, out range))
                {
                    allApplied = false;
                    continue;
                }
                uint vcpLevel = range.FromPercent(percent);
                if (range.Current != vcpLevel && (!Dxva2Interop.SetVCPFeature(handle, VcpLuminance, vcpLevel) ||
                    !ConfirmDdcWrite(handle, vcpLevel, useVcp: true)))
                    allApplied = false;
            }
            return allApplied;
        });

    private static bool ConfirmDdcWrite(nint handle, uint expected, bool useVcp)
    {
        // Runs on the hardware worker. Some OSD modes acknowledge writes but keep the old backlight.
        for (int retry = 0; retry < 2; retry++)
        {
            Thread.Sleep(retry == 0 ? 50 : 100);
            bool read = useVcp ? TryVcpRange(handle, out var range) : TryHighLevelRange(handle, out range);
            if (read && range.Current == expected) return true;
        }
        return false;
    }

    private readonly record struct BrightnessRange(uint Min, uint Current, uint Max)
    {
        public bool IsValid => Max > Min && Current >= Min && Current <= Max;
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
            using var reader = new ManagementObjectSearcher(@"root\wmi",
                "SELECT InstanceName, CurrentBrightness, Level FROM WmiMonitorBrightness WHERE Active = TRUE");
            using var results = reader.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    if (obj["InstanceName"] is not string name || obj["CurrentBrightness"] is not byte brightness || brightness > 100)
                        continue;
                    int suffix = name.LastIndexOf('_');
                    string instance = suffix >= 0 && int.TryParse(name.AsSpan(suffix + 1), out _) ? name[..suffix] : name;
                    if (!instance.Equals(target, StringComparison.OrdinalIgnoreCase)) continue;

                    using var methods = WmiInstanceQuery("SELECT InstanceName FROM WmiMonitorBrightnessMethods", name);
                    using var matches = methods.Get();
                    if (matches.Count > 0) return new WmiPanel(name, obj["Level"] as byte[] ?? []);
                }
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        return null;
    }

    private static ManagementObjectSearcher WmiInstanceQuery(string select, string instanceName)
    {
        string escaped = instanceName.Replace("\\", "\\\\").Replace("'", "\\'");
        return new ManagementObjectSearcher(@"root\wmi", $"{select} WHERE Active = TRUE AND InstanceName = '{escaped}'");
    }

    private static int? GetWmiBrightness(WmiPanel panel)
    {
        try
        {
            using var reader = WmiInstanceQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness", panel.InstanceName);
            using var results = reader.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj) return obj["CurrentBrightness"] is byte brightness && brightness <= 100 ? brightness : null;
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        return null;
    }

    private static bool SetWmiBrightness(WmiPanel panel, int percent)
    {
        try
        {
            using var methods = WmiInstanceQuery("SELECT * FROM WmiMonitorBrightnessMethods", panel.InstanceName);
            using var results = methods.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                using (var input = obj.GetMethodParameters("WmiSetBrightness"))
                {
                    byte target = (byte)Math.Clamp(percent, 0, 100);
                    if (panel.Levels.Length > 0) target = panel.Levels.MinBy(value => Math.Abs(value - target));
                    input["Timeout"] = 0u;
                    input["Brightness"] = target;
                    using var output = obj.InvokeMethod("WmiSetBrightness", input, null);
                    return output?["ReturnValue"] is uint code && code == 0;
                }
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        return false;
    }

    private static string FormatConnectionType(uint outputTechnology) => outputTechnology switch
    {
        0 => "VGA",
        4 => "DVI",
        5 => "HDMI",
        10 => "DisplayPort",
        11 => "DisplayPort (Embedded)",
        0x80000000 => "Internal (eDP/LVDS)",
        _ => "Unknown"
    };

    private sealed record DisplayEntry(nint HMonitor, DisplayIdentity Identity, string PortHash, WmiPanel? Wmi);
    private sealed record WmiPanel(string InstanceName, byte[] Levels);
    private sealed record DisplayPathMetadata(uint OutputTechnology, string FriendlyName, string MonitorDevicePath, string? PixelResolution);
}
