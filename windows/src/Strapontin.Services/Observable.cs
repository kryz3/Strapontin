using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Strapontin.Services;

/// Base des modèles observés par l'interface (l'équivalent d'ObservableObject en SwiftUI).
/// `Changed` signale qu'une propriété a bougé ; les vues s'y abonnent et se redessinent.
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

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
