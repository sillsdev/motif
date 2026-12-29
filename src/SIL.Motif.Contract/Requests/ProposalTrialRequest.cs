namespace SIL.Motif.Contract.Requests;

/// <summary>Reads, exports, checks or refreshes the saved Trial report of a Proposal.</summary>
/// <param name="ProjectPath">The known project whose paired store keeps the Trial.</param>
/// <param name="ProposalId">The Proposal whose Trial is read.</param>
/// <param name="JobId">The exact Trial job; leave out (with report) for the newest report. Exclusive with report.</param>
/// <param name="ReportId">The exact saved report. Exclusive with job.</param>
/// <param name="Latest">Read only the newest Trial job's identity; takes no other selector.</param>
/// <param name="Limit">Read mode only: the words each top list names, from 1 to 200 (default 5).</param>
/// <param name="Out">A JSON Lines file to write: the whole report as line 1, then the row lines, then the check line when a check was asked for.</param>
/// <param name="Select">With out: any comma-separated combination of report (line 1), rows (every row line) and stopped (stopped lines only); default report,rows, or report with refresh_report. Or open alone: every word with no reading that the report holds or excuses, in the form --expect-open reads.</param>
/// <param name="RefreshReport">Rebuild the report from the retained evidence and read the new report.</param>
/// <param name="ExpectLoss">With refresh: a file of declared losses, one word or word and analysis id per line.</param>
/// <param name="ExpectCapped">With refresh: a file of words expected to stop on a parser budget, one per line.</param>
/// <param name="ExpectDeclaredSets">With refresh: the digest of the declared word sets the Trial gated.</param>
/// <param name="ExpectRetired">Check: a manifest file of the Readings the change must retire.</param>
/// <param name="ExpectAdded">Check: a manifest file of the Readings the change must add.</param>
/// <param name="MaxDoubled">Check: the most doubled words allowed, counting every doubled word.</param>
/// <param name="MaxDoubledFrac">Check: the most doubled words allowed as a fraction from 0 to 1 of the words that parsed before, counting only doubled words not declared with expect-gold-doubled.</param>
/// <param name="ExpectGoldDoubled">Check, or with refresh a declaration: a file of word and reason lines for gold words allowed to gain a Reading.</param>
/// <param name="ExpectOpen">With refresh: a file of word and reason lines for approved or gold words meant to stay without a reading; written once with select open, reviewed, and given to every later Trial.</param>
/// <param name="ExpectWork">With refresh: why the change is meant to raise parser work above the limit.</param>
/// <param name="ExpectLostReading">With refresh: a file of word-or-cause and reason lines for gold words' lost readings.</param>
/// <param name="KeepCase">Check: compare words without folding case.</param>
/// <param name="Force">With out: replace an existing file; an agent replaces only a file Motif wrote that is unchanged since.</param>
/// <param name="WriteReceipt">Check: the file to write a receipt to when the check is green; an agent writes it only where --out may go, and replaces only a receipt Motif wrote.</param>
public sealed record ProposalTrialRequest(string ProjectPath, string ProposalId, string? JobId = null, string? ReportId = null,
    bool Latest = false, int? Limit = null, string? Out = null, string? Select = null, bool RefreshReport = false,
    string? ExpectLoss = null, string? ExpectDeclaredSets = null, string? ExpectRetired = null, string? ExpectAdded = null,
    long? MaxDoubled = null, double? MaxDoubledFrac = null, string? ExpectGoldDoubled = null, bool KeepCase = false,
    string? WriteReceipt = null, bool Force = false, string? ExpectCapped = null,
    string? ExpectOpen = null, string? ExpectWork = null, string? ExpectLostReading = null)
{
    /// <summary>The bytes a read or check answer may hold before it is refused instead of cut.</summary>
    public const int BudgetBytes = 8192;

    /// <summary>The words each top list names unless a limit says otherwise.</summary>
    public const int DefaultLimit = 5;

    /// <summary>Whether any check expectation was given.</summary>
    public bool AsksForCheck() => ExpectRetired is not null || ExpectAdded is not null || MaxDoubled is not null ||
        MaxDoubledFrac is not null || (ExpectGoldDoubled is not null && !RefreshReport);
}
