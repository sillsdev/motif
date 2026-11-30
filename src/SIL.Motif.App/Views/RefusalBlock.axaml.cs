using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Interactivity;
using SIL.Motif.App.Services;
using SIL.Motif.App.ViewModels;

namespace SIL.Motif.App.Views;

/// <summary>
/// Shows a <see cref="WindowRefusal"/> the one way every page shows a refusal: its sentence, with the
/// command's own account folded under Details. Bind the refusal as its data context; with none it hides.
/// </summary>
public sealed partial class RefusalBlock : UserControl
{
    public RefusalBlock()
    {
        AvaloniaXamlLoader.Load(this);
        IsVisible = false;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        IsVisible = DataContext is WindowRefusal;
    }

    private async void OnReportProblemClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not WindowRefusal { OffersProblemReport: true } refusal ||
            TopLevel.GetTopLevel(this) is not Window owner) return;

        var report = owner is MainWindow mainWindow
            ? ProblemReport.FromRefusal(refusal, mainWindow.ApplicationFacts)
            : ProblemReport.FromRefusal(refusal);
        if (owner is MainWindow main)
            await main.ShowProblemReportAsync(report).ConfigureAwait(true);
        else
            await new ProblemReportPreviewWindow(report).ShowDialog(owner).ConfigureAwait(true);
    }
}
