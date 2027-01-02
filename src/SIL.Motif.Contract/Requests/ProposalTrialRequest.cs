namespace SIL.Motif.Contract.Requests;

/// <summary>Reads, exports or refreshes the saved Trial report of a Proposal.</summary>
/// <param name="ProjectPath">The known project whose paired store keeps the Trial.</param>
/// <param name="ProposalId">The Proposal whose Trial is read.</param>
/// <param name="JobId">The exact Trial job; leave out (with report) for the newest report. Exclusive with report.</param>
/// <param name="ReportId">The exact saved report. Exclusive with job.</param>
/// <param name="Latest">Read only the newest Trial job's identity; takes no other selector.</param>
/// <param name="Limit">Read mode only: the words each top list names, from 1 to 200 (default 5).</param>
/// <param name="Out">A JSON Lines file to write: the whole report as line 1, then the row lines.</param>
/// <param name="Select">With out: any comma-separated combination of report (line 1), rows (every row line), stopped (stopped lines only), gained (newly parsed wordforms) and lost (newly unparsed wordforms); default report,rows, or report with refresh_report. Or standalone: open (--expect-open list), doubled (--expect-gold-doubled template with empty reasons for undeclared words) or lost-readings (--expect-lost-reading template with empty reasons for undeclared causes).</param>
/// <param name="RefreshReport">Rebuild the report from the retained evidence and read the new report.</param>
/// <param name="ExpectLoss">With refresh: a file of declared losses, one word or word and analysis id per line.</param>
/// <param name="ExpectCapped">With refresh: a file of words expected to stop on a parser budget, one per line.</param>
/// <param name="ExpectDeclaredSets">With refresh: the digest of the declared word sets the Trial gated.</param>
/// <param name="ExpectGoldDoubled">With refresh: a file of word and reason lines for gold words allowed to gain a Reading.</param>
/// <param name="ExpectOpen">With refresh: a file of word and reason lines for approved or gold words meant to stay without a reading; written once with select open, reviewed, and given to every later Trial.</param>
/// <param name="ExpectWork">With refresh: why the change is meant to raise parser work above the limit.</param>
/// <param name="ExpectLostReading">With refresh: a file of word-or-cause and reason lines for gold words' lost readings.</param>
/// <param name="ExpectSplitListed">With refresh: why new second readings that split a listed word are accepted on this Trial.</param>
/// <param name="Force">With out: replace an existing file; an agent replaces only a file Motif wrote that is unchanged since.</param>
public sealed record ProposalTrialRequest(string ProjectPath, string ProposalId, string? JobId = null, string? ReportId = null,
    bool Latest = false, int? Limit = null, string? Out = null, string? Select = null, bool RefreshReport = false,
    string? ExpectLoss = null, string? ExpectDeclaredSets = null, string? ExpectGoldDoubled = null, bool Force = false,
    string? ExpectCapped = null, string? ExpectOpen = null, string? ExpectWork = null, string? ExpectLostReading = null,
    string? ExpectSplitListed = null)
{
    /// <summary>The bytes a read answer may hold before it is refused instead of cut.</summary>
    public const int BudgetBytes = 8192;

    /// <summary>The words each top list names unless a limit says otherwise.</summary>
    public const int DefaultLimit = 5;

    /// <summary>The longest lists a read may ask for.</summary>
    public const int MaxLimit = 200;
}
