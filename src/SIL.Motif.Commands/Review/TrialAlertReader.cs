using System.Text;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>The Alerts of a Trial, or why they could not be raised.</summary>
/// <param name="Result">The Alerts and the kind each change raised, or null when <paramref name="Unavailable"/> says why not.</param>
/// <param name="Unavailable">Why the project's opinions could not be read, or null.</param>
internal sealed record AlertRead(ReadingAlertTable.Result? Result, string? Unavailable);

/// <summary>Raises a Trial's Alerts from the project as it stands now, so an approval made after the Trial counts.</summary>
internal static class TrialAlertReader
{
    internal static AlertRead Read(MotifDatabase database, ProjectLocator project, TrialReadingDelta.Measured measured)
    {
        var forms = measured.Forms;
        var parsedBefore = measured.Counts.ParsedBefore;
        var changed = forms.Where(form => form.Retired.Count + form.Added.Count + (form.SenseChanges?.Count ?? 0) > 0).ToArray();
        try
        {
            var slop = new ProjectConfigurationReader().Read(project).DoubledSlop;
            if (changed.Length == 0)
                return new(ReadingAlertTable.Evaluate(forms, parsedBefore, _ => WordOpinions.None, _ => false, slop), null);
            var marked = new WordTypeDispositionRepository(database)
                .MisspelledKeys(changed.Select(form => form.Word.Normalize(NormalizationForm.FormD)));
            using var reader = BaselineReadCache.OpenWithCoordinatedCopy(project.FullFwDataPath, CancellationToken.None);
            var opinions = AnalysisOpinionSet.Read(reader.Cache);
            return new(ReadingAlertTable.Evaluate(forms, parsedBefore, opinions.For, marked.Contains, slop), null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(null, "The project's approvals, spelling marks or configuration could not be read (" + exception.Message + "), so the Alerts are not raised.");
        }
    }
}
