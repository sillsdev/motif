using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Warns about each approved analysis no parse can match: one has no bundle, or a bundle with no morph or no MSA
/// (a reference to a deleted object reads as none). Apply is not ready on these words, so the check names them first.
/// </summary>
internal static class StoredAnalysisBundleWarnings
{
    internal const string RetireStep =
        "compose-edit-analysis-decision {\"decision\":\"unknown\",\"analysis\":\"<analysis id>\"}";

    internal static GrammarCheckResponse AddTo(GrammarCheckResponse check, LcmCache cache)
    {
        var warnings = new List<GrammarWarning>();
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
        {
            var text = wordform.Form.VernacularDefaultWritingSystem?.Text;
            if (string.IsNullOrEmpty(text)) text = wordform.Form.BestVernacularAlternative.Text;
            foreach (var analysis in wordform.HumanApprovedAnalyses)
            {
                var problems = Problems(analysis);
                if (problems.Count > 0) warnings.Add(Warning(wordform, text ?? "", analysis, problems));
            }
        }
        if (warnings.Count == 0) return check;
        var ordered = warnings.OrderBy(warning => warning.Description, StringComparer.Ordinal).ToArray();
        var summary = check.Summary.ToList();
        summary.Add(new GrammarWarningSummary(GrammarFindingCodes.StoredAnalysisBundleIncomplete,
            "Approved analysis with an incomplete morph bundle", GrammarDiagnosticLevel.Warning, ordered.Length));
        return check with { Findings = check.Findings.Concat(ordered).ToArray(), Summary = summary };
    }

    /// <summary>What is missing from one approved analysis, one sentence per bundle; empty when it is whole.</summary>
    internal static IReadOnlyList<string> Problems(IWfiAnalysis analysis)
    {
        var bundles = analysis.MorphBundlesOS.ToArray();
        if (bundles.Length == 0) return ["it has no morph bundles"];
        var problems = new List<string>();
        for (var index = 0; index < bundles.Length; index++)
        {
            var missing = new List<string>();
            if (bundles[index].MorphRA is null) missing.Add("Morph");
            if (bundles[index].MsaRA is null) missing.Add("MSA");
            if (missing.Count == 0) continue;
            problems.Add(missing.Count == 2
                ? $"bundle {index + 1} of {bundles.Length} is empty (no Morph and no MSA)"
                : $"bundle {index + 1} of {bundles.Length} has no {missing[0]}");
        }
        return problems;
    }

    private static GrammarWarning Warning(IWfiWordform wordform, string word, IWfiAnalysis analysis,
        IReadOnlyList<string> problems)
    {
        var id = CanonicalId.FromGuid(analysis.Guid).Value;
        var subject = new GrammarWarningPart($"Analysis {id}", GrammarWarningPartRole.Object, id, analysis.ClassName)
        {
            Title = word,
            Subtitle = id,
            SubjectGuid = analysis.Guid.ToString("D"),
            Status = GrammarSubjectStatus.Object,
        };
        var description = $"Approved analysis {id} of '{word}': {string.Join("; ", problems)}.";
        return new GrammarWarning(GrammarDiagnosticLevel.Warning, "Approved analysis with an incomplete morph bundle",
            [subject], [], description)
        {
            Code = GrammarFindingCodes.StoredAnalysisBundleIncomplete,
            Group = "Stored analyses",
            Title = "Approved analysis with an incomplete morph bundle",
            Description = description,
            Explanation = "A parse matches an approved analysis only through each bundle's Morph and MSA, so this " +
                "analysis can never be matched and Apply refuses ('apply.not-ready') on its word until it is retired or repaired.",
            Guidance = "Retire it with " + RetireStep + " (person-only today: an agent is refused with " +
                "compose.approve-person-only), or repair the bundle in FieldWorks. Apply --force is the person-only last resort.",
            Origin = GrammarFindingOrigin.Check,
            Scope = GrammarSubjectStatus.Object,
        };
    }
}
