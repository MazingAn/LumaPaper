using System.Runtime.InteropServices;

namespace LumaPaper.Hardware.Windows.Native;

internal static class DisplayConfiguration
{
    internal static bool TryRead(out DISPLAYCONFIG_PATH_INFO[] paths, out DISPLAYCONFIG_MODE_INFO[] modes)
    {
        const uint flags = WinConstants.QDC_ONLY_ACTIVE_PATHS;
        // Plugging a display between these two calls can enlarge the required buffers.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (User32Interop.GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount) != 0)
                break;
            paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            int error = User32Interop.QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, 0);
            if (error == 122) continue; // ERROR_INSUFFICIENT_BUFFER
            if (error != 0) break;
            Array.Resize(ref paths, (int)pathCount);
            Array.Resize(ref modes, (int)modeCount);
            return true;
        }
        paths = [];
        modes = [];
        return false;
    }

    internal static unsafe string? SourceName(DISPLAYCONFIG_PATH_INFO path)
    {
        var name = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            header = Header<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(1, path.sourceInfo.adapterId, path.sourceInfo.id)
        };
        return User32Interop.DisplayConfigGetDeviceInfo(ref name) == 0 ? new string(name.viewGdiDeviceName) : null;
    }

    internal static DISPLAYCONFIG_DEVICE_INFO_HEADER Header<T>(int type, LUID adapter, uint id) where T : struct =>
        new() { type = type, size = (uint)Marshal.SizeOf<T>(), adapterId = adapter, id = id };
}
