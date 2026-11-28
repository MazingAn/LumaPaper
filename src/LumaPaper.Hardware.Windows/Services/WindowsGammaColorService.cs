using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

public sealed class WindowsGammaColorService : IColorCalibrationService
{
    private readonly ConcurrentDictionary<string, GammaRamp> _nativeSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GammaRamp> _applied = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public unsafe bool IsHdrActive(string gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName))
        {
            return false;
        }

        uint flags = WinConstants.QDC_ONLY_ACTIVE_PATHS;
        if (User32Interop.GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount) != 0)
        {
            return false;
        }

        var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
        var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

        if (User32Interop.QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
        {
            return false;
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

            string viewName = new string(sourceName.viewGdiDeviceName).TrimEnd('\0');
            if (!string.Equals(viewName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var advColor = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = WinConstants.DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>(),
                    adapterId = paths[i].targetInfo.adapterId,
                    id = paths[i].targetInfo.id
                }
            };

            if (User32Interop.DisplayConfigGetDeviceInfo(ref advColor) == 0)
            {
                return advColor.AdvancedColorEnabled;
            }
        }

        return false;
    }

    public GammaRamp? GetNativeSnapshot(string gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName))
        {
            return null;
        }

        if (_nativeSnapshots.TryGetValue(gdiDeviceName, out var existing))
        {
            return existing;
        }

        var captured = CaptureGammaRampFromDc(gdiDeviceName);
        if (captured is not null)
        {
            _nativeSnapshots.TryAdd(gdiDeviceName, captured);
        }

        return captured;
    }

    public bool ApplyGammaRamp(string gdiDeviceName, GammaRamp ramp)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(gdiDeviceName))
        {
            return false;
        }

        // Capture native snapshot before first modification
        if (GetNativeSnapshot(gdiDeviceName) is null || !SetGammaRampToDc(gdiDeviceName, ramp))
            return false;
        // Some drivers return success but silently reject the table. Allow 8-bit DAC rounding.
        if (!Matches(CaptureGammaRampFromDc(gdiDeviceName), ramp)) return false;
        _applied[gdiDeviceName] = ramp;
        return true;
    }

    public bool ResetToNative(string gdiDeviceName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(gdiDeviceName))
        {
            return false;
        }

        if (!_applied.ContainsKey(gdiDeviceName)) return true;
        if (!_nativeSnapshots.TryGetValue(gdiDeviceName, out var original) ||
            !SetGammaRampToDc(gdiDeviceName, original) || !Matches(CaptureGammaRampFromDc(gdiDeviceName), original))
            return false;
        _applied.Remove(gdiDeviceName);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var (device, lastRamp) in _applied.ToArray())
        {
            if (!IsHdrActive(device) && Matches(CaptureGammaRampFromDc(device), lastRamp))
                ResetToNative(device);
        }
        _disposed = true;
        _nativeSnapshots.Clear();
    }

    private static unsafe GammaRamp? CaptureGammaRampFromDc(string gdiDeviceName)
    {
        nint hdc = Gdi32Interop.CreateDC("DISPLAY", gdiDeviceName, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var nativeRamp = new NATIVE_GAMMA_RAMP();
            if (!Gdi32Interop.GetDeviceGammaRamp(hdc, ref nativeRamp))
            {
                return null;
            }

            var ramp = new GammaRamp();
            for (int i = 0; i < GammaRamp.EntryCount; i++)
            {
                ramp.Red[i] = nativeRamp.Red[i];
                ramp.Green[i] = nativeRamp.Green[i];
                ramp.Blue[i] = nativeRamp.Blue[i];
            }

            return ramp;
        }
        finally
        {
            Gdi32Interop.DeleteDC(hdc);
        }
    }

    private static unsafe bool SetGammaRampToDc(string gdiDeviceName, GammaRamp ramp)
    {
        nint hdc = Gdi32Interop.CreateDC("DISPLAY", gdiDeviceName, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var nativeRamp = new NATIVE_GAMMA_RAMP();
            for (int i = 0; i < GammaRamp.EntryCount; i++)
            {
                nativeRamp.Red[i] = ramp.Red[i];
                nativeRamp.Green[i] = ramp.Green[i];
                nativeRamp.Blue[i] = ramp.Blue[i];
            }

            return Gdi32Interop.SetDeviceGammaRamp(hdc, ref nativeRamp);
        }
        finally
        {
            Gdi32Interop.DeleteDC(hdc);
        }
    }

    private static bool Matches(GammaRamp? actual, GammaRamp expected)
    {
        if (actual is null) return false;
        for (int i = 0; i < GammaRamp.EntryCount; i++)
        {
            if (Math.Abs(actual.Red[i] - expected.Red[i]) > 257 ||
                Math.Abs(actual.Green[i] - expected.Green[i]) > 257 ||
                Math.Abs(actual.Blue[i] - expected.Blue[i]) > 257)
                return false;
        }
        return true;
    }
}
