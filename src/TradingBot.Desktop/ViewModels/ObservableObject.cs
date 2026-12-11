using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace TradingBot.Desktop.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(property);
        return true;
    }
    protected void Raise([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

public sealed class AsyncCommand(Func<Task> execute, Func<bool> canExecute, Action<Exception> onError) : ICommand
{
    private bool _executing;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => !_executing && canExecute();
    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _executing = true;
        Notify();
        try { await execute(); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { onError(exception); }
        finally { _executing = false; Notify(); }
    }
    public void Notify() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class LayerOption(string key, string name, string role, bool enabled = true) : ObservableObject
{
    private bool _enabled = enabled;
    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Role { get; } = role;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
}

public sealed class InstrumentItem(string symbol) : ObservableObject
{
    private string _price = "Unknown";
    private string _updatedAt = "нет live-данных";
    private string _freshnessBrush = "#8F9DAD";
    public string Symbol { get; } = symbol;
    public string Price { get => _price; set => Set(ref _price, value); }
    public string UpdatedAt { get => _updatedAt; set => Set(ref _updatedAt, value); }
    public string FreshnessBrush { get => _freshnessBrush; set => Set(ref _freshnessBrush, value); }
}
