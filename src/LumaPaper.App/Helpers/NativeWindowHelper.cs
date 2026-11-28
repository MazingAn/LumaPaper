using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace LumaPaper.App.Helpers;

public static class NativeWindowHelper
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [DllImport("shell32.dll", SetLastError = false)]
    private static extern int Shell_NotifyIconGetRect(
        [In] ref NOTIFYICONIDENTIFIER identifier,
        [Out] out RECT iconLocation);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public RECT Bounds;
        public RECT Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    private delegate bool MonitorCallback(nint monitor, nint dc, ref RECT bounds, nint data);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    public static nint GetWindowHandle(Window window) => WindowNative.GetWindowHandle(window);

    public static AppWindow GetAppWindow(Window window)
    {
        var hwnd = GetWindowHandle(window);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        return AppWindow.GetFromWindowId(windowId);
    }

    public static double GetDpiScale(Window window)
    {
        var hwnd = GetWindowHandle(window);
        uint dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    public static void ApplyMicaBackdrop(Window window, bool useMicaAlt = false)
    {
        if (MicaController.IsSupported())
        {
            window.SystemBackdrop = new MicaBackdrop
            {
                Kind = useMicaAlt ? MicaKind.BaseAlt : MicaKind.Base
            };
        }
    }

    public static void ConfigureFlyoutWindow(Window window, int dipWidth, int dipHeight)
    {
        var appWindow = GetAppWindow(window);
        appWindow.IsShownInSwitchers = false;

        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        }

        double scale = GetDpiScale(window);
        int widthPx = (int)Math.Round(dipWidth * scale);
        int heightPx = (int)Math.Round(dipHeight * scale);
        appWindow.Resize(new SizeInt32(widthPx, heightPx));
    }

    public static void ConfigureStandardWindow(Window window, int dipWidth, int dipHeight, string title)
    {
        var appWindow = GetAppWindow(window);
        appWindow.Title = title;

        double scale = GetDpiScale(window);
        appWindow.Resize(new SizeInt32(
            (int)Math.Round(dipWidth * scale),
            (int)Math.Round(dipHeight * scale)));
    }

    public static void PositionFlyoutNearTray(
        Window flyoutWindow,
        int dipWidth,
        int dipHeight,
        nint trayOwnerHwnd = 0,
        uint trayIconId = 0,
        Guid trayIconGuid = default)
    {
        var appWindow = GetAppWindow(flyoutWindow);
        bool hasIcon = TryGetTrayIconRect(trayOwnerHwnd, trayIconId, trayIconGuid, out var iconRect);
        var anchor = new POINT { X = (iconRect.Left + iconRect.Right) / 2, Y = (iconRect.Top + iconRect.Bottom) / 2 };
        if (!hasIcon) GetCursorPos(out anchor);
        nint monitor = MonitorFromPoint(anchor, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        double scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi / 96.0 : GetDpiScale(flyoutWindow);
        int margin = (int)Math.Round(10 * scale);
        var work = info.Work;
        int width = Math.Min((int)Math.Round(dipWidth * scale), Math.Max(1, work.Right - work.Left - 2 * margin));
        int height = Math.Min((int)Math.Round(dipHeight * scale), Math.Max(1, work.Bottom - work.Top - 2 * margin));
        int anchorX = hasIcon ? anchor.X : work.Right - margin - width / 2;
        int x = Math.Clamp(anchorX - width / 2, work.Left + margin, work.Right - width - margin);
        bool atTop = hasIcon && iconRect.Bottom <= work.Top + margin;
        int y = atTop ? work.Top + margin : work.Bottom - height - margin;
        appWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    public static void CenterOnDisplay(Window window, string displayName)
    {
        EnumDisplayMonitors(0, 0, (nint handle, nint dc, ref RECT rect, nint data) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(handle, ref info) || !string.Equals(info.Device, displayName, StringComparison.OrdinalIgnoreCase)) return true;
            var work = info.Work;
            var size = window.AppWindow.Size;
            double ratio = GetDpiForMonitor(handle, 0, out uint dpi, out _) == 0 ? dpi / (96 * GetDpiScale(window)) : 1;
            int width = Math.Min((int)Math.Round(size.Width * ratio), work.Right - work.Left);
            int height = Math.Min((int)Math.Round(size.Height * ratio), work.Bottom - work.Top);
            window.AppWindow.MoveAndResize(new RectInt32((work.Left + work.Right - width) / 2, (work.Top + work.Bottom - height) / 2, width, height));
            return false;
        }, 0);
    }

    public static void BringToForeground(Window window)
    {
        var hwnd = GetWindowHandle(window);
        SetForegroundWindow(hwnd);
        window.Activate();
    }

    private static bool TryGetTrayIconRect(nint hWnd, uint uId, Guid guidItem, out RECT rect)
    {
        rect = default;
        if (hWnd == 0 && guidItem == Guid.Empty)
        {
            return false;
        }

        var identifier = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = hWnd,
            uID = uId,
            guidItem = guidItem
        };

        int hr = Shell_NotifyIconGetRect(ref identifier, out rect);
        return hr == 0;
    }
}
