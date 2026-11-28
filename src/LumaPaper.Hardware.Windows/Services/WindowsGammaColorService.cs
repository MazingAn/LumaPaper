using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

internal sealed record GammaOutput(string? TargetPath, bool? HdrActive);

public sealed class WindowsGammaColorService : IColorCalibrationService
{
    private sealed record AppliedRamp(string TargetPath, GammaRamp Original, GammaRamp LastReadback);

    private readonly object _gate = new();
    private readonly Dictionary<string, AppliedRamp> _applied = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, GammaOutput> _getOutput;
    private readonly Func<string, GammaRamp?> _read;
    private readonly Func<string, GammaRamp, bool> _write;
    private bool _disposed;

    public WindowsGammaColorService() : this(QueryOutput, CaptureGammaRampFromDc, SetGammaRampToDc) { }

    internal WindowsGammaColorService(Func<string, GammaOutput> getOutput, Func<string, GammaRamp?> read,
        Func<string, GammaRamp, bool> write)
    {
        _getOutput = getOutput;
        _read = read;
        _write = write;
    }

    public bool IsHdrActive(string gdiDeviceName) =>
        !string.IsNullOrWhiteSpace(gdiDeviceName) && _getOutput(gdiDeviceName).HdrActive == true;

    private static unsafe GammaOutput QueryOutput(string device)
    {
        if (!DisplayConfiguration.TryRead(out var paths, out _)) return new(null, null);

        string? targetPath = null;
        bool? hdr = false;
        int targets = 0;
        foreach (var path in paths)
        {
            if (!string.Equals(DisplayConfiguration.SourceName(path), device, StringComparison.OrdinalIgnoreCase))
                continue;
            targets++;
            var target = path.targetInfo;
            var name = new DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = DisplayConfiguration.Header<DISPLAYCONFIG_TARGET_DEVICE_NAME>(2, target.adapterId, target.id)
            };
            if (User32Interop.DisplayConfigGetDeviceInfo(ref name) == 0)
                targetPath = new string(name.monitorDevicePath);

            var modern = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2
            {
                header = DisplayConfiguration.Header<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2>(15, target.adapterId, target.id)
            };
            bool? targetHdr;
            if (User32Interop.DisplayConfigGetDeviceInfo(ref modern) == 0)
                targetHdr = modern.activeColorMode == 2;
            else
            {
                var legacy = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
                {
                    header = DisplayConfiguration.Header<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>(9, target.adapterId, target.id)
                };
                targetHdr = User32Interop.DisplayConfigGetDeviceInfo(ref legacy) == 0 ? legacy.AdvancedColorEnabled : null;
            }
            hdr = hdr | targetHdr;
        }
        // A GDI ramp acts on the entire source. A cloned output cannot be calibrated independently.
        return new(targets == 1 && !string.IsNullOrWhiteSpace(targetPath) ? targetPath : null, targets > 0 ? hdr : null);
    }

    public GammaRamp? GetNativeSnapshot(string gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_applied.TryGetValue(gdiDeviceName, out var state) &&
                string.Equals(state.TargetPath, _getOutput(gdiDeviceName).TargetPath, StringComparison.OrdinalIgnoreCase))
                return Copy(state.Original);
            return _read(gdiDeviceName);
        }
    }

    public bool ApplyGammaRamp(string gdiDeviceName, GammaRamp ramp)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var output = _getOutput(gdiDeviceName);
            if (output.HdrActive != false || output.TargetPath is null) return false;
            var before = _read(gdiDeviceName);
            if (before is null) return false;

            // Rebase after an external color-management change or reuse of DISPLAYn by a new panel.
            _applied.TryGetValue(gdiDeviceName, out var previous);
            if (previous is not null && (!string.Equals(previous.TargetPath, output.TargetPath, StringComparison.OrdinalIgnoreCase) ||
                                         !Matches(before, previous.LastReadback, 0)))
            {
                _applied.Remove(gdiDeviceName);
                previous = null;
            }
            if (Matches(before, ramp, 0)) return true;

            bool accepted = _write(gdiDeviceName, ramp);
            var after = _read(gdiDeviceName);
            var original = previous?.Original ?? before;
            if (accepted && Matches(after, ramp) && !Matches(after, before, 0))
            {
                _applied[gdiDeviceName] = new(output.TargetPath, original, after!);
                return true;
            }
            if (after is not null && Matches(after, before, 0))
                return accepted && Matches(before, ramp);

            // A driver can change part of a table and still fail verification. Undo this attempt.
            if (_getOutput(gdiDeviceName) == output)
            {
                _write(gdiDeviceName, before);
                var restored = _read(gdiDeviceName);
                if (restored is not null && !Matches(restored, before, 0))
                    _applied[gdiDeviceName] = new(output.TargetPath, original, restored);
            }
            return false;
        }
    }

    public bool ResetToNative(string gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_applied.TryGetValue(gdiDeviceName, out var state)) return true;

            var output = _getOutput(gdiDeviceName);
            if (output.TargetPath is null || output.HdrActive != false) return false;
            if (string.Equals(output.TargetPath, state.TargetPath, StringComparison.OrdinalIgnoreCase))
            {
                var current = _read(gdiDeviceName);
                if (current is null) return false;
                if (Matches(current, state.LastReadback, 0))
                {
                    _write(gdiDeviceName, state.Original);
                    var restored = _read(gdiDeviceName);
                    if (!Matches(restored, state.Original, 0))
                    {
                        if (restored is not null) _applied[gdiDeviceName] = state with { LastReadback = restored };
                        return false;
                    }
                }
            }
            // Another display or color manager owns this source now.
            _applied.Remove(gdiDeviceName);
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var device in _applied.Keys.ToArray()) ResetToNative(device);
            _disposed = true;
        }
    }

    private static GammaRamp Copy(GammaRamp source)
    {
        var result = new GammaRamp();
        source.Red.CopyTo(result.Red, 0);
        source.Green.CopyTo(result.Green, 0);
        source.Blue.CopyTo(result.Blue, 0);
        return result;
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

    private static bool Matches(GammaRamp? actual, GammaRamp expected, int tolerance = 257)
    {
        if (actual is null) return false;
        for (int i = 0; i < GammaRamp.EntryCount; i++)
        {
            if (Math.Abs(actual.Red[i] - expected.Red[i]) > tolerance ||
                Math.Abs(actual.Green[i] - expected.Green[i]) > tolerance ||
                Math.Abs(actual.Blue[i] - expected.Blue[i]) > tolerance)
                return false;
        }
        return true;
    }
}
