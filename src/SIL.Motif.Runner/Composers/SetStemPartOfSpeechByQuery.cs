using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Gives every stem a query selects one part of speech.</summary>
/// <param name="Query">Selects the stems; the same conditions as <see cref="TagStemsByQueryIntent"/>.</param>
/// <param name="PartOfSpeech">The part of speech every selected stem takes.</param>
/// <param name="ExpectedCount">When given, the number of stems the query must select (those already in the new category included); a different number stops the whole intent.</param>
public sealed record SetStemPartOfSpeechByQueryIntent(StemQuery Query, CanonicalId PartOfSpeech, int? ExpectedCount = null);

/// <summary>Parses the closed JSON intent for setting stems' part of speech by query.</summary>
public static class SetStemPartOfSpeechByQueryIntentParser
{
    private const string Name = "SetStemPartOfSpeechByQuery";

    /// <summary>Reads the query, the part of speech and the optional expected count.</summary>
    public static SetStemPartOfSpeechByQueryIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, Name, "query", "partOfSpeech", "expectedCount");
        if (!authored.TryGetProperty("query", out var query)) throw new ContractParseException($"'{Name}': 'query' is required.");
        SoundSystemIntentParsing.Object(query, Name + " query", "category", "finalLetters", "hasFeature", "lacksFeature",
            "glossContains");
        int? expected = null;
        if (authored.TryGetProperty("expectedCount", out var count))
        {
            if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var value) || value < 1)
                throw new ContractParseException($"'{Name}': 'expectedCount' must be a whole number of at least 1.");
            expected = value;
        }
        return new(
            new StemQuery(Id(query, "category"), Text(query, "finalLetters"), Id(query, "hasFeature"),
                Id(query, "lacksFeature"), Text(query, "glossContains")),
            LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "partOfSpeech")), expected);
    }

    private static CanonicalId? Id(JsonElement element, string name) =>
        element.TryGetProperty(name, out _) ? SoundSystemIntentParsing.Id(element, name) : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out _) ? SoundSystemIntentParsing.Text(element, name) : null;
}

/// <summary>
/// Evaluates the query in one pass and lowers the change to one <see cref="MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech"/>
/// per stem that does not already hold the category, so a Dry Run lists every stem the intent changes and the usual
/// category-change warnings name what each move drops. A stem already in the category contributes nothing.
/// </summary>
public static class SetStemPartOfSpeechByQueryComposer
{
    private const string Construct = "SetStemPartOfSpeechByQuery";
    private const int Examples = 10;

    /// <summary>The kind a summary carries in the related objects of a composed intent.</summary>
    public const string SummaryKind = "set-stem-part-of-speech-summary";

    private const string QueryNext =
        "motif query entries --project <fwdata> --select id,headword,part-of-speech --where '<your conditions>'";

    /// <summary>The selected stems, split into those that change and those already in the category.</summary>
    public sealed record Selection(IReadOnlyList<IMoStemMsa> Selected, IReadOnlyList<IMoStemMsa> Changing,
        IPartOfSpeech Category);

    /// <summary>Evaluates the query; stops with a coded refusal when it has no condition, selects nothing, selects only stems already in the category, or selects another count than expected.</summary>
    public static Selection Evaluate(LcmCache cache, SetStemPartOfSpeechByQueryIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var query = intent.Query;
        if (query.Category is null && query.FinalLetters is null && query.HasFeature is null &&
            query.LacksFeature is null && query.GlossContains is null)
            throw new CategoryEditRefusalException(RefusalCodes.SetStemPartOfSpeechByQueryNeedsCondition,
                $"'{Construct}': 'query' needs at least one condition, or it would select every stem.",
                "Add category, finalLetters, hasFeature, lacksFeature or glossContains to the query.");
        var category = LexicalFormAuthoring.Resolve<IPartOfSpeech>(cache, intent.PartOfSpeech, Construct);
        var features = new[] { query.HasFeature, query.LacksFeature }.OfType<CanonicalId>().Select(LexicalFormAuthoring.Normalize).ToArray();
        if (features.Length > 0) ExceptionFeatureTargets.RequireProjectFeatures(cache, features, Construct);
        var (_, matching) = StemSelector.Select(cache, query);
        if (matching.Count == 0)
            throw new CategoryEditRefusalException(RefusalCodes.SetStemPartOfSpeechByQueryMatchesNothing,
                $"'{Construct}': no stem matches the query, so nothing was staged.", QueryNext);
        if (intent.ExpectedCount is { } expected && expected != matching.Count)
            throw new CategoryEditRefusalException(RefusalCodes.SetStemPartOfSpeechByQueryCountDiffers,
                $"'{Construct}': the query selects {matching.Count} stems, not the expected {expected}; nothing was staged.",
                "Read the set with " + QueryNext + ", then repeat with expectedCount " + matching.Count + " or a narrower query.");
        var changing = matching.Where(msa => msa.PartOfSpeechRA?.Guid != category.Guid).OrderBy(msa => msa.Guid).ToArray();
        if (changing.Length == 0)
            throw new CategoryEditRefusalException(RefusalCodes.SetStemPartOfSpeechByQueryAlreadyThere,
                $"'{Construct}': all {matching.Count} stems the query selects already have part of speech '{Name(category)}'; nothing would change.",
                QueryNext);
        return new(matching, changing, category);
    }

    /// <summary>One set-part-of-speech operation per stem that changes, each guarded by the category the stem holds now.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetStemPartOfSpeechByQueryIntent intent)
    {
        var selection = Evaluate(cache, intent);
        return selection.Changing.SelectMany(msa => SetStemPartOfSpeechComposer.Build(cache,
            new(CanonicalId.FromGuid(msa.Guid),
                msa.PartOfSpeechRA is { } now ? CanonicalId.FromGuid(now.Guid) : null, intent.PartOfSpeech))).ToArray();
    }

    /// <summary>One summary: the counts first, the categories the stems leave, and the first stems by headword; every stem is an operation of the Draft.</summary>
    public static IReadOnlyList<ComposedRelatedObject> Summarize(LcmCache cache, SetStemPartOfSpeechByQueryIntent intent)
    {
        var selection = Evaluate(cache, intent);
        var leaving = selection.Changing.GroupBy(msa => msa.PartOfSpeechRA is { } now ? Name(now) : "no category")
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Count()} from {group.Key}");
        var already = selection.Selected.Count - selection.Changing.Count;
        var first = string.Join("; ", selection.Changing.Take(Examples).Select(msa =>
            $"{(msa.Owner as ILexEntry)?.HeadWord?.Text ?? "(no headword)"} [{CanonicalId.FromGuid(msa.Guid).Value}]"));
        var more = selection.Changing.Count > Examples ? $"; and {selection.Changing.Count - Examples} more" : "";
        var text = $"{selection.Selected.Count} stems match; {selection.Changing.Count} change to '{Name(selection.Category)}' " +
                   $"({string.Join(", ", leaving)}); {already} already hold it. First stems: {first}{more}. " +
                   "Every changing stem is one operation of this Draft; the Dry Run warns for each group of stems that lose an inflection class or feature " +
                   "the new category and its ancestors do not carry.";
        return [new ComposedRelatedObject(SummaryKind, CanonicalId.FromGuid(selection.Category.Guid).Value, text)];
    }

    private static string Name(IPartOfSpeech item) =>
        item.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***" ? text : CanonicalId.FromGuid(item.Guid).Value;
}
