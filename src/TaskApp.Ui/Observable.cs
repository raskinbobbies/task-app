using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace TaskApp.Ui;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>An async command that can't run twice at once (a double-click won't act twice).</summary>
public sealed class AsyncCommand(Func<object?, Task> run, Func<bool>? canRun = null) : ICommand
{
    private bool _running;

    public AsyncCommand(Func<Task> run, Func<bool>? canRun = null) : this(_ => run(), canRun) { }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_running && (canRun?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        try { await ExecuteAsync(parameter); }
        catch (Exception ex) { UiLog.Error("command", ex); }
    }

    public async Task ExecuteAsync(object? parameter = null)
    {
        if (!CanExecute(parameter)) return;
        _running = true;
        RaiseCanExecuteChanged();
        try { await run(parameter); }
        finally
        {
            _running = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
