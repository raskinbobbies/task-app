using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.Ui.Onboarding;

namespace TaskApp.App.Onboarding;

public partial class OnboardingView : UserControl
{
    private OnboardingViewModel? _vm;

    public OnboardingView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = e.NewValue as OnboardingViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OnboardingViewModel.Step) && IsVisible && IsKeyboardFocusWithin)
            Dispatcher.BeginInvoke(() => Keyboard.Focus(MainAction), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The primary button of the active onboarding step, for initial keyboard focus.</summary>
    public IInputElement MainAction => DataContext is OnboardingViewModel vm
        ? vm.Step switch
        {
            2 => Step2NextButton,
            3 => Step3NextButton,
            4 => Step4FinishButton,
            _ => Step1NextButton,
        }
        : Step1NextButton;
}
