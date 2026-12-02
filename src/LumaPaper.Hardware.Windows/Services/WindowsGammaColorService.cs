using LumaPaper.Core.Interfaces;
using LumaPaper.Core.Models;
using LumaPaper.Hardware.Windows.Interop;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

internal sealed record GammaOutput(string? TargetPath, bool? HdrActive, string? PanelId = null);

public sealed class WindowsGammaColorService : IColorCalibrationService
{
    private sealed record AppliedRamp(GammaOutput Target, GammaRamp Original, GammaRamp LastReadback, GammaRamp? ConfirmedRequest);

    private sealed record DimmedOutput(GammaOutput Target, GammaRamp Requested, GammaRamp ColorReadback, byte Alpha, IDimmingLayer Window);
    private readonly Dictionary<string, DimmedOutput> _dimmed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, GammaOutput, IDimmingLayer>? _createLayer;

    private readonly object _gate = new();
    private readonly Dictionary<string, AppliedRamp> _applied = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, GammaOutput> _getOutput;
    private readonly Func<string, GammaRamp?> _read;
    private readonly Func<string, GammaRamp, bool> _write;
    private bool _disposed;

    public WindowsGammaColorService() : this(QueryOutput, CaptureGammaRampFromDc, SetGammaRampToDc,
        (device, path) => new WindowsDimmingLayer(device, () => IsSafeOutput(QueryOutput(device), path))) { }

    internal WindowsGammaColorService(Func<string, GammaOutput> getOutput, Func<string, GammaRamp?> read,
        Func<string, GammaRamp, bool> write, Func<string, GammaOutput, IDimmingLayer>? createLayer = null)
    {
        _createLayer = createLayer;
        _getOutput = getOutput;
        _read = read;
        _write = write;
    }

    public bool IsHdrActive(string gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return false;
        lock (_gate)
        {
            var output = _getOutput(gdiDeviceName);
            if (_dimmed.TryGetValue(gdiDeviceName, out var active) && !IsSafeOutput(output, active.Target))
                RemoveLayer(gdiDeviceName);
            return output.HdrActive == true;
        }
    }

    private static bool SameTarget(GammaOutput output, GammaOutput target) =>
        output.TargetPath is not null && string.Equals(output.TargetPath, target.TargetPath, StringComparison.OrdinalIgnoreCase) &&
        output.PanelId == target.PanelId;

    private static bool IsSafeOutput(GammaOutput output, GammaOutput target) =>
        output.HdrActive == false && SameTarget(output, target);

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
        if (targets != 1 || string.IsNullOrWhiteSpace(targetPath)) return new(null, targets > 0 ? hdr : null);
        // A replacement of the same model on the same connector can reuse the Windows interface path.
        var edid = EdidParser.TryReadForDevicePath(targetPath);
        return new(targetPath, hdr, edid is null ? null : $"{edid.ManufacturerCode}-{edid.ProductCode}-{edid.SerialNumberHash}");
    }

    public GammaRamp? GetNativeSnapshot(string gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var current = _read(gdiDeviceName);
            if (current is null) return null;
            var output = _getOutput(gdiDeviceName);
            return Copy(OwnedCurve(gdiDeviceName, output, current)?.Original ?? current);
        }
    }

    public bool ApplyGammaRamp(string gdiDeviceName, GammaRamp ramp) => Apply(gdiDeviceName, ramp, allowLayer: false);
    public bool ApplyDimmingRamp(string gdiDeviceName, GammaRamp ramp) => Apply(gdiDeviceName, ramp, allowLayer: true);

    private bool Apply(string device, GammaRamp requested, bool allowLayer)
    {
        if (string.IsNullOrWhiteSpace(device)) return false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var output = _getOutput(device);
            if (_dimmed.TryGetValue(device, out var existing) && !IsSafeOutput(output, existing.Target))
            {
                RemoveLayer(device);
                existing = null;
            }
            if (output.HdrActive != false || output.TargetPath is null) return false;
            if (allowLayer && existing is not null && Matches(existing.Requested, requested, 0) &&
                Matches(_read(device), existing.ColorReadback, 0) && existing.Window.Apply(existing.Alpha))
                return true;

            var before = _read(device);
            if (before is null) return false;
            var owned = OwnedCurve(device, output, before);
            if (owned is null) _applied.Remove(device);
            var original = owned?.Original ?? before;
            // Dimming controls describe a relative effect on the user's existing calibration.
            // The separate ApplyGammaRamp API still accepts an absolute table.
            var desired = allowLayer ? Compose(original, requested) : requested;
            if (ApplyLut(device, desired, output, before))
            {
                RemoveLayer(device);
                return true;
            }

            // A driver may reject a very low white level but accept the same chromaticity at full scale.
            int white = Math.Max(requested.Red[^1], Math.Max(requested.Green[^1], requested.Blue[^1]));
            int alpha = (int)Math.Round(255 * (1 - white / (double)ushort.MaxValue));
            if (!allowLayer || _createLayer is null || alpha is <= 0 or >= 255) return false;
            if (!Matches(_read(device), before, 0) || !IsSafeOutput(_getOutput(device), output)) return false;
            var colorOnly = WithChromaticity(original, requested, white);
            if (!ApplyLut(device, colorOnly, output, before)) return false;

            IDimmingLayer? layer = existing?.Window;
            try
            {
                var readback = _read(device);
                if (readback is not null && Matches(readback, colorOnly))
                {
                    layer ??= _createLayer(device, output);
                    if (layer.Apply((byte)alpha))
                    {
                        _dimmed[device] = new(output, Copy(requested), readback, (byte)alpha, layer);
                        return true;
                    }
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            if (existing is null) layer?.Dispose();
            ResetToNative(device);
            return false;
        }
    }

    private static GammaRamp Compose(GammaRamp native, GammaRamp adjustment)
    {
        static ushort Sample(ushort value, ushort[] table)
        {
            int index = Math.DivRem(value, 257, out int fraction);
            if (fraction == 0) return table[index];
            return (ushort)((table[index] * (257 - fraction) + table[index + 1] * fraction + 128) / 257);
        }
        var result = new GammaRamp();
        for (int i = 0; i < GammaRamp.EntryCount; i++)
        {
            result.Red[i] = Sample(native.Red[i], adjustment.Red);
            result.Green[i] = Sample(native.Green[i], adjustment.Green);
            result.Blue[i] = Sample(native.Blue[i], adjustment.Blue);
        }
        return result;
    }

    private static GammaRamp WithChromaticity(GammaRamp original, GammaRamp requested, int white)
    {
        // The app's generated dimming ramps are channel gains. Preserve the native calibration curves.
        var result = new GammaRamp();
        for (int i = 0; i < GammaRamp.EntryCount; i++)
        {
            result.Red[i] = (ushort)Math.Round(original.Red[i] * (requested.Red[^1] / (double)white));
            result.Green[i] = (ushort)Math.Round(original.Green[i] * (requested.Green[^1] / (double)white));
            result.Blue[i] = (ushort)Math.Round(original.Blue[i] * (requested.Blue[^1] / (double)white));
        }
        return result;
    }

    internal void RefreshDimmingTargets()
    {
        lock (_gate)
        {
            foreach (var (device, state) in _dimmed.ToArray())
                if (!IsSafeOutput(_getOutput(device), state.Target) || !state.Window.Apply(state.Alpha))
                    ResetToNative(device);
        }
    }

    private void RemoveLayer(string device)
    {
        if (_dimmed.Remove(device, out var state)) state.Window.Dispose();
    }

    private AppliedRamp? OwnedCurve(string device, GammaOutput output, GammaRamp current) =>
        _applied.TryGetValue(device, out var state) && SameTarget(output, state.Target) && Matches(current, state.LastReadback, 0)
            ? state : null;

    private bool ApplyLut(string gdiDeviceName, GammaRamp ramp, GammaOutput output, GammaRamp before)
    {
        _applied.TryGetValue(gdiDeviceName, out var previous);
        if (Matches(before, ramp, 0) || previous?.ConfirmedRequest is { } confirmed && Matches(confirmed, ramp, 0))
            return true;
        if (_getOutput(gdiDeviceName) != output) return false;

        bool accepted = _write(gdiDeviceName, ramp);
        var after = _read(gdiDeviceName);
        var original = previous?.Original ?? before;
        if (accepted && Matches(after, ramp) && !Matches(after, before, 0))
        {
            _applied[gdiDeviceName] = new(output, original, after!, Copy(ramp));
            return true;
        }
        if (after is not null && Matches(after, before, 0))
        {
            if (!accepted || !Matches(before, ramp)) return false;
            _applied[gdiDeviceName] = new(output, original, after, Copy(ramp));
            return true;
        }

        // A driver can change part of a table and still fail verification. Undo this attempt.
        if (_getOutput(gdiDeviceName) == output)
        {
            _write(gdiDeviceName, before);
            var restored = _read(gdiDeviceName);
            if (restored is not null && !Matches(restored, before, 0))
                _applied[gdiDeviceName] = new(output, original, restored, null);
        }
        return false;
    }

    public bool ResetToNative(string gdiDeviceName)
    {
        if (string.IsNullOrWhiteSpace(gdiDeviceName)) return false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RemoveLayer(gdiDeviceName);
            if (!_applied.TryGetValue(gdiDeviceName, out var state)) return true;

            var output = _getOutput(gdiDeviceName);
            if (output.TargetPath is null || output.HdrActive != false) return false;
            if (output.PanelId is null && state.Target.PanelId is not null &&
                string.Equals(output.TargetPath, state.Target.TargetPath, StringComparison.OrdinalIgnoreCase))
                return false; // EDID may be briefly unavailable after resume; defer restoration.
            if (SameTarget(output, state.Target))
            {
                var current = _read(gdiDeviceName);
                if (current is null) return false;
                if (!Matches(current, state.Original, 0) && Matches(current, state.LastReadback, 0))
                {
                    _write(gdiDeviceName, state.Original);
                    var restored = _read(gdiDeviceName);
                    if (!Matches(restored, state.Original, 0))
                    {
                        if (restored is not null) _applied[gdiDeviceName] = state with { LastReadback = restored, ConfirmedRequest = null };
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
            foreach (var device in _dimmed.Keys.ToArray()) RemoveLayer(device);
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
