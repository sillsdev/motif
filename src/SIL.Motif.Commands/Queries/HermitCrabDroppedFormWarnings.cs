using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries;

/// <summary>One warning per character that no phoneme spells, naming the forms HermitCrab drops for it.</summary>
internal static class HermitCrabDroppedFormWarnings
{
    private const string Title = "FieldWorks's HermitCrab drops forms";

    internal static GrammarCheckResponse AddTo(GrammarCheckResponse check, LcmCache cache)
    {
        var warnings = HermitCrabUnreadableForms.Read(cache)
            .GroupBy(form => form.Letter, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => Warning(group.Key, group.ToArray()))
            .ToArray();
        if (warnings.Length == 0) return check;

        var summary = check.Summary.ToList();
        summary.Add(new GrammarWarningSummary(GrammarFindingCodes.FormDroppedByHermitCrab, Title,
            GrammarDiagnosticLevel.Warning, warnings.Length));
        return check with { Findings = check.Findings.Concat(warnings).ToArray(), Summary = summary };
    }

    private static GrammarWarning Warning(string letter, IReadOnlyList<UnreadableForm> forms)
    {
        var listed = forms.Take(HermitCrabDrops.MaxListed).ToArray();
        var subjects = listed.Select(form => new GrammarWarningPart($"Entry {form.Headword}",
            GrammarWarningPartRole.Object, CanonicalId.FromGuid(form.EntryId).Value, "LexEntry")
        {
            Title = form.Form,
            Subtitle = form.Headword,
            SubjectGuid = form.EntryId.ToString("D"),
            Status = GrammarSubjectStatus.Object,
        }).ToArray();
        var affixes = forms.Count(form => form.Affix);
        var code = $"U+{Rune.GetRuneAt(letter, 0).Value:X4}";
        var more = forms.Count > listed.Length ? $" and {forms.Count - listed.Length} more" : string.Empty;
        var description = $"Stems: {forms.Count - affixes}, affixes: {affixes} spelled with '{letter}' ({code}), " +
            $"which no phoneme spells: {string.Join(", ", listed.Select(form => form.Form))}{more}.";
        return new GrammarWarning(GrammarDiagnosticLevel.Warning, Title, subjects, [], description)
        {
            Code = GrammarFindingCodes.FormDroppedByHermitCrab,
            Group = "Phonemes",
            Title = Title,
            Description = description,
            Explanation = "FieldWorks's HermitCrab leaves such a form out when it loads the grammar. PanGloss and " +
                "XAmple read it, so words parse here that FieldWorks's HermitCrab does not parse.",
            Guidance = HermitCrabDrops.WayOut,
            Origin = GrammarFindingOrigin.Check,
            Scope = GrammarSubjectStatus.Object,
        };
    }
}
