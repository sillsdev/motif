using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>Cuts a stored Parsimony Report to the 8 KB read budget: header and counts whole, as many findings as fit, and the way to the rest.</summary>
public static class ParsimonyReportBudget
{
    /// <summary>
    /// The answer to a finished wait: with <paramref name="outPath"/> every finding is written to that file and only the
    /// header and receipt are returned; otherwise the answer cut to the read budget, ending with <paramref name="next"/>.
    /// </summary>
    public static CommandOutcome<ParsimonyReportResponse> Deliver(CommandOutcome<ParsimonyReportResponse> read, string? outPath,
        bool force, string project, Actor actor, string next)
    {
        if (!read.Succeeded) return read;
        var whole = read.Value!;
        if (outPath is null) return CommandOutcome<ParsimonyReportResponse>.Success(Bound(whole, next));
        var written = OutFileGuard.WriteJson(outPath, force, whole, whole.Findings.Count, project, actor);
        return written.Refusal is not null ? CommandOutcome<ParsimonyReportResponse>.Refused(written.Refusal)
            : CommandOutcome<ParsimonyReportResponse>.Success(whole with
            {
                Findings = [], Text = "", MeasureRuns = [], DispositionProjection = null, Notes = [], Out = written.Receipt,
            });
    }

    /// <summary>As <see cref="Deliver(CommandOutcome{ParsimonyReportResponse}, string?, bool, string, Actor, string)"/>, for a set of Reports.</summary>
    public static CommandOutcome<ParsimonyReportSetResponse> Deliver(CommandOutcome<ParsimonyReportSetResponse> read, string? outPath,
        bool force, string project, Actor actor, string next)
    {
        if (!read.Succeeded) return read;
        var whole = read.Value!;
        if (outPath is null) return CommandOutcome<ParsimonyReportSetResponse>.Success(Bound(whole, next));
        var written = OutFileGuard.WriteJson(outPath, force, whole, whole.Reports.Sum(report => report.Findings.Count), project, actor);
        return written.Refusal is not null ? CommandOutcome<ParsimonyReportSetResponse>.Refused(written.Refusal)
            : CommandOutcome<ParsimonyReportSetResponse>.Success(whole with { Reports = [], Out = written.Receipt });
    }

    // A Report over the budget keeps the findings that fit; next says how to read the rest.
    internal static ParsimonyReportResponse Bound(ParsimonyReportResponse whole, string next)
    {
        ArgumentNullException.ThrowIfNull(whole);
        if (ReadBudget.EmittedBytes(whole) <= ReadBudget.Bytes) return whole;
        return ReadBudget.Fit(Math.Max(1, whole.Findings.Count), count => Cut(whole, count, next));
    }

    // Every Report of an over-budget set keeps the same number of findings.
    internal static ParsimonyReportSetResponse Bound(ParsimonyReportSetResponse whole, string next)
    {
        ArgumentNullException.ThrowIfNull(whole);
        if (ReadBudget.EmittedBytes(whole) <= ReadBudget.Bytes) return whole;
        var most = Math.Max(1, whole.Reports.Max(report => report.Findings.Count));
        return ReadBudget.Fit(most, count => whole with { Reports = [.. whole.Reports.Select(report => Cut(report, count, next))] });
    }

    private static ParsimonyReportResponse Cut(ParsimonyReportResponse whole, int count, string next) => whole with
    {
        Findings = [.. whole.Findings.Take(count)],
        Text = "",
        DispositionProjection = null,
        Notes = [],
        NotesOmitted = whole.Notes.Count,
        FindingsTotal = whole.Findings.Count,
        FindingsOmitted = Math.Max(0, whole.Findings.Count - count),
        NextStep = "Only the findings that fit the read budget are listed here; the counts are for the whole Report. " + next,
    };
}
