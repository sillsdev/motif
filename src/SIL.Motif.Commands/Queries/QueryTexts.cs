using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The Texts a query over the project's Texts reads: the ones <c>--in texts:&lt;guids&gt;</c> names, else the default
/// Selection's effective set (<see cref="SelectionTexts.Effective"/>: its included Texts, then its exclusions), else every
/// Text when no default is saved or the default has neither list. One resolver, so a query and an Assess count the same Texts.
/// </summary>
internal sealed record QueryTexts(IReadOnlySet<Guid>? Ids, string From, string? Selection, IReadOnlyList<Guid> Named)
{
    /// <summary>The default Selection saved for the project, or null when none is.</summary>
    internal static NamedSelectionRecord? ReadDefault(string projectPath) =>
        ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<DefaultHolder>.Success(new DefaultHolder(null)),
            (database, _) => CommandOutcome<DefaultHolder>.Success(new DefaultHolder(new NamedSelectionRepository(database).GetDefault())))
            .Value?.Saved;

    private sealed record DefaultHolder(NamedSelectionRecord? Saved);

    /// <summary>
    /// Resolves the Texts to read from <paramref name="cache"/>. <paramref name="explicitIds"/> overrides the default;
    /// a GUID that is no Text of the project is refused with <c>query.text-not-found</c>.
    /// </summary>
    internal static CommandOutcome<QueryTexts> Resolve(LcmCache cache, string projectPath, NamedSelectionRecord? saved, IReadOnlyList<Guid>? explicitIds)
    {
        var all = cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances().Select(text => text.Guid).ToHashSet();
        var counted = CountedTexts.All(cache).Select(text => text.Guid).ToHashSet();
        if (explicitIds is { Count: > 0 })
        {
            var ordered = explicitIds.Distinct().OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToArray();
            return Missing(ordered, all, "--in texts:", projectPath) is { } refusal ? CommandOutcome<QueryTexts>.Refused(refusal)
                : CommandOutcome<QueryTexts>.Success(new QueryTexts(ordered.ToHashSet(), "explicit", null, ordered));
        }
        if (saved is null || saved.TextIds.Count == 0 && saved.ExcludedTextIds.Count == 0)
            return CommandOutcome<QueryTexts>.Success(new QueryTexts(null, "all", saved?.Name, [.. counted.OrderBy(id => id.ToString("D"), StringComparer.Ordinal)]));
        var effective = saved.EffectiveTextIds(() => counted);
        return Missing(saved.TextIds.Where(id => !saved.ExcludedTextIds.Contains(id)), all, $"The default Selection '{saved.Name}' names ", projectPath) is { } stale
            ? CommandOutcome<QueryTexts>.Refused(stale)
            : CommandOutcome<QueryTexts>.Success(new QueryTexts(effective.ToHashSet(), "default-selection", saved.Name, effective));
    }

    private static Refusal? Missing(IEnumerable<Guid> ids, IReadOnlySet<Guid> all, string who, string projectPath)
    {
        var missing = ids.FirstOrDefault(id => !all.Contains(id));
        if (missing == Guid.Empty) return null;
        return new Refusal(RefusalCodes.QueryTextNotFound, FailureReason.InvalidArgument,
            $"{who}{missing:D}, which is not a Text of this project. Use an id that `motif texts list` shows.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["textId"] = missing.ToString("D"), ["project"] = projectPath });
    }

    /// <summary>The header block that names the set a query read.</summary>
    internal JsonObject Header() => new()
    {
        ["from"] = From,
        ["selection"] = Selection,
        ["count"] = Named.Count,
        ["ids"] = new JsonArray([.. Named.Select(id => (JsonNode?)JsonValue.Create(id.ToString("D")))]),
    };
}
