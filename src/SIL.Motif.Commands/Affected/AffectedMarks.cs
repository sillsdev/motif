using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Affected;

/// <summary>The kinds of object a marked screen can follow.</summary>
public enum MarkKind
{
    Root,
    Affix,
    CompoundRule,
    CompoundDefault,
    PhonRule,
    NaturalClass,
    Environment,
    Feature,
    Slot,
    Template,
    Category,
}

/// <summary>The wire names of <see cref="MarkKind"/>, as the marked screen reads them.</summary>
public static class MarkKinds
{
    /// <summary>The screen's name for <paramref name="kind"/>.</summary>
    public static string Wire(MarkKind kind) => kind switch
    {
        MarkKind.Root => "root",
        MarkKind.Affix => "affix",
        MarkKind.CompoundRule => "compound-rule",
        MarkKind.CompoundDefault => "compound-default",
        MarkKind.PhonRule => "phon-rule",
        MarkKind.NaturalClass => "natural-class",
        MarkKind.Environment => "environment",
        MarkKind.Feature => "feature",
        MarkKind.Slot => "slot",
        MarkKind.Template => "template",
        MarkKind.Category => "category",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

/// <summary>One object a marked screen names: its kind, its FieldWorks GUID (none for the default compounding rules) and whether it may be missing from the grammar being screened.</summary>
public sealed record MarkedObject(string Kind, string? Id, bool MayBeAbsent);

/// <summary>One named marked-screen query: the objects one operation changes, as each side's grammar holds them.</summary>
/// <param name="Name"><c>operationId/changed object guid</c>, unique within a Proposal.</param>
/// <param name="OperationId">The operation the query comes from.</param>
/// <param name="Before">The objects to screen the Baseline grammar with.</param>
/// <param name="After">The objects to screen the after-grammar with.</param>
public sealed record MarkQuery(string Name, string OperationId, IReadOnlyList<MarkedObject> Before, IReadOnlyList<MarkedObject> After);

/// <summary>What the marks make of one operation.</summary>
public enum OperationDisposition
{
    /// <summary>The operation names objects to screen with; it sends one query.</summary>
    Marked,

    /// <summary>The operation has no effect on any parse; it sends no query.</summary>
    Inert,

    /// <summary>The operation names words, which join the Affected Set without a screen.</summary>
    DirectWords,

    /// <summary>The operation cannot be bounded; the Affected Set is the whole corpus.</summary>
    Unmarkable,
}

/// <summary>The marks of one operation.</summary>
/// <param name="OperationId">The operation's id.</param>
/// <param name="Kind">The operation's kind.</param>
/// <param name="Disposition">What the marks make of it.</param>
/// <param name="Reason">Why it is inert or unmarkable; null for the other dispositions.</param>
/// <param name="Query">The query it sends; null unless <see cref="OperationDisposition.Marked"/>.</param>
/// <param name="Words">The words it names, NFD; empty unless <see cref="OperationDisposition.DirectWords"/>.</param>
/// <param name="WholeCorpusKind">The name after <c>unmarkable:</c> in the whole-corpus reason when the operation is unmarkable; null means its kind.</param>
public sealed record OperationMarks(string OperationId, string Kind, OperationDisposition Disposition, string? Reason,
    MarkQuery? Query, IReadOnlyList<string> Words, string? WholeCorpusKind = null);

/// <summary>
/// The objects a Proposal's operations change, as a marked screen names them. Marks are read from each side's own
/// grammar: the Baseline copy for the before screen and the after-grammar for the after screen, so an id is always one
/// the screened file holds. An object that one side lacks is marked there with <c>mayBeAbsent</c>.
/// </summary>
public sealed class AffectedMarks
{
    private const string StratumMoveReason =
        "stratum name: the Proposal changes the Strata setting or what a name it lists finds";

    internal AffectedMarks(IReadOnlyList<OperationMarks> operations) => Operations = operations;

    /// <summary>No operation and so no mark: the marks of a Trial that parses the whole corpus without asking a screen.</summary>
    public static AffectedMarks None => new([]);

    /// <summary>Every operation's marks, in the Proposal's order.</summary>
    public IReadOnlyList<OperationMarks> Operations { get; }

    /// <summary>The queries to send, one per marked operation.</summary>
    public IEnumerable<MarkQuery> Queries =>
        Operations.Where(op => op.Query is not null).Select(op => op.Query!).DistinctBy(query => query.Name, StringComparer.Ordinal);

    /// <summary>The operations that have no effect on a parse, each with its reason.</summary>
    public IEnumerable<OperationMarks> Inert => Operations.Where(op => op.Disposition == OperationDisposition.Inert);

    /// <summary>The operations that cannot be bounded; any one gives the whole corpus.</summary>
    public IEnumerable<OperationMarks> Unmarkable => Operations.Where(op => op.Disposition == OperationDisposition.Unmarkable);

    /// <summary>The words the operations name, NFD and distinct, which join the set without a screen.</summary>
    public IReadOnlyList<string> DirectWords =>
        [.. Operations.SelectMany(op => op.Words).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>One object as the screen reads it: <c>{kind, mayBeAbsent}</c> or <c>{kind, id, mayBeAbsent}</c>.</summary>
    internal static object WireObject(MarkedObject item) => item.Id is null
        ? new { kind = item.Kind, mayBeAbsent = item.MayBeAbsent }
        : new { kind = item.Kind, id = item.Id, mayBeAbsent = item.MayBeAbsent };

    /// <summary>The queries as the screen reads them for one side: <c>[{name, objects: [{kind, id, mayBeAbsent}]}]</c>.</summary>
    public string QueriesJson(bool after) => JsonSerializer.Serialize(Queries.Select(query => new
    {
        name = query.Name,
        objects = (after ? query.After : query.Before).Select(WireObject),
    }));

    /// <summary>
    /// Marks <paramref name="operations"/> (the Proposal's, and those of the prerequisites it needs) against the
    /// Baseline copy and the after-grammar. A kind with no rule is unmarkable.
    /// </summary>
    public static AffectedMarks Compute(IReadOnlyList<OperationEnvelope> operations, LcmCache before, LcmCache after)
    {
        if (StratumNames.Move(before, after))
            return new AffectedMarks([.. operations.Select(operation => new OperationMarks(operation.OperationId.Value,
                operation.Kind, OperationDisposition.Unmarkable, StratumMoveReason, null, []))]);

        var createdSenses = CreatedSenseMap.From(operations);
        OperationMarks[] Mark(bool keepNamedClasses)
        {
            var context = new MarkContext(before, after)
            {
                KeepNamedClasses = keepNamedClasses,
                CreatedSenses = createdSenses,
                StrataCanMove = false,
            };
            return [.. operations.Select(operation => MarkRules.Mark(operation, context))];
        }

        var marked = Mark(keepNamedClasses: false);
        // PanGloss judges a Proposal's environments together, so none may be split off into its own query.
        if (marked.Any(EnvironmentsOnly) && marked.Any(op => NamesAnEnvironment(op) && !EnvironmentsOnly(op)))
            marked = Mark(keepNamedClasses: true);
        return new AffectedMarks(MergeEnvironmentQueries(marked));
    }

    private static bool EnvironmentsOnly(OperationMarks op) => op.Query is { } query &&
        query.Before.Concat(query.After).All(item => item.Kind == MarkKinds.Wire(MarkKind.Environment));

    private static bool NamesAnEnvironment(OperationMarks op) => op.Query is { } query &&
        query.Before.Concat(query.After).Any(item => item.Kind == MarkKinds.Wire(MarkKind.Environment));

    // Environment-only marks share one query: PanGloss judges a query's environments jointly.
    private static IReadOnlyList<OperationMarks> MergeEnvironmentQueries(OperationMarks[] marked)
    {
        var group = marked.Where(EnvironmentsOnly).ToArray();
        if (group.Length < 2) return marked;
        static IReadOnlyList<MarkedObject> Union(IEnumerable<IReadOnlyList<MarkedObject>> sides) => [.. sides.SelectMany(side => side)
            .GroupBy(item => item.Id, StringComparer.Ordinal)
            .Select(items => new MarkedObject(MarkKinds.Wire(MarkKind.Environment), items.Key, items.All(item => item.MayBeAbsent)))
            .OrderBy(item => item.Id, StringComparer.Ordinal)];
        var first = group[0].Query!;
        var merged = new MarkQuery(first.OperationId + "/environments", first.OperationId,
            Union(group.Select(op => op.Query!.Before)), Union(group.Select(op => op.Query!.After)));
        return [.. marked.Select(op => EnvironmentsOnly(op) ? op with { Query = merged } : op)];
    }

    /// <summary>The objects an operation names: its target and created entity, placement neighbours, owner and every id in its payload.</summary>
    internal static IReadOnlyList<(Guid Id, bool Deep)> OperationObjects(OperationEnvelope operation)
    {
        var objects = new List<(Guid, bool)>();
        void Add(CanonicalId? id, bool deep) { if (id is { } value) objects.Add((value.ToGuid(), deep)); }
        Add(operation.Target, true);
        Add(operation.EntityId, true);
        Add(operation.Placement?.After, false);
        Add(operation.Placement?.Before, false);
        if (operation.After is { } after) CollectIds(after, objects, owner: true);
        return [.. objects.GroupBy(item => item.Item1).Select(group => (group.Key, group.Any(item => item.Item2)))];
    }

    private static void CollectIds(JsonElement element, List<(Guid, bool)> objects, bool owner)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String when CanonicalId.TryParse(element.GetString(), out var id):
                objects.Add((id.ToGuid(), false));
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (owner && property.Name == "owner" && property.Value.ValueKind == JsonValueKind.String &&
                        CanonicalId.TryParse(property.Value.GetString(), out var ownerId))
                        objects.Add((ownerId.ToGuid(), true));
                    else CollectIds(property.Value, objects, owner: false);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) CollectIds(item, objects, owner: false);
                break;
        }
    }
}
