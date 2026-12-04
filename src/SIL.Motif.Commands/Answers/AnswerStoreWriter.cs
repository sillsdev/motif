using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Commands.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Answers;

/// <summary>What Apply does with a Proposal's Answers beyond the FieldWorks operations: judge them against the Trial, and keep the ones FieldWorks cannot.</summary>
internal static class AnswerStoreWriter
{
    /// <summary>The refusal for an Answer whose change is not in the newest Trial, or null when every Answer names one.</summary>
    internal static Refusal? Preflight(MotifDatabase database, ProjectLocator project, string proposalId, Proposal envelope)
    {
        var named = AnswerOperations.Records(envelope).Where(record => record.Change is not null).ToArray();
        if (named.Length == 0) return null;
        var forms = TrialReadingDelta.NewestTrialForms(database, project, proposalId);
        var held = forms is null ? new HashSet<string>(StringComparer.Ordinal)
            : TrialChange.Of(forms).Select(change => change.Id).ToHashSet(StringComparer.Ordinal);
        var missing = named.Where(record => !held.Contains(record.Change!)).Select(record => record.Change!).Distinct().ToArray();
        if (missing.Length == 0) return null;
        return new Refusal(RefusalCodes.AnalysisDecisionChangeNotInTrial, FailureReason.Refused,
            $"Proposal {proposalId} holds {missing.Length} Answer(s) about a change its newest Trial does not hold " +
            $"(first: {missing[0]}). Run a Trial of the Proposal, or record the Answer again on a change the Trial reports.");
    }

    /// <summary>Writes the Answers about words FieldWorks does not hold; repeating it changes nothing.</summary>
    internal static void Carry(MotifDatabase database, string proposalId, Proposal envelope)
    {
        var records = AnswerOperations.Records(envelope)
            .Where(record => !record.Held && record.Signature is not null && !(record.By == AnswerAuthors.Assistant && record.Correction))
            .ToArray();
        if (records.Length == 0) return;
        var opinions = records.Where(record => record.Decision is AnswerDecisions.Approve or AnswerDecisions.Disapprove)
            .Select(record => new CorpusWordOpinion(WordTypeKey.Of(record.Word), record.Word, record.Signature!,
                record.By == AnswerAuthors.Assistant ? CorpusWordOpinionAgents.Assistant : CorpusWordOpinionAgents.Person,
                record.Decision, record.Rationale, proposalId, null)).ToArray();
        new CorpusWordOpinionRepository(database).Record(opinions, DateTime.UtcNow);
        var dispositions = new WordTypeDispositionRepository(database);
        foreach (var record in records.Where(record => record.Decision == AnswerDecisions.Misspelled))
        {
            var assistant = record.By == AnswerAuthors.Assistant;
            // A misspelled Answer agrees with a standing misspelling, so it keeps the intended form a person's row holds.
            var standing = dispositions.Get(record.Word);
            var intended = record.IntendedForm ?? (standing is { RecordedBy: not CorpusWordOpinionAgents.Assistant } && standing.Category == DispositionCategories.Wire(DispositionCategory.Misspelling) ? standing.Intended : null);
            var evidence = record.Rationale ?? $"Answer recorded in Proposal {proposalId}.";
            dispositions.Record([record.Word], intended is null ? DispositionCategory.NonWord : DispositionCategory.Misspelling,
                assistant ? $"{CorpusWordOpinionAgents.Assistant}: {evidence}" : evidence, intended,
                assistant ? CorpusWordOpinionAgents.Assistant : "person", replace: !assistant);
        }
    }
}
