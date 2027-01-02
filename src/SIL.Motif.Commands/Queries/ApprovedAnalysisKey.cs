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

    /// <summary>
    /// Normalizes an explicit key written in an approved-readings file: each <c> + </c>-separated morph is <c>form|msa</c> or
    /// <c>form|msa|inflType</c>, with GUIDs or canonical ids normalized to lower-case GUIDs. Returns false when the string is blank
    /// or a morph does not have 2 or 3 pipe-separated fields with at least a form or analysis id.
    /// </summary>
    public static bool TryNormalize(string raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var parts = raw.Split(" + ", StringSplitOptions.TrimEntries);
        var morphs = new List<(string? Form, string? Msa, string? InflType)>(parts.Length);
        foreach (var part in parts)
        {
            if (part.Length == 0) return false;
            var fields = part.Split('|');
            if (fields.Length is < 2 or > 3) return false;
            var form = fields[0].Trim();
            var msa = fields[1].Trim();
            var inflType = fields.Length == 3 ? fields[2].Trim() : null;
            if (form.Length == 0 && msa.Length == 0) return false;
            morphs.Add((form.Length == 0 ? null : form, msa.Length == 0 ? null : msa, string.IsNullOrEmpty(inflType) ? null : inflType));
        }
        normalized = Join(morphs);
        return true;
    }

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
