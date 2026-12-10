using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Mcp;

/// <summary>
/// The Source and Current reads, with descriptions from Help and field text from request documentation.
/// AI edits of a Source are composer steps in a named Draft.
/// </summary>
internal static class SourceTools
{
    private static readonly IReadOnlyDictionary<string, string?> SourcesFields = new Dictionary<string, string?>
    {
        ["Id"] = "id", ["Ref"] = "ref", ["All"] = "include_removed", ["Limit"] = "limit", ["Cursor"] = "cursor", ["Source"] = null, ["ExpectedBaseline"] = null,
    };

    private static readonly IReadOnlyDictionary<string, string?> CurrentFields = new Dictionary<string, string?>
    {
        ["Source"] = "source", ["ExpectedBaseline"] = null,
    };

    public static IReadOnlyList<AgentTool> All { get; } =
    [
        new("motif_sources", string.Empty, SIL.Motif.Commands.Catalog.AgentClass.Read,
            Schema.Object(("id", Schema.String("One Source id, such as WEB. Omit to list every Source."), false),
                ("ref", Schema.String("A chapter such as MAT 5. Adds a place to each Source: InContext, Current or Later."), false),
                ("include_removed", Schema.Boolean("Also list Removed Sources."), false),
                ("limit", Schema.Integer("Sources in a page of the list, or Documents in a page of one Source's corpus. Leave it out and the page fills the 8 KB read budget and names the total.", 1, 200), false),
                ("cursor", Schema.String("Opaque cursor from a previous response's nextCursor; omit for the first page."), false)),
            true, true, false, true,
            (c, a, ct) => Task.FromResult(Sources(c.ProjectPath, a.Optional("id"), a.Optional("ref"), a.Flag("include_removed"), a.OptionalInt("limit"), a.Optional("cursor"))))
        { Requests = [typeof(SourceListRequest), typeof(SourceShowRequest), typeof(SourceWhereRequest)], FieldNames = SourcesFields },

        CatalogTools.Create(SIL.Motif.Commands.Catalog.CommandCatalog.All.Single(command => command.RequestType == typeof(SourcePassageRequest))),

        new("motif_current", string.Empty, SIL.Motif.Commands.Catalog.AgentClass.Read,
            Schema.Object(("source", Schema.String("One Source id. Omit for the Current chapter of every Source."), false)),
            true, true, false, true,
            (c, a, ct) => Task.FromResult(ToolOutcome.From(SourceQuery.CurrentGet(new CurrentGetRequest(c.ProjectPath, a.Optional("source"))))))
        { Requests = [typeof(CurrentGetRequest)], FieldNames = CurrentFields },
    ];

    /// <summary>One list shape for every request: the Sources, each with a place when a chapter was asked.</summary>
    internal static ToolOutcome Sources(string project, string? id, string? chapter, bool all, int? limit = null, string? cursor = null)
    {
        var read = id is null
            ? SourceQuery.List(new SourceListRequest(project, all, null, limit, cursor))
            : Single(SourceQuery.Show(new SourceShowRequest(project, id, null, limit, cursor)));
        if (!read.Succeeded || chapter is null) return ToolOutcome.From(read);
        var where = SourceQuery.WhereAll(new SourceWhereRequest(project, chapter, id));
        if (!where.Succeeded) return ToolOutcome.Refused(where.Refusal!);
        var places = where.Value!.Places.ToDictionary(place => place.Source, StringComparer.OrdinalIgnoreCase);
        var rows = read.Value!.Sources.Select(row => places.TryGetValue(row.Id, out var place)
            ? row with { Place = place.Place, Error = row.Error ?? place.Error } : row).ToArray();
        return ToolOutcome.From(CommandOutcome<SourceListResponse>.Success(read.Value with { Sources = rows }));
    }

    private static CommandOutcome<SourceListResponse> Single(CommandOutcome<SourceShowResponse> shown) =>
        shown.Succeeded
            ? CommandOutcome<SourceListResponse>.Success(new([shown.Value!.Source])
                { Baseline = shown.Value.Baseline, IsStale = shown.Value.IsStale, Corpus = shown.Value.Corpus,
                  Total = shown.Value.Total, NextCursor = shown.Value.NextCursor, NotShown = shown.Value.NotShown, NextStep = shown.Value.NextStep })
            : CommandOutcome<SourceListResponse>.Refused(shown.Refusal!);
}
