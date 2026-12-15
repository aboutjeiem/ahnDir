using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Explorer.App.Mvvm;

/// <summary>Minimal INotifyPropertyChanged base.</summary>
/// <remarks>
/// Hand-written rather than pulled from CommunityToolkit.Mvvm so the skeleton has zero
/// NuGet dependencies and nothing reflective runs at startup. If the view-model layer
/// grows enough that the boilerplate hurts, swapping this for the toolkit source
/// generators is a drop-in change.
/// </remarks>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
