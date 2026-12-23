using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SidMe.Gui;

/// <summary>Property change notification, all this program needs of an MVVM framework.</summary>
internal abstract class ViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        Raise(property);
        return true;
    }

    protected void Raise(string? property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
