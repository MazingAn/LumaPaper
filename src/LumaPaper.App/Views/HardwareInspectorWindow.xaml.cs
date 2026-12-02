using LumaPaper.App.Helpers;
using LumaPaper.App.Localization;
using LumaPaper.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static LumaPaper.App.Localization.UiLanguage;

namespace LumaPaper.App.Views;

public sealed partial class HardwareInspectorWindow : Window
{
    private readonly Action<string?> _openCalibration;
    public HardwareInspectorViewModel ViewModel { get; }
    public bool AllowClose { get; set; }
    public string ActiveSection => (Navigator.SelectedItem as NavigationViewItem)?.Name ?? nameof(HardwareItem);

    public HardwareInspectorWindow(HardwareInspectorViewModel viewModel, Action<string?> openCalibration)
    {
        ViewModel = viewModel;
        _openCalibration = openCalibration;
        InitializeComponent();

        NativeWindowHelper.ConfigureStandardWindow(this, 834, 646, T("显示器与硬件检查器", "Displays & Hardware Inspector"));
        Navigator.SelectedItem = HardwareItem;
        AppWindow.Closing += (_, args) =>
        {
            if (!AllowClose)
            {
                args.Cancel = true;
                AppWindow.Hide();
            }
        };
    }

    private void OnNavigationDisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        bool expanded = args.DisplayMode == NavigationViewDisplayMode.Expanded;
        sender.IsPaneToggleButtonVisible = !expanded;
        if (PaneHeading != null)
            PaneHeading.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnNavigationInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer == CalibrationItem)
        {
            if (ViewModel.SelectedDisplay != null)
                _openCalibration(ViewModel.SelectedDisplay.DisplayId);
            return;
        }
        if (args.InvokedItemContainer is NavigationViewItem item)
            ShowPage(item);
    }

    private void OnEditSchedule(object sender, RoutedEventArgs e)
    {
        Navigator.SelectedItem = TimingItem;
        ShowPage(TimingItem);
    }

    public void RestoreSelection(string? section, string? displayId)
    {
        if (ViewModel.Displays.FirstOrDefault(d => d.DisplayId == displayId) is { } display)
            ViewModel.SelectedDisplay = display;
        var item = section switch
        {
            nameof(ModesItem) => ModesItem,
            nameof(TimingItem) => TimingItem,
            nameof(SettingsItem) => SettingsItem,
            _ => HardwareItem
        };
        Navigator.SelectedItem = item;
        ShowPage(item);
    }

    private void OnToggleLanguage(object sender, RoutedEventArgs e) => UiLanguage.Toggle(this);

    private void ShowPage(NavigationViewItem item)
    {
        bool hardware = item == HardwareItem;
        bool modes = item == ModesItem;
        bool timing = item == TimingItem;
        bool settings = item == SettingsItem;

        HardwareSection.Visibility = hardware ? Visibility.Visible : Visibility.Collapsed;
        HardwareDetails.Visibility = HardwareSection.Visibility;
        RefreshButton.Visibility = HardwareSection.Visibility;
        ModeSection.Visibility = hardware || modes ? Visibility.Visible : Visibility.Collapsed;
        ModeTarget.Visibility = modes ? Visibility.Visible : Visibility.Collapsed;
        EditScheduleButton.Visibility = modes ? Visibility.Visible : Visibility.Collapsed;
        TimingSection.Visibility = timing ? Visibility.Visible : Visibility.Collapsed;
        SettingsSection.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;

        PageHeading.Text = item.Content.ToString();
        PageDescription.Text = hardware ? T("显示器规格与当前设置", "Monitor specifications and active settings")
            : modes ? T("选择如何调节亮度", "Choose how brightness is controlled")
            : timing ? T("设置自动亮度共用的本地日出、日落时间", "Set the local sun times used by displays in Auto mode")
            : T("界面语言与全局快捷键", "Display language and global shortcuts");
        ContentScroller.ChangeView(null, 0, null, true);
        if (Navigator.DisplayMode != NavigationViewDisplayMode.Expanded)
            Navigator.IsPaneOpen = false;
    }
}
