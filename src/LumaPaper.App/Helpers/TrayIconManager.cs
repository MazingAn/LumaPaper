using LumaPaper.App.Localization;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LumaPaper.App.Helpers;

public sealed class TrayIconManager : IDisposable
{
    private readonly Action _toggleFlyout;
    private readonly Action _showFlyout;
    private readonly Action _openCalibration;
    private readonly Action _openHardwareInspector;
    private readonly Action _exitApplication;

    private TaskbarIcon? _trayIcon;
    private bool _disposed;

    public TrayIconManager(
        Action toggleFlyout,
        Action showFlyout,
        Action openCalibration,
        Action openHardwareInspector,
        Action exitApplication)
    {
        _toggleFlyout = toggleFlyout;
        _showFlyout = showFlyout;
        _openCalibration = openCalibration;
        _openHardwareInspector = openHardwareInspector;
        _exitApplication = exitApplication;
    }

    public void Initialize()
    {
        if (_trayIcon is not null)
        {
            return;
        }

        var contextMenu = CreateContextMenu();

        _trayIcon = new TaskbarIcon
        {
            ToolTipText = UiLanguage.T("LumaPaper · 亮度与纸白", "LumaPaper · Brightness & paper white"),
            IconSource = new GeneratedIconSource
            {
                Text = "☀",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 196, 124)),
                Background = new SolidColorBrush(Color.FromArgb(255, 40, 42, 46)),
                FontSize = 18
            },
            ContextFlyout = contextMenu,
            LeftClickCommand = new RelayCommand(_toggleFlyout),
            NoLeftClickDelay = true
        };
        _trayIcon.ForceCreate(enablesEfficiencyMode: false);
    }

    public void RefreshLanguage()
    {
        if (_trayIcon is null) return;
        _trayIcon.ToolTipText = UiLanguage.T("LumaPaper · 亮度与纸白", "LumaPaper · Brightness & paper white");
        _trayIcon.ContextFlyout = CreateContextMenu();
    }

    private MenuFlyout CreateContextMenu()
    {
        var contextMenu = new MenuFlyout();

        var openFlyoutItem = new MenuFlyoutItem { Text = UiLanguage.T("打开 LumaPaper", "Open LumaPaper") };
        openFlyoutItem.Click += (_, _) => _showFlyout();

        var calibrationItem = new MenuFlyoutItem { Text = UiLanguage.T("白纸校准", "Paper white calibration") };
        calibrationItem.Click += (_, _) => _openCalibration();

        var inspectorItem = new MenuFlyoutItem { Text = UiLanguage.T("显示器与硬件", "Displays & hardware") };
        inspectorItem.Click += (_, _) => _openHardwareInspector();

        var exitItem = new MenuFlyoutItem { Text = UiLanguage.T("退出", "Exit") };
        exitItem.Click += (_, _) => _exitApplication();

        contextMenu.Items.Add(openFlyoutItem);
        contextMenu.Items.Add(new MenuFlyoutSeparator());
        contextMenu.Items.Add(calibrationItem);
        contextMenu.Items.Add(inspectorItem);
        contextMenu.Items.Add(new MenuFlyoutSeparator());
        contextMenu.Items.Add(exitItem);

        return contextMenu;
    }

    public (nint Hwnd, uint Id, Guid Guid) GetIconIdentifier()
    {
        if (_trayIcon is null)
        {
            return (0, 0, Guid.Empty);
        }

        return (0, 0, _trayIcon.Id);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _trayIcon?.Dispose();
        _trayIcon = null;
    }
}
