using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>Cuts a stored Parsimony Report to the 8 KB read budget: header and counts whole, as many findings as fit, and the way to the rest.</summary>
public static class ParsimonyReportBudget
{
    /// <summary>
    /// The Report itself when it fits the budget; otherwise its header, run counts and the first findings that fit, with the number left out
    /// and the commands that read the whole Report to a file or page its findings.
    /// </summary>
    public static ParsimonyReportResponse Bound(ParsimonyReportResponse whole)
    {
        ArgumentNullException.ThrowIfNull(whole);
        if (ReadBudget.EmittedBytes(whole) <= ReadBudget.Bytes) return whole;
        return ReadBudget.Fit(Math.Max(1, whole.Findings.Count), count => Cut(whole, count));
    }

    /// <summary>The set itself when it fits the budget; otherwise every Report in it keeps the same number of findings, as many as fit together.</summary>
    public static ParsimonyReportSetResponse Bound(ParsimonyReportSetResponse whole)
    {
        ArgumentNullException.ThrowIfNull(whole);
        if (ReadBudget.EmittedBytes(whole) <= ReadBudget.Bytes) return whole;
        var most = Math.Max(1, whole.Reports.Max(report => report.Findings.Count));
        return ReadBudget.Fit(most, count => whole with { Reports = [.. whole.Reports.Select(report => Cut(report, count))] });
    }

    /// <summary>The outcome with its Report cut to the budget; a refusal passes through.</summary>
    public static CommandOutcome<ParsimonyReportResponse> Bound(CommandOutcome<ParsimonyReportResponse> outcome) =>
        outcome.Succeeded ? CommandOutcome<ParsimonyReportResponse>.Success(Bound(outcome.Value!)) : outcome;

    /// <summary>The outcome with its Report set cut to the budget; a refusal passes through.</summary>
    public static CommandOutcome<ParsimonyReportSetResponse> Bound(CommandOutcome<ParsimonyReportSetResponse> outcome) =>
        outcome.Succeeded ? CommandOutcome<ParsimonyReportSetResponse>.Success(Bound(outcome.Value!)) : outcome;

    private static ParsimonyReportResponse Cut(ParsimonyReportResponse whole, int count) => whole with
    {
        Findings = [.. whole.Findings.Take(count)],
        Text = "",
        DispositionProjection = null,
        Notes = [],
        NotesOmitted = whole.Notes.Count,
        FindingsTotal = whole.Findings.Count,
        FindingsOmitted = Math.Max(0, whole.Findings.Count - count),
        NextStep = $"Run 'parsimony show {whole.ReportId} --out <file>' for the whole Report, or 'parsimony view parsimony-active-findings --bundle {whole.Inputs.BundleId} --report {whole.ReportId} --limit 50' to page its findings.",
    };
}
