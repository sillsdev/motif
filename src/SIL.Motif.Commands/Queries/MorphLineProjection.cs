using System.Globalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Names the morphs of each output of a rejection trace, one row each, from the project's lexicon. The parser names a
/// morph's entry, analysis and allomorphs only by id, so the form is the allomorph's written form (else the entry's headword),
/// and the gloss, class, category and inflection class come from the entry's analysis.
/// </summary>
internal static class MorphLineProjection
{
    /// <summary>The response with a morph line for each output; unchanged when the lexicon cannot be read.</summary>
    public static RejectionTraceResponse Add(RejectionTraceResponse response, string projectPath)
    {
        if (response.Outputs.Count == 0) return response;
        FwdataLexicon lexicon;
        try { lexicon = FwdataLexicon.Read(projectPath, withForms: true); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return response with { Notes = [.. response.Notes, $"The morph line was not made: the project's lexicon could not be read ({exception.Message})."] };
        }
        var analyses = lexicon.Analyses.GroupBy(row => row.Msa, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var headwords = lexicon.Forms!.Entries.ToDictionary(entry => entry.Guid, entry => entry.HeadWord, StringComparer.OrdinalIgnoreCase);
        return response with { MorphLine = [.. response.Outputs.Select(output => Line(output, lexicon, analyses, headwords))] };
    }

    private static RejectionTraceMorphLine Line(RejectionTraceOutput output, FwdataLexicon lexicon,
        Dictionary<string, LexiconAnalysis> analyses, Dictionary<string, string> headwords)
    {
        var morphs = output.Morphs.Select(morph =>
        {
            var msaGuid = SubjectGuid(morph.Msa);
            LexiconAnalysis? known = msaGuid is not null && analyses.TryGetValue(msaGuid, out var row) ? row : null;
            var entryGuid = SubjectGuid(morph.Entry) ?? known?.Entry;
            var parts = morph.Forms.Select(SubjectGuid).Where(guid => guid is not null && lexicon.AllomorphForms.ContainsKey(guid))
                .Select(guid => lexicon.AllomorphForms[guid!]).ToList();
            var form = parts.Count > 0 ? string.Join("+", parts) : entryGuid is not null && headwords.TryGetValue(entryGuid, out var headword) ? headword : null;
            return new RejectionTraceMorphRow(form, known?.FirstGlossIn(lexicon.AnalysisWritingSystems.FirstOrDefault()), Canonical(entryGuid), Canonical(msaGuid), known?.Kind, known?.Category, known?.InflectionClass);
        }).ToList();
        var text = string.Join("-", morphs.Select(morph => morph.Form?.Trim('-') ?? "?")) + ": " + string.Join("-", morphs.Select(morph => morph.Gloss ?? "?"));
        return new RejectionTraceMorphLine(output.OutputId, text, morphs);
    }

    private static string? Canonical(string? guid) => guid is not null && Guid.TryParse(guid, out var parsed) ? CanonicalId.FromGuid(parsed).ToString() : null;

    private static string? SubjectGuid(RejectionTraceObject? subject) =>
        subject?.Ids.FirstOrDefault(id => id.IsSubject) is { } id && CanonicalId.TryParse(id.Id, out var parsed)
            ? parsed.ToGuid().ToString("D", CultureInfo.InvariantCulture) : null;
}
