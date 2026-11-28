using System.ComponentModel;
using LumaPaper.App.Helpers;
using LumaPaper.App.Localization;
using LumaPaper.App.ViewModels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace LumaPaper.App.Views;

public sealed partial class PaperCalibrationDialog : Window
{
    public PaperCalibrationViewModel ViewModel { get; }
    public bool AllowClose { get; set; }
    private bool _saving;
    public Task PendingSave { get; private set; } = Task.CompletedTask;
    private readonly string _title = UiLanguage.T("纸白参考校准", "White Paper Reference Calibration");

    public PaperCalibrationDialog(PaperCalibrationViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        NativeWindowHelper.ConfigureStandardWindow(this, 700, 550, WindowTitle);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var bar = AppWindow.TitleBar;
            var background = Color.FromArgb(255, 28, 40, 53);
            bar.BackgroundColor = bar.ButtonBackgroundColor = background;
            bar.InactiveBackgroundColor = bar.ButtonInactiveBackgroundColor = background;
            bar.ForegroundColor = bar.ButtonForegroundColor = Microsoft.UI.Colors.White;
            bar.ButtonHoverBackgroundColor = Color.FromArgb(255, 53, 67, 81);
        }

        ViewModel.PropertyChanged += OnEditorChanged;
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidVisibilityChange) ViewModel.TrackDisplay(AppWindow.IsVisible);
        };
        Closed += (_, _) =>
        {
            ViewModel.TrackDisplay(false);
            ViewModel.PropertyChanged -= OnEditorChanged;
        };
        AppWindow.Closing += (_, args) =>
        {
            if (AllowClose) return;
            args.Cancel = true;
            if (!_saving) AppWindow.Hide();
        };
    }

    private string WindowTitle => string.IsNullOrEmpty(ViewModel.MonitorName) ? _title : $"{_title} · {ViewModel.MonitorName}";

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.MonitorName))
            AppWindow.Title = WindowTitle;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (!_saving) AppWindow.Hide();
    }
    private void OnDelete(object sender, RoutedEventArgs e) => ViewModel.StageDeletion();

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!_saving) PendingSave = SaveAndCloseAsync();
    }

    private async Task SaveAndCloseAsync()
    {
        _saving = true;
        EditorScroll.IsEnabled = false;
        try
        {
            if (await ViewModel.SaveAsync()) AppWindow.Hide();
        }
        catch (Exception ex)
        {
            ViewModel.Status = UiLanguage.T($"未能完成保存。{ex.Message}", $"Could not finish saving. {ex.Message}");
        }
        finally
        {
            EditorScroll.IsEnabled = true;
            _saving = false;
        }
    }
}
