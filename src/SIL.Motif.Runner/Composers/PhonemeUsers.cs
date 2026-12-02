using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Composers;

/// <summary>One object that uses a phoneme: the kind of object, its identity and a line a person can recognise it by.</summary>
/// <param name="Kind"><c>natural-class</c>, <c>rule</c>, <c>environment</c>, <c>affix-process</c> or the LibLCM class name.</param>
/// <param name="Id">The user's canonical id.</param>
/// <param name="Text">Its name, and for an environment its text.</param>
/// <param name="Referrers">The objects that hold the reference, for example the rule contexts that name the phoneme.</param>
internal sealed record PhonemeUser(string Kind, string Id, string Text, IReadOnlyList<ICmObject> Referrers);

/// <summary>
/// Finds every use of a phoneme. LibLCM holds a phoneme reference in three places: a segment natural class
/// (<c>PhNCSegments.Segments</c>), a simple segment context (<c>PhSimpleContextSeg.FeatureStructure</c>, which is a rule input,
/// output or environment context, or an affix process input) and an inserted-phonemes step
/// (<c>MoInsertPhones.Content</c>). An environment string writes a phoneme's codes as text, with no reference at all, so it is
/// found by segmenting it the way the environment rewrite does.
/// </summary>
internal static class PhonemeUsers
{
    /// <summary>The users that hold a LibLCM reference to the phoneme.</summary>
    internal static IReadOnlyList<PhonemeUser> References(LcmCache cache, IPhPhoneme phoneme)
    {
        var users = new Dictionary<(string Kind, string Id), (string Text, List<ICmObject> Referrers)>();
        foreach (var referrer in phoneme.ReferringObjects.Where(item => !ReferenceEquals(item, phoneme)))
        {
            var (kind, owner) = Classify(referrer);
            var key = (kind, SoundSystemAuthoring.Id(owner).Value);
            if (!users.TryGetValue(key, out var held)) users[key] = held = (Describe(cache, kind, owner), []);
            held.Referrers.Add(referrer);
        }
        return users.OrderBy(pair => pair.Key.Kind, StringComparer.Ordinal).ThenBy(pair => pair.Key.Id, StringComparer.Ordinal)
            .Select(pair => new PhonemeUser(pair.Key.Kind, pair.Key.Id, pair.Value.Text, pair.Value.Referrers)).ToArray();
    }

    /// <summary>The environments whose text writes any code of the phoneme, found through the rewrite's own literal resolution.</summary>
    internal static IReadOnlyList<PhonemeUser> EnvironmentStrings(LcmCache cache, IPhPhoneme phoneme)
    {
        var writingSystems = SoundSystemAuthoring.FirstSet(cache).PhonemesOC.SelectMany(unit => unit.CodesOS)
            .SelectMany(code => code.Representation.AvailableWritingSystemIds).Distinct().ToArray();
        var indexes = writingSystems.Select(ws => PhonemeEnvironmentSegmenter.Index(cache, ws, ws)).ToArray();
        var own = phoneme.CodesOS.SelectMany(code => code.Representation.AvailableWritingSystemIds
                .Select(ws => code.Representation.get_String(ws)?.Text))
            .Where(text => !string.IsNullOrEmpty(text)).Select(Key).ToHashSet(StringComparer.Ordinal);
        var found = new List<PhonemeUser>();
        foreach (var environment in cache.LangProject.PhonologicalDataOA.EnvironmentsOS)
        {
            var text = environment.StringRepresentation?.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            var uses = indexes.Any(index =>
            {
                var segmented = PhonemeEnvironmentSegmenter.Segment(cache, text, index);
                return segmented.Left.Concat(segmented.Right).Any(piece =>
                    piece.Phoneme == phoneme || (piece.Kind == "unmatched" && own.Contains(Key(piece.Text))));
            });
            if (uses)
                found.Add(new("environment", SoundSystemAuthoring.Id(environment).Value,
                    $"{EditPhonemeComposer.Named(environment.Name.BestAnalysisAlternative.Text, environment.Guid)}: {text.Trim()}", []));
        }
        return found;
    }

    /// <summary>Normalises a spelling the way the environment index does: no dotted circles, canonical decomposition.</summary>
    internal static string Key(string? text) => (text ?? string.Empty).Replace("◌", string.Empty).Normalize(NormalizationForm.FormD);

    private static (string Kind, ICmObject Owner) Classify(ICmObject referrer)
    {
        for (var owner = referrer; owner is not null; owner = owner.Owner)
            switch (owner)
            {
                case IPhNaturalClass: return ("natural-class", owner);
                case IPhSegmentRule: return ("rule", owner);
                case IPhEnvironment: return ("environment", owner);
                case IMoAffixProcess: return ("affix-process", owner);
            }
        return (referrer.ClassName, referrer);
    }

    private static string Describe(LcmCache cache, string kind, ICmObject owner) => owner switch
    {
        IPhNaturalClass naturalClass => EditPhonemeComposer.Named(naturalClass.Name.BestAnalysisAlternative.Text, naturalClass.Guid),
        IPhSegmentRule rule => EditPhonemeComposer.Named(rule.Name.BestAnalysisAlternative.Text, rule.Guid),
        IPhEnvironment environment =>
            $"{EditPhonemeComposer.Named(environment.Name.BestAnalysisAlternative.Text, environment.Guid)} (typed contexts of: {environment.StringRepresentation?.Text?.Trim()})",
        _ => EditPhonemeComposer.Named(owner.ShortName, owner.Guid),
    };
}
