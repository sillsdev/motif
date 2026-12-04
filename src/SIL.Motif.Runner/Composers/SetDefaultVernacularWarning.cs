using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Warns, before a writing system becomes the vernacular default, how many grammar objects have no form in it. The
/// parser reads only the default writing system, so a lexeme form, allomorph or wordform with no form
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
        var environmentIds = current is null ? [] : UnconvertedEnvironments(cache, current.Handle, ws);
        var environments = environmentIds.Count;
        var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
            .Count(word => LacksForm(word.Form, ws));

        var counts = new (int Count, string Label)[]
        {
            (lexemeForms, "lexeme forms"), (allomorphs, "allomorphs"), (wordforms, "wordforms"),
        }.Where(entry => entry.Count > 0).ToArray();
        SetDefaultVernacularPreflight.Offenders(cache, tag, out var envOnly);
        if (counts.Length == 0 && environments == 0 && envOnly.Count == 0) return [];
        var parts = new List<string>();
        if (counts.Length > 0)
            parts.Add($"{string.Join(", ", counts.Select(entry => $"{entry.Count} {entry.Label}"))} have no {tag} form");
        if (environments > 0)
            parts.Add($"about {environments} environments still hold old codes or text the {tag} phoneme codes cannot segment " +
                $"(first ids: {string.Join(", ", environmentIds.Take(10))}); compose-rewrite-environments rewrites or refuses each one it can read, " +
                "and an environment it leaves in the old script stops the parser, so run it and read its reply before Apply");
        parts.AddRange(envOnly);
        return [new(Kind, tag, $"{string.Join("; ", parts)}. The parser will read {tag} and fail on them. Order in one Draft: forms transduce, " +
            "then compose-edit-phoneme or compose-merge-phoneme for any phoneme code the converter got wrong or shares, then compose-set-default-vernacular, " +
            "then compose-rewrite-environments, and last compose-retire-phoneme for a phoneme with no code.")];
    }

    // A form that has text in another writing system but none in this one.
    private static bool LacksForm(IMultiUnicode field, int ws) =>
        string.IsNullOrEmpty(field.get_String(ws).Text) && field.StringCount > 0 &&
        Enumerable.Range(0, field.StringCount).Any(index =>
            !string.IsNullOrEmpty(field.GetStringFromIndex(index, out _).Text));

    // Environments the rewrite would still change or refuse, segmented as PhonemeEnvironmentSegmenter does.
    private static IReadOnlyList<string> UnconvertedEnvironments(LcmCache cache, int oldWs, int newWs)
    {
        if (cache.LangProject.PhonologicalDataOA?.PhonemeSetsOS.Count is not > 0) return [];
        var index = PhonemeEnvironmentSegmenter.Index(cache, oldWs, newWs);
        var ids = new List<string>();
        foreach (var environment in cache.ServiceLocator.GetInstance<IPhEnvironmentRepository>().AllInstances())
        {
            var text = environment.StringRepresentation?.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            var segmented = PhonemeEnvironmentSegmenter.Segment(cache, text, index);
            if (segmented.Error is not null ||
                segmented.Left.Concat(segmented.Right).Any(piece => piece.Kind == "unmatched" || piece is { Kind: "phoneme", IsOld: true }))
                ids.Add(SoundSystemAuthoring.Id(environment).Value);
        }
        return ids;
    }
}
