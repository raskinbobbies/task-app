using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using TaskApp.Ui.Export;

namespace TaskApp.App.Export;

/// <summary>The export choice: which tasks, which format, then the Save dialog. The view model does the work.</summary>
public partial class ExportWindow : Window
{
    private readonly ExportViewModel _vm;

    public ExportWindow(ExportViewModel vm, ExportFiles files)
    {
        InitializeComponent();
        Shell.ScreenPlacement.FitToWorkArea(this);
        _vm = vm;
        files.Owner = this;
        DataContext = vm;
        OpenScope.IsChecked = true;
        CsvFormat.IsChecked = true;
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.Saved += _ => Dispatcher.BeginInvoke(Close);
        Loaded += (_, _) => Keyboard.Focus(OpenScope);
    }

    private void OnScopeChecked(object sender, RoutedEventArgs e) =>
        _vm.Scope = ReferenceEquals(sender, EverythingScope) ? ExportScope.Everything : ExportScope.Open;

    private void OnFormatChecked(object sender, RoutedEventArgs e) =>
        _vm.Format = ReferenceEquals(sender, MarkdownFormat) ? ExportFormat.Markdown : ExportFormat.Csv;

    private async void OnExport(object sender, RoutedEventArgs e) => await _vm.ExportAsync();

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExportViewModel.Busy)) ExportButton.IsEnabled = !_vm.Busy;
    }
}
