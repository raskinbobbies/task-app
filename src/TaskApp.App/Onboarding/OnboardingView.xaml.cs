using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskApp.Ui.Onboarding;

namespace TaskApp.App.Onboarding;

public partial class OnboardingView : UserControl
{
    private const double CutoutCornerRadius = 10;

    private OnboardingViewModel? _vm;
    private bool _spotlightRefreshPending;

    public OnboardingView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += (_, _) => RequestSpotlightRefresh();
        IsVisibleChanged += (_, _) => RequestSpotlightRefresh();
    }

    /// <summary>Resolves the live bounds of a spotlight target element in this overlay's coordinate space.</summary>
    public Func<OnboardingSpotlightTarget, SpotlightRect?>? SpotlightTargetResolver { get; set; }

    /// <summary>Schedules a spotlight cutout and callout position recompute after layout settles.</summary>
    public void RequestSpotlightRefresh()
    {
        if (_spotlightRefreshPending) return;
        _spotlightRefreshPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _spotlightRefreshPending = false;
            UpdateSpotlight();
        }, DispatcherPriority.Loaded);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = e.NewValue as OnboardingViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmPropertyChanged;
        RequestSpotlightRefresh();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OnboardingViewModel.Step) or nameof(OnboardingViewModel.CurrentSpotlightTarget))
        {
            RequestSpotlightRefresh();
            if (IsVisible && IsKeyboardFocusWithin)
                Dispatcher.BeginInvoke(() => Keyboard.Focus(MainAction), DispatcherPriority.Loaded);
        }
    }

    private void UpdateSpotlight()
    {
        if (!IsVisible || _vm is not { IsTourActive: true } vm || ActualWidth <= 0 || ActualHeight <= 0)
        {
            SpotlightScrim.Data = null;
            SpotlightRing.Visibility = Visibility.Collapsed;
            return;
        }

        TourHost.Measure(new Size(TourHost.MaxWidth, Math.Max(200, ActualHeight - SpotlightPlacement.DefaultMargin * 2)));
        var cardWidth = Math.Clamp(TourHost.DesiredSize.Width, TourHost.MinWidth, TourHost.MaxWidth);
        var cardHeight = TourHost.DesiredSize.Height > 0 ? TourHost.DesiredSize.Height : Math.Max(180, TourHost.ActualHeight);

        var targetRect = SpotlightTargetResolver?.Invoke(vm.CurrentSpotlightTarget);
        var layout = SpotlightPlacement.Compute(ActualWidth, ActualHeight, targetRect, cardWidth, cardHeight);

        var outer = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
        if (layout.HasCutout)
        {
            var inner = new RectangleGeometry(
                new Rect(layout.Cutout.X, layout.Cutout.Y, layout.Cutout.Width, layout.Cutout.Height),
                CutoutCornerRadius,
                CutoutCornerRadius);
            SpotlightScrim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner);
            Canvas.SetLeft(SpotlightRing, layout.Cutout.X);
            Canvas.SetTop(SpotlightRing, layout.Cutout.Y);
            SpotlightRing.Width = layout.Cutout.Width;
            SpotlightRing.Height = layout.Cutout.Height;
            SpotlightRing.Visibility = Visibility.Visible;
        }
        else
        {
            SpotlightScrim.Data = outer;
            SpotlightRing.Visibility = Visibility.Collapsed;
        }

        Canvas.SetLeft(TourHost, layout.CalloutLeft);
        Canvas.SetTop(TourHost, layout.CalloutTop);
    }

    /// <summary>The primary button of the active onboarding tour stop or setup step, for initial keyboard focus.</summary>
    public IInputElement MainAction => DataContext is OnboardingViewModel vm
        ? vm.IsTourActive
            ? TourNextButton
            : vm.SetupStep switch
            {
                2 => Setup2NextButton,
                3 => Setup3FinishButton,
                _ => Setup1NextButton,
            }
        : TourNextButton;
}
