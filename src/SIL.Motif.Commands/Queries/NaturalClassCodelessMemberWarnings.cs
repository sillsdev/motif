using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>Reports natural classes that hold a phoneme without a usable vernacular code, which the parser's loader drops whole.</summary>
internal static class NaturalClassCodelessMemberWarnings
{
    internal static GrammarCheckResponse AddTo(GrammarCheckResponse check, LcmCache cache)
    {
        var warnings = new List<GrammarWarning>();
        foreach (var naturalClass in cache.LangProject.PhonologicalDataOA.NaturalClassesOS.OfType<IPhNCSegments>())
        {
            var className = naturalClass.Name.BestAnalysisAlternative.Text;
            var abbreviation = naturalClass.Abbreviation.BestAnalysisAlternative.Text;
            var classLabel = string.IsNullOrWhiteSpace(abbreviation) ? className : abbreviation;
            foreach (var phoneme in naturalClass.SegmentsRC.OfType<IPhPhoneme>()
                         .Where(member => !member.CodesOS.Any(code => !string.IsNullOrEmpty(code.Representation.get_String(cache.DefaultVernWs)?.Text))).OrderBy(member => member.Guid))
            {
                var name = phoneme.Name.BestAnalysisAlternative.Text;
                var label = string.IsNullOrWhiteSpace(name) || name == "***" ? CanonicalId.FromGuid(phoneme.Guid).Value : name;
                var subject = new GrammarWarningPart($"Phoneme '{label}'", GrammarWarningPartRole.Object,
                    CanonicalId.FromGuid(phoneme.Guid).Value, phoneme.ClassName)
                {
                    Title = label,
                    SubjectGuid = phoneme.Guid.ToString("D"),
                    Status = GrammarSubjectStatus.Object,
                };
                var description = $"Natural class '{classLabel}' holds phoneme '{label}', which has no usable vernacular code.";
                warnings.Add(new GrammarWarning(GrammarDiagnosticLevel.Warning, "Natural class member has no code",
                    [subject], [], description)
                {
                    Code = GrammarFindingCodes.NaturalClassMemberWithoutCode,
                    Group = "Sound inventory",
                    Title = "Natural class member has no code",
                    Description = description,
                    Explanation = "The parser's loader skips a code-less member and drops the whole natural class silently; " +
                        "an allomorph environment that uses the class is dropped.",
                    Guidance = $"Give phoneme {CanonicalId.FromGuid(phoneme.Guid).Value} a code with compose-edit-phoneme, " +
                        "or remove it from the class with compose-edit-natural-class.",
                    Origin = GrammarFindingOrigin.Check,
                    Scope = GrammarSubjectStatus.Object,
                });
            }
        }
        if (warnings.Count == 0) return check;
        return check with
        {
            Findings = check.Findings.Concat(warnings).ToArray(),
            Summary = check.Summary.Append(new GrammarWarningSummary(GrammarFindingCodes.NaturalClassMemberWithoutCode,
                "Natural class member has no code", GrammarDiagnosticLevel.Warning, warnings.Count)).ToArray(),
        };
    }
}
