using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Merges one entry into another, as FieldWorks' Merge Entry does.</summary>
/// <param name="Entry">The entry that is merged and ceases to exist.</param>
/// <param name="Into">The entry that survives.</param>
/// <param name="MergeDuplicateSenses">Also merge each sense of the merged entry that duplicates a sense of the survivor, in the same Draft.</param>
public sealed record MergeLexicalEntriesIntent(CanonicalId Entry, CanonicalId Into, bool MergeDuplicateSenses = false);

/// <summary>Parses the closed JSON intent for merging two entries.</summary>
public static class MergeLexicalEntriesIntentParser
{
    /// <summary>Reads both entries, which are required, and the optional <c>mergeDuplicateSenses</c>.</summary>
    public static MergeLexicalEntriesIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "MergeLexicalEntries", "entry", "into", "mergeDuplicateSenses");
        var senses = false;
        if (authored.TryGetProperty("mergeDuplicateSenses", out var flag))
            senses = flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean()
                : throw new SIL.Motif.Contract.Parsing.ContractParseException("'MergeLexicalEntries': 'mergeDuplicateSenses' must be a Boolean.");
        return new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "entry")),
            LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "into")), senses);
    }
}

/// <summary>
/// Lowers an entry merge to one <see cref="LexEntryMergeOperationKinds.Merge"/>, refusing a self-merge or a non-entry.
/// </summary>
public static class MergeLexicalEntriesComposer
{
    private const string ConstructName = "MergeLexicalEntries";
    private const string Rationale = "Authored by the MergeLexicalEntries composer: the two entries are one lexical item.";

    /// <summary>Composes the merge without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, MergeLexicalEntriesIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var merged = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Entry, ConstructName) as ILexEntry
            ?? throw new InvalidOperationException($"'{ConstructName}': 'entry' must name an entry.");
        var survivor = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Into, ConstructName) as ILexEntry
            ?? throw new InvalidOperationException($"'{ConstructName}': 'into' must name an entry.");
        LexEntryMerging.Inspect(merged, survivor);
        var pairs = intent.MergeDuplicateSenses ? MergeSensesComposer.DuplicatePairs(merged, survivor) : [];
        var merge = new OperationEnvelope(CanonicalId.Mint(), LexEntryMergeOperationKinds.Merge, target: intent.Entry,
            after: JsonSerializer.SerializeToElement(new
            {
                lexicon = CanonicalId.FromGuid(cache.LangProject.LexDbOA.Guid).Value,
                into = intent.Into.Value,
                duplicateSensesLeft = intent.MergeDuplicateSenses ? MergeSensesComposer.LeftDuplicates(merged, survivor, pairs) : [],
            }), rationale: Rationale);
        if (!intent.MergeDuplicateSenses) return [merge];
        return [merge, .. MergeSensesComposer.LowerPairs(pairs, survivor, merge)];
    }
}
