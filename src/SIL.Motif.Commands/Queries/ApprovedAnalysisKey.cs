using System.Text;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The identity an approved analysis of the project and a parsed reading share: the allomorph, analysis and inflection type of each morph in order, as
/// lower-case GUIDs. Text and gloss play no part, so the comparison does not depend on how the project glosses a morph.
/// </summary>
internal static class ApprovedAnalysisKey
{
    /// <summary>The key of a parsed reading.</summary>
    public static string Of(WordReading reading) =>
        Join(reading.Morphs.Select(morph => ((string?)morph.Form, (string?)morph.Msa, morph.InflType)));

    /// <summary>The key of an analysis the project holds.</summary>
    public static string Of(ApprovedMorphology analysis) =>
        Join(analysis.Morphs.Select(morph => (morph.Form, morph.Msa, morph.InflType)));

    /// <summary>The key of morph references (allomorph, analysis and inflection type) in order.</summary>
    public static string Of(IEnumerable<(string? Form, string? Msa, string? InflType)> morphs) => Join(morphs);

    private static string Join(IEnumerable<(string? Form, string? Msa, string? InflType)> morphs) =>
        string.Join(" + ", morphs.Select(morph => $"{Id(morph.Form)}|{Id(morph.Msa)}|{Id(morph.InflType)}"));

    private static string Id(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        if (Guid.TryParse(id, out var guid)) return guid.ToString("D");
        return CanonicalId.TryParse(id, out var canonical) ? canonical.ToGuid().ToString("D") : id.ToLowerInvariant();
    }

    /// <summary>Each word the project holds an approved analysis of (in NFC) with the key of each, for <see cref="Contract.Query.Corpus.CorpusFormsRequest.ApprovedAnalyses"/>.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Words(IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> approved) =>
        approved.Where(pair => pair.Value.Count > 0).GroupBy(pair => pair.Key.Normalize(NormalizationForm.FormC), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)[.. group.SelectMany(pair => pair.Value).Select(Of).Distinct(StringComparer.Ordinal)],
                StringComparer.Ordinal);
}
