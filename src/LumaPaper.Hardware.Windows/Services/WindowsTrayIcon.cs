using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LumaPaper.Hardware.Windows.Native;

namespace LumaPaper.Hardware.Windows.Services;

public enum TrayAction { Toggle, Open, Calibrate, Inspect, Exit }

public sealed class WindowsTrayIcon : IDisposable
{
    // Explorer binds a notification GUID to its executable location. Portable copies get their own identity.
    public static readonly Guid IconGuid = new(SHA256.HashData(Encoding.UTF8.GetBytes(
        "LumaPaper.Tray/" + Environment.ProcessPath!.ToUpperInvariant())).AsSpan(0, 16));
    public const uint IconId = 1;
    private const uint CallbackMessage = 0x8001;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly NativeMessageWindow _window;
    private readonly Action<TrayAction> _action;
    private readonly nint _icon;
    private readonly bool _ownsIcon;
    private volatile bool _chinese;
    public nint Handle => _window.Handle;

    public WindowsTrayIcon(bool chinese, Action<TrayAction> action)
    {
        _action = action;
        _chinese = chinese;
        ExtractIconEx(Environment.ProcessPath!, 0, out nint large, out nint small, 1);
        _icon = small != 0 ? small : large;
        if (large != 0 && small != 0) DestroyIcon(large);
        _ownsIcon = _icon != 0;
        if (!_ownsIcon) _icon = LoadIcon(0, 32512);
        _window = new NativeMessageWindow("LumaPaper.Tray", 0, OnMessage);
        AddIcon(Handle);
    }

    private IconData Data(nint hwnd) => new()
    {
        Size = (uint)Marshal.SizeOf<IconData>(), Window = hwnd, Id = IconId, Guid = IconGuid,
        Flags = 0xA7, Message = CallbackMessage, Icon = _icon,
        Tip = _chinese ? "LumaPaper · 亮度与纸白" : "LumaPaper · Brightness & paper white"
    };

    private void AddIcon(nint hwnd)
    {
        var data = Data(hwnd);
        if (Shell_NotifyIcon(0, ref data))
        {
            data.Version = 4;
            Shell_NotifyIcon(4, ref data);
        }
    }

    public void SetLanguage(bool chinese)
    {
        if (_chinese == chinese) return;
        _chinese = chinese;
        var data = Data(Handle);
        Shell_NotifyIcon(1, ref data);
    }

    private nint? OnMessage(nint hwnd, uint message, nuint wParam, nint lParam)
    {
        if (message == _taskbarCreated) { AddIcon(hwnd); return 0; }
        if (message == 0x16 && wParam != 0) { _action(TrayAction.Exit); return 0; } // WM_ENDSESSION
        if (message != CallbackMessage) return null;
        switch ((int)lParam & 0xffff)
        {
            case 0x400: case 0x401: // NIN_SELECT and NIN_KEYSELECT
                _action(TrayAction.Toggle);
                break;
            case 0x7b: // WM_CONTEXTMENU
                int x = (short)((ulong)wParam & 0xffff), y = (short)(((ulong)wParam >> 16) & 0xffff);
                ShowMenu(hwnd, x, y);
                break;
        }
        return 0;
    }

    private void ShowMenu(nint hwnd, int x, int y)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            bool zh = _chinese;
            AppendMenu(menu, 0, 1, zh ? "打开 LumaPaper" : "Open LumaPaper");
            AppendMenu(menu, 0x800, 0, null);
            AppendMenu(menu, 0, 2, zh ? "白纸校准" : "Paper white calibration");
            AppendMenu(menu, 0, 3, zh ? "显示器与硬件" : "Displays && hardware");
            AppendMenu(menu, 0x800, 0, null);
            AppendMenu(menu, 0, 4, zh ? "退出" : "Exit");
            if (x == -1 && y == -1 && GetCursorPos(out var point)) { x = point.X; y = point.Y; }
            SetForegroundWindow(hwnd);
            uint command = TrackPopupMenuEx(menu, 0x182, x, y, hwnd, 0);
            User32Interop.PostMessage(hwnd, 0, 0, 0);
            if (command is >= 1 and <= 4) _action((TrayAction)command);
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        var data = Data(Handle);
        Shell_NotifyIcon(2, ref data);
        _window.Dispose();
        if (_ownsIcon) DestroyIcon(_icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint action, ref IconData data);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern uint ExtractIconEx(string file, int index, out nint large, out nint small, uint count);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint LoadIcon(nint module, nint id);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32")] private static extern nint CreatePopupMenu();
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? label);
    [DllImport("user32")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint parameters);
    [DllImport("user32")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
}
