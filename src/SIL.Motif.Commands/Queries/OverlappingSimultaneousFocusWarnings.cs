using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Warns about active <c>simultaneous</c> regular phonological rules whose multi-token focus sites may overlap,
/// causing PanGloss's Affected Set screen to fall back to whole-corpus Trial parsing
/// (<c>construct.overlapping-simultaneous-multi-token-focus</c>), pinned by
/// <c>GrammarCheckWarnsOnlyForEnabledSimultaneousOverlappingMultiTokenRules</c>.
/// </summary>
internal static class OverlappingSimultaneousFocusWarnings
{
    private const string Label = "Simultaneous rule has an overlapping multi-token focus";

    internal static GrammarCheckResponse AddTo(GrammarCheckResponse check, LcmCache cache)
    {
        var rules = cache.LangProject.PhonologicalDataOA?.PhonRulesOS.OfType<IPhRegularRule>().ToArray() ?? [];
        var warnings = new List<GrammarWarning>();
        foreach (var rule in rules)
        {
            if (!SimultaneousFocusOverlap.ScreenRefuses(cache, rule)) continue;
            warnings.Add(Warning(cache, rule));
        }
        if (warnings.Count == 0) return check;
        var ordered = warnings.OrderBy(warning => warning.Description, StringComparer.Ordinal)
            .ThenBy(warning => warning.Subject[0].ObjectId, StringComparer.Ordinal).ToArray();
        var summary = check.Summary.ToList();
        summary.Add(new GrammarWarningSummary(GrammarFindingCodes.OverlappingSimultaneousMultiTokenFocus,
            Label, GrammarDiagnosticLevel.Warning, ordered.Length));
        return check with { Findings = check.Findings.Concat(ordered).ToArray(), Summary = summary };
    }

    private static GrammarWarning Warning(LcmCache cache, IPhRegularRule rule)
    {
        var name = WritingSystemTextReader.BestAnalysis(cache, rule.Name).Text;
        if (name.Length == 0) name = WritingSystemTextReader.First(cache, rule.Name).Text;
        if (name.Length == 0) name = "(unnamed rule)";
        var id = CanonicalId.FromGuid(rule.Guid).Value;
        var subject = new GrammarWarningPart($"Phonological rule {name}", GrammarWarningPartRole.Object, id, rule.ClassName)
        {
            Title = name,
            Subtitle = "Overlapping simultaneous multi-token focus",
            SubjectGuid = rule.Guid.ToString("D"),
            Status = GrammarSubjectStatus.Object,
        };
        var description = $"Phonological rule '{name}' uses 'simultaneous' direction with a {rule.StrucDescOS.Count}-token focus whose sites may overlap and whose output changes length or introduces a boundary on an all-segment focus.";
        var hasContext = rule.RightHandSidesOS.Any(rhs => rhs.LeftContextOA is not null || rhs.RightContextOA is not null);
        var guidance = hasContext
            ? "Keep 'simultaneous' if overlapping self-feeding on the unchanged string is intended (FieldWorks and HermitCrab support it). " +
              "If a boundary or asymmetric context makes directional application equivalent, switch direction to 'left-to-right' (or 'right-to-left') so PanGloss's Affected Set screen can admit it."
            : "Keep 'simultaneous' if overlapping self-feeding on the unchanged string is intended (FieldWorks and HermitCrab support it). " +
              "Otherwise switch direction to 'left-to-right' (or 'right-to-left') so PanGloss's Affected Set screen can admit it.";
        return new GrammarWarning(GrammarDiagnosticLevel.Warning, Label, [subject], [], description)
        {
            Code = GrammarFindingCodes.OverlappingSimultaneousMultiTokenFocus,
            Group = "Phonological rules",
            Title = Label,
            Description = description,
            Explanation = "PanGloss's Affected Set screen cannot compile a simultaneous rule with a multi-token focus whose sites may overlap " +
                "(construct.overlapping-simultaneous-multi-token-focus), so Trials fall back to whole-corpus parsing instead of an Affected Set screen.",
            Guidance = guidance,
            Origin = GrammarFindingOrigin.Check,
            Scope = GrammarSubjectStatus.Object,
        };
    }
}
