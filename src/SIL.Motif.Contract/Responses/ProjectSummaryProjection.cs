namespace SIL.Motif.Contract.Responses;

/// <summary>The <c>open</c> report: the identity of a project, its lexicon's size and the state of its Motif store.</summary>
public sealed record ProjectSummaryProjection(string ProjectName, int LexicalEntryCount)
{
    /// <summary>The current vernacular and analysis writing systems; fonts, labels and style sizes are in <c>writing-systems</c>.</summary>
    public IReadOnlyList<ProjectWritingSystem> WritingSystems { get; init; } = [];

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

/// <summary>One writing system in a project's current vernacular or analysis list, as <c>open</c> reports it.</summary>
/// <param name="Id">The writing-system tag.</param>
/// <param name="Kind">The list it belongs to; an id in both lists appears twice.</param>
/// <param name="Position">Its place in that list, counted from zero.</param>
/// <param name="IsDefault">True for the first writing system of its list.</param>
public sealed record ProjectWritingSystem(string Id, WritingSystemKind Kind, int Position, bool IsDefault);
