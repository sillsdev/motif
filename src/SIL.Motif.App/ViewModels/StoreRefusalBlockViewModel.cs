using CommunityToolkit.Mvvm.ComponentModel;

namespace SIL.Motif.App.ViewModels;

/// <summary>Shows a refused Motif store.</summary>
public sealed partial class StoreRefusalBlockViewModel : ObservableObject
{
    /// <summary>The refusal currently shown, or null when the store is usable.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRefusal))]
    private WindowRefusal? _refusal;

    /// <summary>Whether there is a refusal to show.</summary>
    public bool HasRefusal => Refusal is not null;

    internal void Show(WindowRefusal? refusal) => Refusal = refusal;
}
