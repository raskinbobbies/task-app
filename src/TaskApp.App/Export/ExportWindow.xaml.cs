using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.Ui.Export;

namespace TaskApp.App.Export;

/// <summary>
/// The export choice: which tasks (and, for Done, which period), which format, then the Save dialog or the clipboard.
/// The view model does the work; the radio buttons follow it both ways.
/// </summary>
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
        SyncChoices();
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.Saved += _ => Dispatcher.BeginInvoke(Close);
        Loaded += (_, _) => Keyboard.Focus(ScopeButton(_vm.Scope));
    }

    private RadioButton ScopeButton(ExportScope scope) => scope switch
    {
        ExportScope.Done => DoneScope,
        ExportScope.Everything => EverythingScope,
        _ => OpenScope,
    };

    private RadioButton PeriodButton(ExportPeriod period) => period switch
    {
        ExportPeriod.LastQuarter => QuarterPeriod,
        ExportPeriod.LastYear => YearPeriod,
        ExportPeriod.AllTime => AllPeriod,
        _ => MonthPeriod,
    };

    private RadioButton FormatButton(ExportFormat format) => format switch
    {
        ExportFormat.Markdown => MarkdownFormat,
        ExportFormat.CopilotPrompt => CopilotFormat,
        _ => CsvFormat,
    };

    /// <summary>Checks the buttons the view model has chosen (a preset applied before or after the window was made).</summary>
    private void SyncChoices()
    {
        ScopeButton(_vm.Scope).IsChecked = true;
        PeriodButton(_vm.Period).IsChecked = true;
        FormatButton(_vm.Format).IsChecked = true;
    }

    private void OnScopeChecked(object sender, RoutedEventArgs e) =>
        _vm.Scope = ReferenceEquals(sender, EverythingScope) ? ExportScope.Everything
            : ReferenceEquals(sender, DoneScope) ? ExportScope.Done : ExportScope.Open;

    private void OnPeriodChecked(object sender, RoutedEventArgs e) =>
        _vm.Period = ReferenceEquals(sender, QuarterPeriod) ? ExportPeriod.LastQuarter
            : ReferenceEquals(sender, YearPeriod) ? ExportPeriod.LastYear
            : ReferenceEquals(sender, AllPeriod) ? ExportPeriod.AllTime : ExportPeriod.LastMonth;

    private void OnFormatChecked(object sender, RoutedEventArgs e) =>
        _vm.Format = ReferenceEquals(sender, MarkdownFormat) ? ExportFormat.Markdown
            : ReferenceEquals(sender, CopilotFormat) ? ExportFormat.CopilotPrompt : ExportFormat.Csv;

    private async void OnExport(object sender, RoutedEventArgs e) => await _vm.ExportAsync();

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ExportViewModel.Busy):
                ExportButton.IsEnabled = !_vm.Busy;
                break;
            case nameof(ExportViewModel.Scope):
                ScopeButton(_vm.Scope).IsChecked = true;
                break;
            case nameof(ExportViewModel.Period):
                PeriodButton(_vm.Period).IsChecked = true;
                break;
            case nameof(ExportViewModel.Format):
                FormatButton(_vm.Format).IsChecked = true;
                break;
        }
    }
}
