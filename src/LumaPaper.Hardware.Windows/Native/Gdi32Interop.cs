using System.Runtime.InteropServices;

namespace LumaPaper.Hardware.Windows.Native;

internal static partial class Gdi32Interop
{
    private const string DllName = "gdi32.dll";

    [DllImport(DllName, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateDC(
        string? lpszDriver,
        string? lpszDevice,
        string? lpszOutput,
        nint lpInitData);

    [DllImport(DllName, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteDC(nint hdc);

    [DllImport(DllName, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetDeviceGammaRamp(
        nint hdc,
        ref NATIVE_GAMMA_RAMP lpRamp);

    [DllImport(DllName, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetDeviceGammaRamp(
        nint hdc,
        ref NATIVE_GAMMA_RAMP lpRamp);
}
