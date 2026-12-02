using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>The operation kind that merges one sense into another sense of the same owner, as LibLCM's sense merge does.</summary>
public static class LexSenseMergeOperationKinds
{
    /// <summary>Merges the targeted sense into the sense named by <c>into</c>; the targeted sense ceases to exist.</summary>
    public const string Merge = "lexical/lexSense/merge";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Merge);
        OperationHandlerRegistry.Register(Merge, LexSenseMergeHandler.Instance);
        OperationSlotRegistry.RegisterMany(Merge, operation =>
        {
            var sense = OperationSlotRegistry.Target(operation);
            var payload = LexSenseMergePayload.Parse(OperationSlotRegistry.After(operation));
            var member = OperationSlotRegistry.MemberKey(sense);
            return
            [
                new OperationSlot(sense, null),
                new OperationSlot(payload.Into, "$mergedSenses", member),
                new OperationSlot(payload.Owner, payload.TopLevel ? SnapshotFields.LexEntrySenses : SnapshotFields.LexSenseSubsenses, member),
            ];
        });
    }
#pragma warning restore CA2255
}

/// <summary>The closed payload of a sense merge.</summary>
/// <param name="Owner">The entry (top-level senses) or parent sense (sub-senses) that owns both senses once the Proposal's earlier steps ran; a different owner makes the Draft stale.</param>
/// <param name="TopLevel">True when <paramref name="Owner"/> is an entry.</param>
/// <param name="Into">The sense that survives and takes the merged sense's references and sub-senses.</param>
/// <param name="Force">Whether senses that are not true duplicates are merged anyway, with every difference listed in the Dry Run.</param>
public sealed record LexSenseMergePayload(CanonicalId Owner, bool TopLevel, CanonicalId Into, bool Force)
{
    /// <summary>Parses the closed payload, refusing any other property.</summary>
    public static LexSenseMergePayload Parse(JsonElement after)
    {
        const string kind = LexSenseMergeOperationKinds.Merge;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["owner", "topLevel", "into", "force"], kind);
        return new LexSenseMergePayload(
            CanonicalId.FromGuid(ClosedPayloadParsing.GetRequiredCanonicalId(after, "owner", kind).ToGuid()),
            ClosedPayloadParsing.GetRequiredBoolean(after, "topLevel", kind),
            CanonicalId.FromGuid(ClosedPayloadParsing.GetRequiredCanonicalId(after, "into", kind).ToGuid()),
            ClosedPayloadParsing.GetRequiredBoolean(after, "force", kind));
    }
}

/// <summary>What makes two senses true duplicates, and the checks a sense merge needs.</summary>
internal static class LexSenseMerging
{
    private const string Kind = LexSenseMergeOperationKinds.Merge;
    private static readonly string[] DuplicateTextFields = ["Gloss", "Definition"];

    /// <summary>Throws when the senses cannot be merged at all: the same sense, different owners, or one inside the other.</summary>
    internal static void InspectPair(ILexSense merged, ILexSense survivor)
    {
        if (merged.Guid == survivor.Guid)
            throw new InvalidOperationException($"'{Kind}' refuses {Name(merged)}: a sense cannot be merged into itself.");
        if (merged.Owner.Guid != survivor.Owner.Guid)
            throw new InvalidOperationException(
                $"'{Kind}' refuses {Name(merged)}: {Name(survivor)} belongs to a different owner, and only senses of one owner merge.");
    }

    /// <summary>The fields that keep two senses from being true duplicates: the analysis, the gloss and the definition.</summary>
    internal static IReadOnlyList<string> Differences(ILexSense merged, ILexSense survivor)
    {
        var differences = new List<string>();
        if (!SameAnalysis(merged.MorphoSyntaxAnalysisRA, survivor.MorphoSyntaxAnalysisRA))
            differences.Add($"MorphoSyntaxAnalysis ({Msa(merged.MorphoSyntaxAnalysisRA)} versus {Msa(survivor.MorphoSyntaxAnalysisRA)})");
        var left = LexEntryMerging.TextFields(merged);
        var right = LexEntryMerging.TextFields(survivor);
        foreach (var field in DuplicateTextFields)
            differences.AddRange(TextDifferences(field, left, right));
        return differences;
    }

    /// <summary>The other text fields that differ; the merge joins them without losing either text.</summary>
    internal static IReadOnlyList<string> JoinedFields(ILexSense merged, ILexSense survivor)
    {
        var left = LexEntryMerging.TextFields(merged);
        var right = LexEntryMerging.TextFields(survivor);
        return [.. left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(field => !DuplicateTextFields.Contains(field, StringComparer.Ordinal) &&
                TextDifferences(field, left, right).Any())];
    }

    /// <summary>The refusal that names every field that differs, unless the senses are duplicates or the merge is forced.</summary>
    internal static void RequireDuplicates(ILexSense merged, ILexSense survivor, bool force)
    {
        var differences = Differences(merged, survivor);
        if (differences.Count == 0 || force) return;
        throw new InvalidOperationException(
            $"'{Kind}' refuses {Name(merged)} into {Name(survivor)}: they are not duplicate senses; these fields differ: " +
            string.Join("; ", differences) + ". Edit them to match, or merge anyway with force, which lists every difference in the Dry Run.");
    }

    /// <summary>Whether two analyses are the same one: the same object, or LibLCM's <c>EqualsMsa</c> says so.</summary>
    internal static bool SameAnalysis(IMoMorphSynAnalysis? left, IMoMorphSynAnalysis? right) =>
        left is null || right is null ? left is null && right is null
            : left.Guid == right.Guid || (left.ClassID == right.ClassID && left.EqualsMsa(right));

    internal static string Name(ILexSense sense) =>
        $"the sense '{SenseRemoval.Gloss(sense)}' of '{SenseRemoval.EntryOf(sense)?.HeadWord?.Text}' ({CanonicalId.FromGuid(sense.Guid).Value})";

    private static string Msa(IMoMorphSynAnalysis? msa) =>
        msa is null ? "none" : $"{msa.ClassName} {CanonicalId.FromGuid(msa.Guid).Value} {msa.InterlinearAbbr}";

    private static IEnumerable<string> TextDifferences(string field,
        SortedDictionary<string, SortedDictionary<string, string>> left, SortedDictionary<string, SortedDictionary<string, string>> right)
    {
        left.TryGetValue(field, out var a);
        right.TryGetValue(field, out var b);
        a ??= [];
        b ??= [];
        foreach (var ws in a.Keys.Concat(b.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            a.TryGetValue(ws, out var x);
            b.TryGetValue(ws, out var y);
            if (!string.Equals(x, y, StringComparison.Ordinal))
                yield return $"{field}{(ws.Length == 0 ? "" : $" [{ws}]")} ('{x}' versus '{y}')";
        }
    }

    /// <summary>The recorded before-state of both senses and what the merge does.</summary>
    internal static JsonElement Preview(ILexSense merged, ILexSense survivor, bool force)
    {
        object Side(ILexSense sense) => new
        {
            id = CanonicalId.FromGuid(sense.Guid).Value,
            entry = SenseRemoval.EntryOf(sense)?.HeadWord?.Text,
            gloss = RemovalPreview.AllWritingSystems(sense.Cache, sense.Gloss),
            definition = RemovalPreview.AllWritingSystems(sense.Cache, sense.Definition),
            analysis = sense.MorphoSyntaxAnalysisRA is { } msa ? CanonicalId.FromGuid(msa.Guid).Value : null,
            subsenses = sense.SensesOS.Count,
            examples = sense.ExamplesOS.Count,
        };
        var differs = Differences(merged, survivor);
        return JsonSerializer.SerializeToElement(new
        {
            mergedSense = Side(merged),
            intoSense = Side(survivor),
            duplicate = differs.Count == 0,
            forced = force && differs.Count != 0,
            differs,
            joinedTextFields = JoinedFields(merged, survivor),
            outcome = "one sense: the merged sense's sub-senses, examples, pictures and references are added to the surviving sense, " +
                "every reference to the merged sense points at the surviving sense, and text fields that differ are joined without losing either text",
            reversal = "createSenses with the merged sense's id, then recreate its content from the ids and text listed here and repoint the references",
        });
    }
}

/// <summary>Merges a sense into another sense of the same owner with LibLCM's own sense merge.</summary>
internal sealed class LexSenseMergeHandler : IOperationHandler
{
    internal static readonly LexSenseMergeHandler Instance = new();
    private const string Kind = LexSenseMergeOperationKinds.Merge;

    private LexSenseMergeHandler()
    {
    }

    public ExpectedEffect ApplyAndCaptureEffect(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (id, merged, survivor, payload) = Resolve(cache, operation);
        LexSenseMerging.InspectPair(merged, survivor);
        if (merged.AllSenses.Any(sense => sense.Guid == survivor.Guid) || survivor.AllSenses.Any(sense => sense.Guid == merged.Guid))
            throw new InvalidOperationException($"'{Kind}' refuses {LexSenseMerging.Name(merged)}: one sense lies inside the other.");
        LexSenseMerging.RequireDuplicates(merged, survivor, payload.Force);
        var owner = merged.Owner;
        if (owner.Guid != payload.Owner.ToGuid() || (owner is ILexEntry) != payload.TopLevel)
            throw new InvalidOperationException($"'{Kind}' names an owner the senses no longer have; recompute the Draft.");
        var before = Membership(owner);
        var preview = LexSenseMerging.Preview(merged, survivor, payload.Force);
        touchedTargets.Add(id);
        touchedTargets.Add(payload.Into);
        touchedTargets.AddRange(merged.AllOwnedObjects.Select(item => CanonicalId.FromGuid(item.Guid)));
        var entry = SenseRemoval.EntryOf(merged)!;
        survivor.MergeObject(merged, true);
        var recorded = Record(entry, id, payload.Into);
        return new ExpectedEffect(payload.Owner, Field(payload), before, Membership(owner), preview) { Recorded = recorded };
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (_, merged, survivor, payload) = Resolve(cache, operation);
        var owner = cache.ServiceLocator.ObjectRepository.GetObject(payload.Owner.ToGuid());
        var current = Membership(owner);
        return new ExpectedEffect(payload.Owner, Field(payload), current, current,
            LexSenseMerging.Preview(merged, survivor, payload.Force));
    }

    private static JsonElement Record(ILexEntry entry, CanonicalId merged, CanonicalId survivor)
    {
        var id = CanonicalId.FromGuid(entry.Guid).Value;
        return JsonSerializer.SerializeToElement(new
        {
            entry = id,
            into = id,
            msas = new Dictionary<string, string>(),
            allomorphs = new Dictionary<string, string>(),
            senses = new Dictionary<string, string> { [merged.Value] = survivor.Value },
        });
    }

    private static string Field(LexSenseMergePayload payload) =>
        payload.TopLevel ? SnapshotFields.LexEntrySenses : SnapshotFields.LexSenseSubsenses;

    private static (CanonicalId Id, ILexSense Merged, ILexSense Survivor, LexSenseMergePayload Payload) Resolve(
        LcmCache cache, OperationEnvelope operation)
    {
        var payload = LexSenseMergePayload.Parse(
            operation.After ?? throw new ContractParseException($"'{Kind}' operation requires 'after'."));
        var (id, merged) = TargetResolution.Resolve<ILexSense>(cache, operation, Kind);
        var survivor = cache.ServiceLocator.ObjectRepository.TryGetObject(payload.Into.ToGuid(), out var found)
            ? found as ILexSense : null;
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(payload.Owner.ToGuid(), out _))
            throw new InvalidOperationException($"'{Kind}' names an owner that is not in this project; recompute the Draft.");
        return (id, merged, survivor ?? throw new InvalidOperationException(
            $"'{Kind}' names the surviving sense '{payload.Into.Value}', which is not a sense in this project; recompute the Draft."), payload);
    }

    private static Dictionary<string, string> Membership(ICmObject owner)
    {
        var senses = owner switch
        {
            ILexEntry entry => entry.SensesOS.Cast<ICmObject>().ToArray(),
            ILexSense parent => parent.SensesOS.Cast<ICmObject>().ToArray(),
            _ => [],
        };
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < senses.Length; i++)
            result[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = CanonicalId.FromGuid(senses[i].Guid).Value;
        return result;
    }
}
