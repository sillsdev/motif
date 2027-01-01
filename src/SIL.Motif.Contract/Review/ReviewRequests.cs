namespace SIL.Motif.Contract.Review;

/// <summary>A stable identity for one explicitly produced review report.</summary>
public readonly record struct ReviewReportId
{
    /// <summary>Creates an opaque report identity.</summary>
    public ReviewReportId(string value) => Value = !string.IsNullOrWhiteSpace(value)
        ? value : throw new ArgumentException("A report id is required.", nameof(value));

    /// <summary>The report identity as stored.</summary>
    public string Value { get; }
}

/// <summary>The stored report to read and the requested disclosure and selectors.</summary>
/// <param name="ProjectKey">The project that owns the Trial.</param>
/// <param name="ProposalId">The Proposal ID.</param>
/// <param name="JobId">Exact Trial job to resume or read; with no job id a read shows the gate Trial.</param>
/// <param name="ReportId">Exact stored report to read.</param>
/// <param name="Latest">Read the newest Trial job of any kind, including a word-list Trial, and its report identity when available.</param>
/// <param name="Detail">Report disclosure level.</param>
/// <param name="Section">Report section to read.</param>
/// <param name="Set">Review set to select.</param>
/// <param name="Outcome">Include only rows with this outcome.</param>
/// <param name="Flag">Include only rows with this Review flag.</param>
/// <param name="Filter">Filter full-detail rows.</param>
/// <param name="Word">Select one reported word.</param>
/// <param name="Case">Select one reported case.</param>
/// <param name="Trace">Read a trace for the selected word or case.</param>
/// <param name="Side">Select the before or after readings.</param>
/// <param name="Cursor">Continuation from the same report and filters. On a summary read it continues the retirement signature rows.</param>
/// <param name="Limit">Page items (default 50), and with it the words a gate, loss or regression list names (MCP default 5; the CLI lists them whole unless this is given).</param>
public sealed record ReviewReadRequest(
    string ProjectKey, string ProposalId, string? JobId = null, string? ReportId = null,
    DetailLevel? Detail = null, string? Section = null, string? Set = null, string? Outcome = null,
    ReviewFlagId? Flag = null, string? Filter = null, string? Word = null, string? Case = null,
    bool Trace = false, Side? Side = null, string? Cursor = null, int? Limit = null, bool Latest = false)
{
    /// <summary>Maximum UTF-8 bytes for the compact live identity response, including its success envelope.</summary>
    public const int LatestMaximumUtf8Bytes = 2048;

    /// <summary>Minimum page size for a stored report read.</summary>
    public const int MinimumPageSize = 1;

    /// <summary>Maximum page size for a stored report read.</summary>
    public const int MaximumPageSize = 200;

    /// <summary>Returns an argument problem before a stored read or diagnostic can do work.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ProjectKey) || string.IsNullOrWhiteSpace(ProposalId)) return "project and proposal are required";
        if (new[] { JobId, ReportId, Section, Set, Outcome, Filter, Word, Case, Cursor }
            .Any(value => value is not null && string.IsNullOrWhiteSpace(value))) return "selectors cannot be blank";
        if ((Detail.HasValue && !Enum.IsDefined(Detail.Value)) || (Flag.HasValue && !Enum.IsDefined(Flag.Value)) ||
            (Side.HasValue && !Enum.IsDefined(Side.Value))) return "unknown enum value";
        if (Section is not null and not ("wordforms" or "sampled-tokens" or "paradigm-cells" or "controls" or
            "negative-controls" or "warnings" or "parsimony" or "incomplete" or "effects" or "evidence" or
            "readings" or "expectations" or "sources" or "memberships"))
            return "unknown section";
        if (Section is "readings" or "expectations" or "sources" or "memberships")
        {
            if (Word is null && Case is null) return "child section requires a word or case";
            if (Trace) return "child section cannot select a trace";
        }
        if (JobId is not null && ReportId is not null) return "job and report are exclusive";
        if (Latest && (JobId is not null || ReportId is not null || Detail is not null || Section is not null ||
            Set is not null || Outcome is not null || Flag is not null || Filter is not null || Word is not null ||
            Case is not null || Trace || Side is not null || Cursor is not null || Limit is not null))
            return "latest selects only the newest Trial job and cannot use report selectors";
        if (Word is not null && Case is not null) return "word and case are exclusive";
        if (Trace && Word is null && Case is null) return "trace requires a word or case";
        if (!Trace && Cursor is not null && (Word is not null || Case is not null) &&
            Section is not ("readings" or "expectations" or "sources" or "memberships"))
            return "case continuation requires a child section";
        if (Side is not null && Word is null && Case is null) return "side requires a word or case";
        if (!Trace && Side is not null && Section is not null and not "readings") return "side only filters readings";
        if ((Word is not null || Case is not null || Trace) && Detail is not null and not DetailLevel.Full)
            return "word, case and trace require full detail";
        if ((Filter is not null || Outcome is not null || Flag is not null) &&
            EffectiveDetail != DetailLevel.Full) return "list filters require full detail";
        if (Cursor is not null && EffectiveDetail != DetailLevel.Full && !SIL.Motif.Contract.Responses.ResultPaging.TryOffset(Cursor, out _))
            return "cursor must be the nextCursor a previous page returned";
        if (Limit is < MinimumPageSize or > MaximumPageSize) return "limit must be between 1 and 200";
        if (Filter is not null and not ("all" or "changed" or "unchanged" or "review" or "incomplete"))
            return "unknown filter";
        return null;
    }

    /// <summary>The disclosure selected by explicit detail or the request's selectors.</summary>
    public DetailLevel EffectiveDetail => Detail ?? (Word is not null || Case is not null || Trace
        ? DetailLevel.Full : Section is not null ? DetailLevel.Failures : DetailLevel.Summary);

    /// <summary>The trace side defaults to the candidate when no side was selected.</summary>
    public Side? EffectiveSide => Trace && Side is null ? global::SIL.Motif.Contract.Review.Side.After : Side;
}

/// <summary>
/// An explicit production of a report from a Trial's retained evidence, with no new parse. <paramref name="ExpectedLosses"/>,
/// <paramref name="ExpectedGoldDoubled"/>, <paramref name="ExpectedCapped"/> and <paramref name="ExpectedOpen"/> are the lines <paramref name="DeclaredBy"/> now
/// declares; the report keeps them with what earlier productions declared, and its gate excuses only those words.
/// A non-null <paramref name="ExpectedDeclaredSets"/> must equal the digest of the word sets the Trial gated, or the production is refused.
/// </summary>
public sealed record ReviewProduceRequest(string ProjectKey, string ProposalId, string? JobId, string? ReportId,
    IReadOnlyList<string>? ExpectedLosses = null, string? ExpectedDeclaredSets = null,
    IReadOnlyList<string>? ExpectedGoldDoubled = null, IReadOnlyList<string>? ExpectedCapped = null, string? DeclaredBy = null,
    IReadOnlyList<string>? ExpectedOpen = null, string? ExpectedWork = null,
    IReadOnlyList<string>? ExpectedLostReadings = null, string? ExpectedSplitListed = null)
{
    /// <summary>Returns a selection problem before production starts.</summary>
    public string? Validate() => string.IsNullOrWhiteSpace(ProjectKey) || string.IsNullOrWhiteSpace(ProposalId)
        ? "project and proposal are required" : JobId is not null && ReportId is not null
            ? "job and report are exclusive" : null;
}

/// <summary>One indexed page in an immutable report.</summary>
public sealed record ReviewPageRequest(
    string ProjectKey, ReviewReportId ReportId, string Section, string? Set = null, string? Outcome = null,
    ReviewFlagId? Flag = null, string? Filter = null, string? Cursor = null, int Limit = 50)
{
    /// <summary>Returns a selection problem before a page is read.</summary>
    public string? Validate() => string.IsNullOrWhiteSpace(ProjectKey) || string.IsNullOrWhiteSpace(ReportId.Value) ||
        string.IsNullOrWhiteSpace(Section) ? "project, report and section are required" : Limit is < 1 or > 200
        ? "limit must be between 1 and 200" : Flag.HasValue && !Enum.IsDefined(Flag.Value)
        ? "unknown flag" : Filter is not null and not ("all" or "changed" or "unchanged" or "review" or "incomplete")
        ? "unknown filter" : null;
}

/// <summary>One explicit diagnostic trace bound to a report and case.</summary>
public sealed record ReviewTraceRequest(string ProjectKey, ReviewReportId ReportId, string CaseKey, Side Side,
    string? Cursor = null, int Limit = 50)
{
    /// <summary>Returns a selection problem before a trace is read or produced.</summary>
    public string? Validate() => string.IsNullOrWhiteSpace(ProjectKey) || string.IsNullOrWhiteSpace(ReportId.Value) ||
        string.IsNullOrWhiteSpace(CaseKey) ? "project, report and case are required" : !Enum.IsDefined(Side)
        ? "unknown side" : Limit is < 1 or > 200 ? "limit must be between 1 and 200" : null;
}
