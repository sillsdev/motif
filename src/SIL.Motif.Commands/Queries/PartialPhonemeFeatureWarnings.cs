using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Warns about a feature-defined natural class that matches phonemes only because they have no value for one of its
/// features. HermitCrab unifies the class's feature structure with the phoneme's, and a feature the phoneme lacks
/// unifies with anything (Machine FeatureStruct.IsUnifiableImpl), so when only some phonemes carry a feature the
/// others match every class that names it. Nothing is flagged when no phoneme carries the feature or all do.
/// </summary>
internal static class PartialPhonemeFeatureWarnings
{
    private const int ExampleLimit = 5;

    internal static GrammarCheckResponse AddTo(GrammarCheckResponse check, LcmCache cache)
    {
        var data = cache.LangProject.PhonologicalDataOA;
        if (data is null) return check;
        var phonemes = data.PhonemeSetsOS.SelectMany(set => set.PhonemesOC).ToArray();
        if (phonemes.Length == 0) return check;
        var valuesOf = phonemes.ToDictionary(phoneme => phoneme.Guid, phoneme => ClosedValues(phoneme.FeaturesOA));

        var warnings = new List<GrammarWarning>();
        foreach (var naturalClass in data.NaturalClassesOS.OfType<IPhNCFeatures>())
        {
            var wanted = ClosedValues(naturalClass.FeaturesOA);
            if (wanted.Count == 0) continue;
            var partial = wanted.Keys.Where(feature =>
            {
                var carrying = phonemes.Count(phoneme => valuesOf[phoneme.Guid].ContainsKey(feature));
                return carrying > 0 && carrying < phonemes.Length;
            }).ToArray();
            if (partial.Length == 0) continue;
            var matching = phonemes.Where(phoneme =>
                {
                    var have = valuesOf[phoneme.Guid];
                    return wanted.All(pair => !have.TryGetValue(pair.Key, out var value) || value == pair.Value)
                        && partial.Any(feature => !have.ContainsKey(feature));
                })
                .OrderBy(phoneme => Name(cache, phoneme), StringComparer.Ordinal).ToArray();
            if (matching.Length > 0) warnings.Add(Warning(cache, naturalClass, partial, phonemes.Length, matching));
        }
        if (warnings.Count == 0) return check;
        var ordered = warnings.OrderBy(warning => warning.Description, StringComparer.Ordinal).ToArray();
        var summary = check.Summary.ToList();
        summary.Add(new GrammarWarningSummary(GrammarFindingCodes.NaturalClassMatchesUnspecifiedPhonemes,
            "Natural class matches phonemes that lack its features", GrammarDiagnosticLevel.Warning, ordered.Length));
        return check with { Findings = check.Findings.Concat(ordered).ToArray(), Summary = summary };
    }

    private static Dictionary<IFsFeatDefn, IFsSymFeatVal> ClosedValues(IFsFeatStruc? structure) =>
        structure is null
            ? []
            : structure.FeatureSpecsOC.OfType<IFsClosedValue>().Where(spec => spec.FeatureRA is not null)
                .GroupBy(spec => spec.FeatureRA!).ToDictionary(group => (IFsFeatDefn)group.Key, group => group.First().ValueRA!);

    private static GrammarWarning Warning(LcmCache cache, IPhNCFeatures naturalClass, IFsFeatDefn[] partial, int total,
        IPhPhoneme[] matching)
    {
        var className = Text(cache, naturalClass.Name, "unnamed natural class");
        var features = string.Join(", ", partial.Select(feature => $"'{Text(cache, feature.Name, "unnamed feature")}'").Order(StringComparer.Ordinal));
        var examples = string.Join(", ", matching.Take(ExampleLimit).Select(phoneme => $"'{Name(cache, phoneme)}'"))
            + (matching.Length > ExampleLimit ? $" and {matching.Length - ExampleLimit} more" : "");
        var id = CanonicalId.FromGuid(naturalClass.Guid).Value;
        var subject = new GrammarWarningPart($"Natural class {className}", GrammarWarningPartRole.Object, id, naturalClass.ClassName)
        {
            Title = className,
            Subtitle = id,
            SubjectGuid = naturalClass.Guid.ToString("D"),
            Status = GrammarSubjectStatus.Object,
        };
        var description = $"Natural class '{className}' matches {matching.Length} of {total} phonemes only because they have no value for " +
            $"{features}, a feature only some phonemes carry: {examples}.";
        return new GrammarWarning(GrammarDiagnosticLevel.Warning, "Natural class matches phonemes that lack its features",
            [subject], [], description)
        {
            Code = GrammarFindingCodes.NaturalClassMatchesUnspecifiedPhonemes,
            Group = "Natural classes",
            Title = "Natural class matches phonemes that lack its features",
            Description = description,
            Explanation = "The parser unifies a feature-defined natural class with each phoneme, and a feature the phoneme has no " +
                "value for unifies with any value, so every phoneme without it matches the class. A rule or environment that names " +
                "the class then applies to those phonemes too, which can multiply readings.",
            Guidance = "Give every phoneme a value for the feature (or none of them a value), or replace the class by a " +
                "segment-list class naming the intended phonemes. See the guide topic on unspecified features.",
            Origin = GrammarFindingOrigin.Check,
            Scope = GrammarSubjectStatus.Object,
        };
    }

    private static string Name(LcmCache cache, IPhPhoneme phoneme) => Text(cache, phoneme.Name, "unnamed phoneme");

    private static string Text(LcmCache cache, IMultiAccessorBase? name, string fallback) =>
        NegatedFeatureValueWarnings.Name(cache, name, fallback);
}
