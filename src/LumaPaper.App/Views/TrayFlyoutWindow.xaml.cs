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
    public const int FlyoutHeightDip = 690;
    private string? _dragDisplayId;

    public TrayFlyoutViewModel ViewModel { get; }
    public bool AllowClose { get; set; }

    public TrayFlyoutWindow(TrayFlyoutViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();

        NativeWindowHelper.ApplyMicaBackdrop(this, useMicaAlt: true);
        NativeWindowHelper.ConfigureFlyoutWindow(this, FlyoutWidthDip, FlyoutHeightDip);
        Surface.Loaded += (_, _) => UpdateVisuals();
        BrightnessSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSliderPressed), true);
        BrightnessSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnSliderReleased), true);
        BrightnessSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnSliderReleased), true);
        BrightnessSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnSliderReleased), true);
        ViewModel.PropertyChanged += OnViewModelChanged;
        Closed += (_, _) => ViewModel.PropertyChanged -= OnViewModelChanged;
        Activated += OnWindowActivated;
        AppWindow.Closing += (_, args) =>
        {
            if (!AllowClose)
            {
                args.Cancel = true;
                AppWindow.Hide();
            }
        };
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) AppWindow.Hide();
    }

    private async void OnLanguageClick(object sender, RoutedEventArgs e)
    {
        LanguageButton.IsEnabled = false;
        await ViewModel.FinishBrightnessChangesAsync();
        UiLanguage.Toggle(this);
    }

    private void OnBrightnessSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        int value = (int)Math.Round(e.NewValue);
        if (_dragDisplayId is not null && ViewModel.SelectedDisplay?.DisplayId != _dragDisplayId)
        {
            if (ViewModel.BrightnessPercent != value) BrightnessSlider.Value = ViewModel.BrightnessPercent;
            return;
        }
        if (ViewModel.CanAdjustBrightness && ViewModel.BrightnessPercent != value)
            ViewModel.BrightnessPercent = value;
    }

    private void OnSliderPressed(object sender, PointerRoutedEventArgs e) => _dragDisplayId = ViewModel.SelectedDisplay?.DisplayId;
    private void OnSliderReleased(object sender, PointerRoutedEventArgs e) => _dragDisplayId = null;

    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) ViewModel.ApplyPreset(id);
    }

    private async void OnPaperToggled(object sender, RoutedEventArgs e)
    {
        var toggle = (ToggleSwitch)sender;
        if (toggle.IsOn == ViewModel.IsPaperWhiteEnabled) return;
        if (ViewModel.TogglePaperWhiteCommand.CanExecute(null))
            await ViewModel.TogglePaperWhiteCommand.ExecuteAsync(null);
        toggle.IsOn = ViewModel.IsPaperWhiteEnabled;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModel.BrightnessPercent) or nameof(ViewModel.CanAdjustBrightness)
            or nameof(ViewModel.HardwareDefaultBrightness) or nameof(ViewModel.HasWarning) or nameof(ViewModel.HasDisplay))
            UpdateVisuals();
    }

    private void UpdateVisuals()
    {
        if (!Surface.IsLoaded) return;
        PositionTrackLabels();
        foreach (var button in SceneGrid.Children.OfType<Button>())
        {
            var preset = ScenePreset.BuiltInPresets.First(p => p.Id == (string)button.Tag);
            bool active = ViewModel.CanAdjustBrightness && ViewModel.BrightnessPercent == preset.TargetBrightness;
            button.Background = (Brush)Surface.Resources[active ? "SelectedSceneFill" : "SceneFill"];
            button.BorderBrush = (Brush)Surface.Resources[active ? "SelectedSceneStroke" : "SceneStroke"];
            if (button.Content is StackPanel panel && panel.Children[0] is FontIcon icon)
                icon.Foreground = (Brush)Surface.Resources[active ? "SelectedSceneIcon" : "SceneIcon"];
        }

        StatusDot.Fill = (Brush)Surface.Resources[ViewModel.HasWarning ? "WarningDot" : "ModeDot"];
    }

    private void OnTrackSizeChanged(object sender, SizeChangedEventArgs e) => PositionTrackLabels();

    private void PositionTrackLabels()
    {
        if (TrackArea is null || ValuePill is null || DefaultTick is null || DefaultButton is null) return;
        double width = TrackArea.ActualWidth;
        if (width <= 0) return;
        const double nativeThumbWidth = 18;
        double span = Math.Max(0, width - nativeThumbWidth);
        double currentX = nativeThumbWidth / 2 + span * ViewModel.BrightnessPercent / 100.0;
        double defaultX = nativeThumbWidth / 2 + span * ViewModel.HardwareDefaultBrightness / 100.0;
        Canvas.SetLeft(ValuePill, Math.Clamp(currentX - ValuePill.Width / 2, 0, Math.Max(0, width - ValuePill.Width)));
        Canvas.SetLeft(DefaultTick, defaultX - DefaultTick.Width / 2);
        Canvas.SetLeft(DefaultButton, Math.Clamp(defaultX - DefaultButton.ActualWidth / 2, 0, Math.Max(0, width - DefaultButton.ActualWidth)));
    }
}
