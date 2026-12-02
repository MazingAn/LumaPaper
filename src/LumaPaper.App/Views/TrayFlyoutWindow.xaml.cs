using System.ComponentModel;
using LumaPaper.App.Helpers;
using LumaPaper.App.Localization;
using LumaPaper.App.ViewModels;
using LumaPaper.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LumaPaper.App.Views;

public sealed partial class TrayFlyoutWindow : Window
{
    public const int FlyoutWidthDip = 460;
    public const int FlyoutHeightDip = 566;
    private bool _ready;
    private bool _refreshingControls;
    private int _activationVersion;
    private string? _dragDisplayId;
    private Slider? _dragSlider;
    public TrayFlyoutViewModel ViewModel { get; }
    public bool AllowClose { get; set; }

    public TrayFlyoutWindow(TrayFlyoutViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        NativeWindowHelper.ApplyMicaBackdrop(this, useMicaAlt: true);
        NativeWindowHelper.ConfigureFlyoutWindow(this, FlyoutWidthDip, FlyoutHeightDip);
        Surface.Loaded += (_, _) => { _ready = true; RefreshControls(); };
        foreach (var slider in new[] { BrightnessSlider, TemperatureSlider })
        {
            slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSliderPressed), true);
            slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnSliderReleased), true);
            slider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnSliderReleased), true);
            slider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnSliderReleased), true);
        }
        ViewModel.PropertyChanged += OnViewModelChanged;
        Closed += (_, _) => { _ready = false; ViewModel.PropertyChanged -= OnViewModelChanged; };
        Activated += (_, e) =>
        {
            int version = ++_activationVersion;
            if (e.WindowActivationState == WindowActivationState.Deactivated)
                _ = HideAfterDeactivationAsync(version);
        };
        AppWindow.Closing += (_, e) => { if (!AllowClose) { e.Cancel = true; AppWindow.Hide(); } };
    }

    private async Task HideAfterDeactivationAsync(int version)
    {
        // Opening a WinUI drop-down or menu can briefly activate its popup HWND.
        await Task.Delay(100);
        if (_ready && version == _activationVersion && !DisplayPicker.IsDropDownOpen &&
            VisualTreeHelper.GetOpenPopupsForXamlRoot(Surface.XamlRoot).Count == 0)
            AppWindow.Hide();
    }

    private async void OnLanguageClick(object sender, RoutedEventArgs e)
    {
        LanguageButton.IsEnabled = false;
        await ViewModel.FinishPendingChangesAsync();
        UiLanguage.Toggle(this);
    }

    private void OnSliderPressed(object sender, PointerRoutedEventArgs e)
    {
        _dragSlider = (Slider)sender;
        _dragDisplayId = ViewModel.SelectedDisplay?.DisplayId;
    }

    private void OnSliderReleased(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _dragSlider)) { _dragSlider = null; _dragDisplayId = null; }
    }

    private bool AcceptSliderChange(object sender)
    {
        if (!_ready || _refreshingControls) return false;
        if (!ReferenceEquals(sender, _dragSlider) || _dragDisplayId == ViewModel.SelectedDisplay?.DisplayId) return true;
        RefreshControls();
        return false;
    }

    private void OnBrightnessChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (AcceptSliderChange(sender)) ViewModel.SetBrightness((int)Math.Round(e.NewValue));
    }

    private void OnTemperatureChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (AcceptSliderChange(sender)) ViewModel.SetWhitePoint((int)Math.Round(e.NewValue));
    }

    private void OnModeClick(object sender, RoutedEventArgs e) => ViewModel.SetAuto(ReferenceEquals(sender, AutoMode));

    private void OnPaperToggled(object sender, RoutedEventArgs e)
    {
        if (_ready && !_refreshingControls) ViewModel.SetWhiteEnabled(PaperToggle.IsOn);
    }

    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) ViewModel.ApplyPreset(id);
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModel.SelectedDisplay) or nameof(ViewModel.IsSolarScheduleMode)
            or nameof(ViewModel.BrightnessPercent) or nameof(ViewModel.IsPaperWhiteEnabled) or nameof(ViewModel.WhitePointKelvin)
            or nameof(ViewModel.HasDisplay) or nameof(ViewModel.CanAdjustBrightness) or nameof(ViewModel.MinimumBrightness)) RefreshControls();
    }

    private void RefreshControls()
    {
        if (!_ready) return;
        // These controls raise the same events for input and programmatic changes. Refresh never sends a device command.
        _refreshingControls = true;
        try
        {
            ManualMode.IsChecked = ViewModel.HasDisplay && !ViewModel.IsSolarScheduleMode;
            AutoMode.IsChecked = ViewModel.HasDisplay && ViewModel.IsSolarScheduleMode;
            PaperToggle.IsOn = ViewModel.IsPaperWhiteEnabled;
            BrightnessSlider.Minimum = ViewModel.MinimumBrightness;
            BrightnessSlider.Value = ViewModel.BrightnessPercent;
            TemperatureSlider.Value = ViewModel.WhitePointKelvin;
            foreach (var button in SceneGrid.Children.OfType<Button>())
            {
                var preset = ScenePreset.BuiltInPresets.First(p => p.Id == (string)button.Tag);
                bool active = ViewModel.CanAdjustBrightness && !ViewModel.IsSolarScheduleMode && ViewModel.BrightnessPercent == preset.TargetBrightness;
                button.Background = (Brush)Surface.Resources[active ? "SelectedSceneFill" : "SceneFill"];
                button.BorderBrush = (Brush)Surface.Resources[active ? "SelectedSceneStroke" : "SceneStroke"];
                if (button.Content is StackPanel panel && panel.Children[0] is FontIcon icon)
                    icon.Foreground = (Brush)Surface.Resources[active ? "SelectedSceneIcon" : "SceneIcon"];
            }
        }
        finally { _refreshingControls = false; }
    }
}
