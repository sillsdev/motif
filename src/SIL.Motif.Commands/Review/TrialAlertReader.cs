using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Baselines;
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
    internal static AlertRead Read(MotifDatabase database, ProjectLocator project, TrialReadingDelta.Measured measured, string jobId)
    {
        var forms = measured.Forms;
        var parsedBefore = measured.Counts.ParsedBefore;
        var changed = forms.Where(form => form.Retired.Count + form.Added.Count + (form.SenseChanges?.Count ?? 0) > 0).ToArray();
        try
        {
            var slop = new ProjectConfigurationReader().Read(project).DoubledSlop;
            var canary = CanaryWords(database, jobId);
            if (changed.Length == 0)
                return new(ReadingAlertTable.Evaluate(forms, parsedBefore, _ => WordOpinions.None, _ => false, slop, canaryWords: canary), null);
            var words = changed.Select(form => form.Word.Normalize(NormalizationForm.FormD)).ToArray();
            var (opinions, dispositions) = ProjectFacts(database, project);
            var marked = ProjectDispositions.MisspelledKeys(dispositions, words);
            var opinionsOf = SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.OpinionsOf(database, opinions, words);
            var answeredWords = OpenAnswerWords(database, jobId);
            return new(ReadingAlertTable.Evaluate(forms, parsedBefore, opinionsOf, marked.Contains, slop, answeredWords: answeredWords, canaryWords: canary), null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(null, "The project's approvals, spelling marks or configuration could not be read (" + exception.Message + "), so the Alerts are not raised.");
        }
    }

    private static (AnalysisOpinionSet Opinions, IReadOnlyDictionary<string, ProjectDisposition> Dispositions) ProjectFacts(
        MotifDatabase database, ProjectLocator project)
    {
        if (TrialProjectRead.Current is { } shared)
            return (shared.Opinions(database, project), shared.Dispositions(database, project));
        using var reader = SavedProjectReader.Open(database, project, CancellationToken.None);
        return (AnalysisOpinionSet.Read(reader.Cache), ProjectDispositions.Read(reader.Cache));
    }

    // The words the Trial measured only as its canary, in NFD; none for a Trial that froze no canary.
    private static IReadOnlySet<string> CanaryWords(MotifDatabase database, string jobId)
    {
        var job = new JobRepository(database).Get(jobId);
        var list = job is null ? null : TrialJobInput.Parse(job.InputJson).CanaryList;
        return list is null ? new HashSet<string>() : JobWordLists.Read(database, list)
            .Select(word => word.Normalize(NormalizationForm.FormD)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// What people and the assistant have said about each word, from the project as it stands now plus the Answers stored for words it does not hold.
    /// The Alerts and the pattern cover read opinions here, so the gate and a <see cref="ReadingAlertKinds.DisapprovedGained"/> Alert cannot disagree.
    /// </summary>
    internal static Func<string, WordOpinions> OpinionsOf(MotifDatabase database, ProjectLocator project, IReadOnlyCollection<string> wordsNfd)
    {
        AnalysisOpinionSet opinions;
        if (TrialProjectRead.Current is { } shared) opinions = shared.Opinions(database, project);
        else
        {
            using var reader = SavedProjectReader.Open(database, project, CancellationToken.None);
            opinions = AnalysisOpinionSet.Read(reader.Cache);
        }
        return SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.OpinionsOf(database, opinions, wordsNfd);
    }

    // The words the Trial's Proposal now holds an Answer about, however recorded since the Trial.
    private static IReadOnlySet<string> OpenAnswerWords(MotifDatabase database, string jobId)
    {
        try
        {
            var job = new JobRepository(database).Get(jobId);
            if (job is null || ProposalRevisionReference.ProposalIdOf(job.InputJson) is not { } named)
                return new HashSet<string>();
            var id = CanonicalId.Parse(named);
            var repository = new ProposalRepository(database);
            var record = repository.Get(id);
            var envelope = record.DraftName is not null
                ? ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(ProposalCommands.DeserializeDraft(record.ProposalJson!)))
                : repository.GetFinalized(id).Envelope;
            return AnswerOperations.Records(envelope).Select(answer => answer.Word.Normalize(NormalizationForm.FormD))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A Trial whose Proposal cannot be read has no open Answers to count.
            return new HashSet<string>();
        }
    }
}
