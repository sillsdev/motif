using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// One pair of forms with equal text that an entry merge keeps apart, with the entries it merges and the fields on which
/// the forms differ. It folds the detailed merge effect's <c>keptApart</c> preview into the concise Dry Run and
/// <c>compose-batch</c> replies.
/// </summary>
/// <param name="MergedEntry">The id of the entry that ceases to exist.</param>
/// <param name="MergedHeadword">The merged entry's headword, when it has one.</param>
/// <param name="IntoEntry">The id of the entry that survives.</param>
/// <param name="IntoHeadword">The surviving entry's headword, when it has one.</param>
/// <param name="Text">The text both forms share.</param>
/// <param name="Forms">The ids of the two forms.</param>
/// <param name="Differ">The names of the fields on which the two forms differ.</param>
public sealed record KeptApartPair(string MergedEntry, string? MergedHeadword, string IntoEntry, string? IntoHeadword,
    string Text, IReadOnlyList<string> Forms, IReadOnlyList<string> Differ)
{
    /// <summary>The pairs a merge effect's preview lists in <c>keptApart</c>; empty for any other preview.</summary>
    public static IReadOnlyList<KeptApartPair> FromPreview(JsonElement? preview)
    {
        if (preview is not { ValueKind: JsonValueKind.Object } root ||
            !root.TryGetProperty("keptApart", out var kept) || kept.ValueKind != JsonValueKind.Array ||
            kept.GetArrayLength() == 0) return [];
        static string? Text(JsonElement owner, string name) =>
            owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static string[] Strings(JsonElement owner, string name) =>
            owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Select(item => item.GetString() ?? "").ToArray() : [];
        root.TryGetProperty("mergedEntry", out var merged);
        root.TryGetProperty("intoEntry", out var into);
        return kept.EnumerateArray().Select(pair => new KeptApartPair(Text(merged, "id") ?? "", Text(merged, "headword"),
            Text(into, "id") ?? "", Text(into, "headword"), Text(pair, "text") ?? "", Strings(pair, "forms"),
            Strings(pair, "differ"))).ToArray();
    }

    /// <summary>The most pairs <see cref="DescribeAll"/> spells out; the rest are counted.</summary>
    public const int DescribedPairLimit = 3;

    /// <summary>
    /// The one sentence the Dry Run warning and the <c>compose.kept-apart</c> advisory share, for the pairs of one merge: the
    /// entries, the first <see cref="DescribedPairLimit"/> pairs with what differs, and a count of the rest.
    /// </summary>
    public static string DescribeAll(IReadOnlyList<KeptApartPair> pairs)
    {
        var first = pairs[0];
        var listed = string.Join("; ", pairs.Take(DescribedPairLimit).Select(pair =>
            $"'{pair.Text}' differs in {string.Join(", ", pair.Differ)}"));
        var more = pairs.Count > DescribedPairLimit ? $" and {pairs.Count - DescribedPairLimit} more" : "";
        return $"merging '{first.MergedHeadword}' ({first.MergedEntry}) into '{first.IntoHeadword}' ({first.IntoEntry}) " +
            $"keeps {pairs.Count} form pair(s) apart as separate allomorphs of the surviving entry: {listed}{more}. " +
            "Keep them apart only if the forms really differ (a prefix and a suffix of one spelling are two morphemes); " +
            "effectsSummary.keptApart and the detailed effects list every pair.";
    }

    /// <summary>One sentence naming the entries, the shared text, the differing fields and the two forms.</summary>
    public string Describe() =>
        $"'{Text}' in '{MergedHeadword}' ({MergedEntry}) and '{IntoHeadword}' ({IntoEntry}) differs in " +
        $"{string.Join(", ", Differ)} (forms {string.Join(" and ", Forms)})";
}

/// <summary>
/// The form pairs the merges of one Dry Run or <c>compose-batch</c> call keep apart; the same pairs the detailed effects list
/// under <c>keptApart</c>, listed here in the concise reply as <c>effectsSummary.keptApart</c>.
/// </summary>
/// <param name="Count">The number of pairs kept apart, before the listing limit.</param>
/// <param name="Pairs">The first pairs, in effect order.</param>
public sealed record KeptApartSummary(int Count, IReadOnlyList<KeptApartPair> Pairs)
{
    /// <summary>The most pairs a concise reply lists.</summary>
    public const int ListedPairLimit = 10;

    /// <summary>The number of pairs the listing leaves out.</summary>
    [JsonPropertyName("pairsOmitted")]
    public int PairsOmitted => Count - Pairs.Count;

    /// <summary>Summarises <paramref name="pairs"/>; null when there are none, so a reply without any says nothing.</summary>
    public static KeptApartSummary? From(IReadOnlyList<KeptApartPair> pairs) =>
        pairs.Count == 0 ? null : new KeptApartSummary(pairs.Count, pairs.Take(ListedPairLimit).ToArray());
}
