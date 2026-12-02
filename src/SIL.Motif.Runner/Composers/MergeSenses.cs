using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Merges one sense into another sense of the same owner.</summary>
/// <param name="Sense">The sense that is merged and ceases to exist.</param>
/// <param name="Into">The sense that survives.</param>
/// <param name="Force">Merge senses that are not true duplicates anyway; the Dry Run lists every field that differs.</param>
public sealed record MergeSensesIntent(CanonicalId Sense, CanonicalId Into, bool Force = false);

/// <summary>Parses the closed JSON intent for merging two senses.</summary>
public static class MergeSensesIntentParser
{
    /// <summary>Reads both senses, which are required, and the optional <c>force</c>.</summary>
    public static MergeSensesIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "MergeSenses", "sense", "into", "force");
        var force = false;
        if (authored.TryGetProperty("force", out var flag))
            force = flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean()
                : throw new ContractParseException("'MergeSenses': 'force' must be a Boolean.");
        return new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "sense")),
            LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "into")), force);
    }
}

/// <summary>Lowers a sense merge to one <see cref="LexSenseMergeOperationKinds.Merge"/>, refusing senses that are not duplicates unless forced.</summary>
public static class MergeSensesComposer
{
    private const string ConstructName = "MergeSenses";
    private const string Rationale = "Authored by the MergeSenses composer: the two senses are one sense.";

    /// <summary>Composes the merge without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, MergeSensesIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var merged = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Sense, ConstructName) as ILexSense
            ?? throw new InvalidOperationException($"'{ConstructName}': 'sense' must name a sense.");
        var survivor = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Into, ConstructName) as ILexSense
            ?? throw new InvalidOperationException($"'{ConstructName}': 'into' must name a sense.");
        LexSenseMerging.InspectPair(merged, survivor);
        LexSenseMerging.RequireDuplicates(merged, survivor, intent.Force);
        return [Lower(merged.Owner, intent.Sense, intent.Into, intent.Force, dependsOn: null)];
    }

    /// <summary>
    /// The senses of <paramref name="merged"/> that duplicate a sense of <paramref name="survivor"/>, each paired with the
    /// first unpaired duplicate, as they will stand once the entry merge has moved them. A sense that is not a true duplicate stays.
    /// </summary>
    internal static IReadOnlyList<(ILexSense Merged, ILexSense Survivor)> DuplicatePairs(ILexEntry merged, ILexEntry survivor)
    {
        var taken = new HashSet<Guid>();
        var pairs = new List<(ILexSense, ILexSense)>();
        foreach (var sense in merged.SensesOS)
        {
            var match = survivor.SensesOS.FirstOrDefault(other => !taken.Contains(other.Guid) &&
                LexSenseMerging.Differences(sense, other).Count == 0);
            if (match is null) continue;
            taken.Add(match.Guid);
            pairs.Add((sense, match));
        }
        return pairs;
    }

    /// <summary>
    /// The senses of <paramref name="merged"/> that duplicate a sense of the survivor, or an earlier sense of the merged entry,
    /// but are not in <paramref name="pairs"/>, so the Dry Run can name what the entry merge leaves duplicated.
    /// </summary>
    internal static IReadOnlyList<string> LeftDuplicates(
        ILexEntry merged, ILexEntry survivor, IReadOnlyList<(ILexSense Merged, ILexSense Survivor)> pairs)
    {
        var paired = pairs.Select(pair => pair.Merged.Guid).ToHashSet();
        return [.. merged.SensesOS.Where(sense => !paired.Contains(sense.Guid) &&
            (survivor.SensesOS.Any(other => LexSenseMerging.Differences(sense, other).Count == 0) ||
             merged.SensesOS.TakeWhile(other => other.Guid != sense.Guid).Any(other => LexSenseMerging.Differences(sense, other).Count == 0)))
            .Select(sense => CanonicalId.FromGuid(sense.Guid).Value)];
    }

    /// <summary>One merge operation per pair, each after <paramref name="entryMerge"/>, naming the surviving entry as the owner.</summary>
    internal static IEnumerable<OperationEnvelope> LowerPairs(
        IEnumerable<(ILexSense Merged, ILexSense Survivor)> pairs, ILexEntry survivor, OperationEnvelope entryMerge) =>
        pairs.Select(pair => Lower(survivor, CanonicalId.FromGuid(pair.Merged.Guid), CanonicalId.FromGuid(pair.Survivor.Guid),
            force: false, dependsOn: [new OperationDependency(entryMerge.OperationId)]));

    private static OperationEnvelope Lower(ICmObject owner, CanonicalId sense, CanonicalId into, bool force,
        IReadOnlyList<OperationDependency>? dependsOn) =>
        new(CanonicalId.Mint(), LexSenseMergeOperationKinds.Merge, target: sense, after: JsonSerializer.SerializeToElement(new
        {
            owner = CanonicalId.FromGuid(owner.Guid).Value,
            topLevel = owner is ILexEntry,
            into = into.Value,
            force,
        }), dependsOn: dependsOn, rationale: Rationale);
}
