using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Commands.Grammar;

/// <summary>
/// <c>grammar duplication</c>: the doubled-word counts and, per applied ambiguity pattern, the words it covers and excuses, its pattern-only words and the
/// share of words that have one of its forms but not the other (#1462). It reads the stored parse and the current Baseline's Guide, writes nothing and
/// runs no parser. A pattern is an "I don't care" signal: nothing here checks it against an oracle, and only a person's Disapproved reading stops it excusing a word.
/// </summary>
public static class GrammarDuplicationCommand
{
    /// <summary>Reads the report, one page of patterns.</summary>
    public static CommandOutcome<GrammarDuplicationResponse> Run(GrammarDuplicationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ReadPaging.Offset(request.Cursor, out var offset) is { } invalidCursor)
            return CommandOutcome<GrammarDuplicationResponse>.Refused(invalidCursor);
        if (request.Limit is { } asked && !ResultPaging.IsValid(offset, asked))
            return CommandOutcome<GrammarDuplicationResponse>.Refused(new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"Use a limit from 1 to {ResultPaging.MaxLimit}."));
        var whole = Measure(request.ProjectPath);
        if (!whole.Succeeded) return whole;
        var report = whole.Value!;
        GrammarDuplicationResponse Step(GrammarDuplicationResponse page) => request.NextStep is { } step ? page.WithNextStep(step) : page;
        // The report stays inside the read budget whatever --limit asks: --limit is the most rows, never more than fit.
        return CommandOutcome<GrammarDuplicationResponse>.Success(Step(ReadBudget.Fit(request.Limit ?? ResultPaging.MaxLimit,
            rows => report.Window(offset, rows), Step, reserve: ReadBudget.EnvelopeReserve)));
    }

    private static CommandOutcome<GrammarDuplicationResponse> Measure(string projectPath) =>
        ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<GrammarDuplicationResponse>.Refused(BaselineMissingRefusal.ForProject(projectPath)),
            (database, project) =>
            {
                var current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project, includeResolvedReadings: false, includeWordContext: false);
                if (!current.Succeeded) return CommandOutcome<GrammarDuplicationResponse>.Refused(current.Refusal!);
                var evidence = current.Value!;
                var (parse, missing) = GrammarProgressCommand.SelectionParse(database, project, evidence, null);
                if (parse is null)
                    return CommandOutcome<GrammarDuplicationResponse>.Refused(new Refusal(RefusalCodes.GrammarDuplicationNoParse, FailureReason.Refused, missing!));
                var statistics = DoubledWords.Measure(parse);
                return CommandOutcome<GrammarDuplicationResponse>.Success(new GrammarDuplicationResponse(GrammarDuplicationSchema.Id, evidence.ProjectName,
                    statistics.Counts, statistics.Patterns) { Parse = $"stored parse of the default Selection {parse.SelectionName}" });
            });
}
