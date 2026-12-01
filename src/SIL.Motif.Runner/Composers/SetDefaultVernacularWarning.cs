using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Warns, before a writing system becomes the vernacular default, how many grammar objects have no form in it. The
/// parser reads only the default writing system, so a lexeme form, allomorph, phoneme code or wordform with no form
/// there is invisible to it, and an environment written in another script cannot be segmented by the new phoneme
/// codes; the next parse then stops at the compile report.
/// </summary>
public static class SetDefaultVernacularWarning
{
    /// <summary>The kind a warning carries in the related objects of a composed intent.</summary>
    public const string Kind = "set-default-missing-forms";

    /// <summary>One warning counting by kind what has no form in <paramref name="tag"/>; none when every kind is complete.</summary>
    public static IReadOnlyList<ComposedRelatedObject> Read(LcmCache cache, string tag)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (!cache.ServiceLocator.WritingSystemManager.TryGet(tag, out var definition)) return [];
        var current = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.FirstOrDefault();
        if (current is not null && string.Equals(current.Id, tag, StringComparison.Ordinal)) return [];
        var ws = definition.Handle;

        var lexemeForms = 0;
        var allomorphs = 0;
        foreach (var form in cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances())
        {
            if (!LacksForm(form.Form, ws)) continue;
            if (form.OwningFlid == LexEntryTags.kflidLexemeForm) lexemeForms++; else allomorphs++;
        }
        var codes = cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS.SelectMany(set => set.PhonemesOC)
            .SelectMany(phoneme => phoneme.CodesOS).ToArray() ?? [];
        var phonemeCodes = codes.Count(code => LacksForm(code.Representation, ws));
        var environments = current is null ? 0 : UnconvertedEnvironments(cache, current.Handle, ws);
        var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
            .Count(word => LacksForm(word.Form, ws));

        var counts = new (int Count, string Label)[]
        {
            (phonemeCodes, "phoneme codes"), (lexemeForms, "lexeme forms"), (allomorphs, "allomorphs"), (wordforms, "wordforms"),
        }.Where(entry => entry.Count > 0).ToArray();
        if (counts.Length == 0 && environments == 0) return [];
        var parts = new List<string>();
        if (counts.Length > 0)
            parts.Add($"{string.Join(", ", counts.Select(entry => $"{entry.Count} {entry.Label}"))} have no {tag} form");
        if (environments > 0)
            parts.Add($"about {environments} environments still hold old codes or text the {tag} phoneme codes cannot segment");
        return [new(Kind, tag, $"{string.Join("; ", parts)}. The parser will read {tag} and fail on them. Order in one Draft: forms transduce, " +
            "then compose-edit-phoneme for any phoneme code the converter got wrong, then compose-set-default-vernacular, and last compose-rewrite-environments.")];
    }

    // A form that has text in another writing system but none in this one.
    private static bool LacksForm(IMultiUnicode field, int ws) =>
        string.IsNullOrEmpty(field.get_String(ws).Text) && field.StringCount > 0 &&
        Enumerable.Range(0, field.StringCount).Any(index =>
            !string.IsNullOrEmpty(field.GetStringFromIndex(index, out _).Text));

    // Environments the rewrite would still change or refuse, segmented as PhonemeEnvironmentSegmenter does.
    private static int UnconvertedEnvironments(LcmCache cache, int oldWs, int newWs)
    {
        if (cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS.Count is not > 0) return 0;
        var index = PhonemeEnvironmentSegmenter.Index(cache, oldWs, newWs);
        var count = 0;
        foreach (var environment in cache.ServiceLocator.GetInstance<IPhEnvironmentRepository>().AllInstances())
        {
            var text = environment.StringRepresentation?.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            var segmented = PhonemeEnvironmentSegmenter.Segment(cache, text, index);
            if (segmented.Error is not null ||
                segmented.Left.Concat(segmented.Right).Any(piece => piece.Kind == "unmatched" || piece is { Kind: "phoneme", IsOld: true }))
                count++;
        }
        return count;
    }
}
