using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Ctrack.ReceiptAgent.Desktop;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

/// <summary>A button's action. What it runs handles its own errors.</summary>
public sealed class Command(Func<Task> run, Func<bool>? can = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => can?.Invoke() ?? true;
    public async void Execute(object? parameter) => await run();
    public Task RunAsync() => run();
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
