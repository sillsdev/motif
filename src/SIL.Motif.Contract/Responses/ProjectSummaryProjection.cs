namespace SIL.Motif.Contract.Responses;

/// <summary>The <c>open</c> report: the identity of a project, its lexicon's size and the state of its Motif store.</summary>
public sealed record ProjectSummaryProjection(string ProjectName, int LexicalEntryCount)
{
    public IReadOnlyList<WritingSystemDisplay> WritingSystems { get; init; } = [];

    /// <summary>What <c>open</c> found or did to the project's Motif store.</summary>
    public StoreOpenState Store { get; init; } = new(StoreOpenState.Absent);
}

/// <summary>The state of a project's Motif store after <c>open</c>.</summary>
/// <param name="State"><c>absent</c> (no store yet; nothing created), <c>current</c> (already at the current schema) or <c>upgraded</c>.</param>
/// <param name="FromSchema">The schema the store was at before an upgrade; only when <paramref name="State"/> is <c>upgraded</c>.</param>
/// <param name="ToSchema">The schema the store is at now; absent when there is no store.</param>
/// <param name="BackupDirectory">The backup taken before an upgrade, which <c>store restore</c> takes.</param>
/// <param name="ReportPath">The <c>upgrade.json</c> beside the store describing what the upgrade carried and dropped.</param>
public sealed record StoreOpenState(
    string State, int? FromSchema = null, int? ToSchema = null, string? BackupDirectory = null, string? ReportPath = null)
{
    /// <summary>No store exists beside the project yet.</summary>
    public const string Absent = "absent";

    /// <summary>The store was already at the current schema.</summary>
    public const string Current = "current";

    /// <summary>The store was older and <c>open</c> upgraded it.</summary>
    public const string Upgraded = "upgraded";
}
