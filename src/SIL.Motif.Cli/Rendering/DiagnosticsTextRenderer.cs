using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalyses;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Projection.Rendering;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Cli.Rendering;

/// <summary>Human text renderers for forms queries, phonology examples, traces, warnings, grammar checks, and object inspection.</summary>
internal static class DiagnosticsTextRenderer
{
    internal static string RenderFormsQuery(FormsQueryResponse response)
    {
        var result = response.Result;
        var text = new StringBuilder();
        text.AppendLine($"Query results from Trial {response.TrialId}" +
            (response.IsStale ? " (stale evidence)." : "."));
        if (response.UnresolvedVariants > 0)
            text.AppendLine($"Unresolved variants: {response.UnresolvedVariants:N0}.");
        foreach (var note in response.NotMeasured.Take(CliTextFormatting.TextListLimit)) text.AppendLine("Not measured: " + note);
        CliTextFormatting.AppendTextListOverflow(text, response.NotMeasured.Count, CliTextFormatting.TextListLimit);
        if (response.Sides is { } sides)
            foreach (var state in sides.States)
                if (!string.IsNullOrWhiteSpace(state.Note))
                    text.AppendLine($"State {state.Side} ({(string.IsNullOrWhiteSpace(state.Label) ? state.Side : state.Label)}): {state.Note}");
        foreach (var row in result.Rows.Take(CliTextFormatting.TextListLimit))
            text.AppendLine($"  {row.Form} ({row.Kind}) from {row.Base}" +
                (row.Tokens is { } tokens ? $"; {tokens:N0} tokens" : string.Empty));
        CliTextFormatting.AppendTextListOverflow(text, result.Rows.Count, CliTextFormatting.TextListLimit);
        foreach (var group in result.Groups.Take(CliTextFormatting.TextListLimit))
            text.AppendLine($"  {string.Join(" / ", group.Key)}: {group.Count:N0}" +
                (group.Tokens is { } tokens ? $" ({tokens:N0} tokens)" : string.Empty));
        CliTextFormatting.AppendTextListOverflow(text, result.Groups.Count, CliTextFormatting.TextListLimit);
        foreach (var item in (result.Items ?? []).Take(CliTextFormatting.TextListLimit))
        {
            text.AppendLine("  " + item.Id + ": " + string.Join("; ", item.Values.Take(CliTextFormatting.TextListLimit).Select(pair =>
                pair.Key + "=" + string.Join(", ", pair.Value.Take(CliTextFormatting.TextListLimit)) +
                (pair.Value.Length > CliTextFormatting.TextListLimit
                    ? $"; and {pair.Value.Length - CliTextFormatting.TextListLimit:N0} more values; use --json for all"
                    : string.Empty))));
            CliTextFormatting.AppendTextListOverflow(text, item.Values.Count, CliTextFormatting.TextListLimit);
        }
        CliTextFormatting.AppendTextListOverflow(text, result.Items?.Count ?? 0, CliTextFormatting.TextListLimit);
        foreach (var id in result.Ids.Take(CliTextFormatting.TextListLimit)) text.AppendLine("  Id: " + id);
        CliTextFormatting.AppendTextListOverflow(text, result.Ids.Count, CliTextFormatting.TextListLimit);
        if (result.Truncated is { } cutRows)
            text.AppendLine($"TRUNCATED: --limit left out {cutRows.Rows:N0} of {cutRows.Total:N0} rows. Next: raise --limit or drop it to read them all.");
        if (result.Rows.Count == 0 && result.Groups.Count == 0 && (result.Items is null || result.Items.Count == 0) &&
            result.Ids.Count == 0)
            text.AppendLine("No matching forms.");
        return text.ToString();
    }

    internal static string RenderWordReadState(WordReadStateResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Read occurrences: {response.ReadOccurrences.Count:N0}; " +
            $"skipped without a current parse: {response.SkippedOccurrences.Count:N0}; " +
            $"Baseline: {(response.HasBaseline ? "available" : "none")}.");
        foreach (var occurrence in response.ReadOccurrences.Take(CliTextFormatting.TextListLimit))
            text.AppendLine($"  Text {occurrence.TextId}, paragraph {occurrence.ParagraphId}, " +
                $"segment {occurrence.SegmentId}, position {occurrence.Index}.");
        CliTextFormatting.AppendTextListOverflow(text, response.ReadOccurrences.Count, CliTextFormatting.TextListLimit);
        foreach (var occurrence in response.SkippedOccurrences.Take(CliTextFormatting.TextListLimit))
            text.AppendLine($"  Skipped Text {occurrence.TextId}, paragraph {occurrence.ParagraphId}, " +
                $"segment {occurrence.SegmentId}, position {occurrence.Index}.");
        CliTextFormatting.AppendTextListOverflow(text, response.SkippedOccurrences.Count, CliTextFormatting.TextListLimit);
        return text.ToString();
    }

    internal static string RenderPhonologyExamplesSaved(PhonologyExamplesSavedResponse response)
    {
        var set = response.ExampleSet;
        return $"Saved phonology Example Set '{set.Name}' revision {set.Revision.RevisionId} " +
            $"with {set.Revision.ExampleCount} examples." + Environment.NewLine +
            response.EntryVerification switch
            {
                "verified" => "FieldWorks entries: found in the current Baseline." + Environment.NewLine,
                "not-verified-no-baseline" => "FieldWorks entries: not checked, because no Baseline is captured." + Environment.NewLine,
                "not-verified-baseline-file-missing" => "FieldWorks entries: not checked, because the Baseline file is missing or unreadable." + Environment.NewLine,
                _ => "",
            };
    }

    internal static string RenderPhonologyExamplesList(PhonologyExamplesListResponse response)
    {
        if (response.Items.Count == 0) return "No phonology Example Sets are saved." + Environment.NewLine;
        var builder = new StringBuilder();
        foreach (var set in response.Items)
            builder.AppendLine($"{set.Name}  {set.Revision.RevisionId}  {set.Revision.ExampleCount} examples");
        CliTextFormatting.AppendNextCursor(builder, response.NextCursor);
        return builder.ToString();
    }

    internal static string RenderPhonologyExamplesPage(PhonologyExamplesPageResponse response)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"{response.ExampleSet.Name}  {response.ExampleSet.Revision.RevisionId}");
        foreach (var example in response.Items)
        {
            builder.AppendLine($"{example.Id}: {example.Underlying} → {string.Join(" | ", example.Expected)}");
            builder.AppendLine("  Context: " + (example.Context switch
            {
                PhonologyGenerationContext.HcXmlEntry hc => $"HC XML entry {hc.EntryId}",
                PhonologyGenerationContext.FwdataEntry fw => $"FieldWorks entry {fw.EntryGuid}; MSA {fw.MsaGuid} ({fw.MsaClass})",
                _ => "unknown",
            }));
            if (example.Citation is { } citation)
                builder.AppendLine("  Citation: " + citation.Source +
                    (citation.Locator is null ? "" : ", " + citation.Locator));
        }
        CliTextFormatting.AppendNextCursor(builder, response.NextCursor);
        return builder.ToString();
    }

    internal static string RenderPhonologyResultsPage(PhonologyResultsPageResponse response)
    {
        var builder = new StringBuilder();
        AppendPhonologyCheckHeader(builder, response.Assessment);
        foreach (var item in response.Items)
        {
            builder.AppendLine(item.Evidence switch
            {
                PhonologyRowSummary.Produced row =>
                    $"{item.Example.Id}: {item.Example.Underlying} → {string.Join(" | ", item.Example.Expected)}  " +
                    $"{row.Disposition.ToString().ToLowerInvariant()} ({row.Completion.ToString().ToLowerInvariant()})" +
                    (row.Observed is null ? "" : "  observed " + row.Observed) +
                    $"  rules applied {row.AppliedRuleCount}" +
                    (row.AppliedRulesOmitted > 0 ? $" ({row.AppliedRulesOmitted} not listed here)" : ""),
                PhonologyRowSummary.Unavailable row =>
                    $"{item.Example.Id}: unavailable ({row.Reason.ToString().ToLowerInvariant()}): {row.Detail}",
                _ => $"{item.Example.Id}: unknown",
            });
        }
        CliTextFormatting.AppendNextCursor(builder, response.NextCursor);
        return builder.ToString();
    }

    internal static string RenderPhonologyExampleResult(PhonologyExampleResultResponse response)
    {
        var builder = new StringBuilder();
        AppendPhonologyCheckHeader(builder, response.Assessment);
        var example = response.Result.Example;
        builder.AppendLine($"{example.Id}: {example.Underlying} → {string.Join(" | ", example.Expected)}");
        switch (response.Result.Evidence)
        {
            case PhonologyRowEvidence.Produced row:
                builder.AppendLine($"  {row.Disposition.ToString().ToLowerInvariant()} " +
                    $"({row.Completion.ToString().ToLowerInvariant()}); observed " + (row.Observed ?? "nothing"));
                builder.AppendLine("  Ordered rules: " + string.Join(", ", row.OrderedRuleIds));
                builder.AppendLine("  Visited rules: " + string.Join(", ", row.VisitedRuleIds));
                builder.AppendLine("  Applied rules: " + string.Join(", ", row.AppliedRuleIds));
                break;
            case PhonologyRowEvidence.Unavailable row:
                builder.AppendLine($"  unavailable ({row.Reason.ToString().ToLowerInvariant()}): {row.Detail}");
                break;
        }
        return builder.ToString();
    }

    private static void AppendPhonologyCheckHeader(StringBuilder builder, PhonologyAssessmentHeader header)
    {
        builder.AppendLine($"Phonology check {header.AssessmentId} of '{header.ExampleSet.Name}' " +
            $"revision {header.ExampleSet.Revision.RevisionId}. Advisory evidence: it does not change Readiness or Apply.");
        builder.AppendLine(header.Invocation switch
        {
            PhonologyInvocationBinding.Produced p =>
                $"  {p.AgreeCount} agree, {p.DisagreeCount} disagree, {p.UnavailableCount} unavailable.",
            PhonologyInvocationBinding.Unavailable u =>
                $"  Not measured ({u.Reason.ToString().ToLowerInvariant()}): {u.Detail}",
            _ => "  Unknown invocation.",
        });
    }

    internal static string RenderFormsTransduce(FormsTransduceResponse r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(r.Written
            ? $"Staged {r.Filled} writes of '{r.To}' from '{r.From}' with {r.Converter} in Draft '{r.Draft}'; Finish it, Dry Run, Trial and Apply."
            : $"Dry run: {r.Filled} forms of '{r.To}' would be filled from '{r.From}' with {r.Converter}; nothing was written (add --write --draft <name>).");
        if (r.RulesSha256 is not null) sb.AppendLine($"  converter rules sha256 {r.RulesSha256}");
        sb.AppendLine($"  filled {r.Filled}, skipped {r.Skipped}, failed {r.Failed}");
        foreach (var kind in r.ByKind)
            sb.AppendLine($"  {kind.Kind}: filled {kind.Filled}, skipped {kind.Skipped}, failed {kind.Failed}");
        foreach (var example in r.Examples)
            sb.AppendLine($"  {example.Kind} ({example.Outcome}): {example.Source} -> {example.Result}");
        return sb.ToString();
    }

    internal static string RenderLexicalEntries(LexicalEntryResponse response)
    {
        var text = new StringBuilder();
        foreach (var lookup in response.Lookups)
        {
            if (!lookup.Found)
            {
                text.AppendLine($"{lookup.Id}: not in the Baseline as an entry or a sense");
                continue;
            }
            text.AppendLine($"{lookup.Headword ?? "(no headword)"} ({lookup.EntryId})");
            foreach (var sense in lookup.Senses)
                text.AppendLine($"  {(sense.SenseId == lookup.SenseId ? "*" : " ")} {sense.Outline} {sense.Gloss ?? "(no gloss)"} ({sense.SenseId})");
        }
        text.AppendLine($"Baseline: {response.Baseline.BundleDigest}; FieldWorks source save {response.SourceLastWriteUtc:O}");
        return text.ToString();
    }

    internal static string RenderWordContext(WordContextResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Word: {response.Word}");
        if (!response.HasBaseline)
        {
            text.AppendLine("No Baseline has been captured; word membership and stored analyses are unknown.");
            text.AppendLine("Run: motif baseline capture --project <fwdata>");
            return text.ToString();
        }
        text.AppendLine($"Baseline: {response.Baseline?.BundleDigest ?? "identity not recorded"}");
        text.AppendLine($"Captured: {response.Baseline?.CapturedUtc ?? "not recorded"}");
        text.AppendLine($"FieldWorks source save: {response.SourceLastWriteUtc?.ToString("O") ?? "not recorded"}");
        if (response.IsStale) text.AppendLine("FieldWorks saved since; these analyses remain the captured Baseline's.");
        text.AppendLine(response.IsInFieldWorks switch
        {
            true => "Present in the captured FieldWorks Baseline",
            false => "Absent from the captured FieldWorks Baseline",
            _ => "Word membership not recorded",
        });
        foreach (var analysis in response.Analyses)
        {
            var opinion = analysis.StoredAnalysisOpinion switch
            {
                "approved" => "Approved",
                "disapproved" => "Disapproved",
                "candidate" => "Unknown",
                _ => "Opinion not recorded",
            };
            text.AppendLine($"  {opinion}: {analysis.StoredAnalysisId ?? "identity not recorded"} " +
                string.Join(" + ", analysis.Morphs.Select(morph => $"{morph.Form} {morph.Gloss}")));
        }
        if (response.Analyses.Count == 0) text.AppendLine("No stored analyses in the captured FieldWorks Baseline");
        if (response.WordAnalysesLink is { } link) text.AppendLine($"Word Analyses: {link}");
        return text.ToString();
    }

    internal static string RenderWarnings(WarningsResponse response)
    {
        if (!response.HasBaseline)
            return "No Baseline has been captured. Run: motif baseline capture --project <fwdata>" + Environment.NewLine;
        if (!response.HasCheck)
            return "Grammar not checked yet for this Baseline. Run: motif grammar check --project <fwdata>" +
                Environment.NewLine;
        var text = new StringBuilder();
        text.AppendLine($"Grammar findings: {response.TotalCount:N0} " +
            $"({CliTextFormatting.CountLabel(response.ErrorCount, "error", "errors")}, {CliTextFormatting.CountLabel(response.WarningCount, "warning", "warnings")}, " +
            $"{response.InformationCount:N0} information)");
        text.AppendLine(CliTextFormatting.CheckedInventory(response.CheckedLexemeCount, response.CheckedRuleCount));
        foreach (var advisory in response.Advisories)
            text.AppendLine($"Advisory: {advisory.Message}");
        if (response.YourWords is { } touched)
        {
            text.AppendLine(TouchedLine(touched));
            if (CandidateLine(touched.ByMembershipOnly, touched.BySpellingOnly) is { } candidates)
                text.AppendLine($"Not counted: {candidates}");
        }
        foreach (var kind in response.ByKind.Take(CliTextFormatting.KindRowLimit))
        {
            text.AppendLine($"  {kind.Code}: {kind.Count:N0} {kind.Level.ToWireValue()}" +
                (kind.YourWords is not { } words ? string.Empty : kind.WordAttributionComplete == true
                    ? $", {words:N0} of your words" : words == 0 ? ", no known matches; incomplete"
                    : $", at least {words:N0} of your words; incomplete"));
            if (CandidateLine(kind.ByMembershipOnly ?? 0, kind.BySpellingOnly ?? 0) is { } candidates)
                text.AppendLine($"    Not counted: {candidates}");
        }
        AppendMoreKinds(text, response.ByKind.Count);
        foreach (var finding in response.Findings)
        {
            text.AppendLine($"  {finding.Text}");
            if (finding.Explanation is { Length: > 0 } explanation) text.AppendLine($"    {explanation}");
            if (finding.Guidance is { Length: > 0 } guidance) text.AppendLine($"    {guidance}");
            foreach (var place in finding.FieldWorksPlaces)
                text.AppendLine($"    In FieldWorks: {place.Describe(FieldWorksLinks.ToolName)}");
            foreach (var subject in finding.Subject)
            {
                var state = subject.Status switch
                {
                    GrammarSubjectStatus.UnresolvedReference => "unresolved reference",
                    GrammarSubjectStatus.ProjectSettings => "project setting",
                    _ => "object",
                };
                text.AppendLine($"    {subject.Text} ({state})" + (subject.Field is { } field ? $" > {field}" : ""));
                if (subject.LinkStatus == FieldWorksLinkStatus.Unavailable)
                    text.AppendLine($"      FieldWorks link unavailable: {subject.LinkReason switch
                    {
                        FieldWorksLinkReason.UnresolvedReference => "the referenced item is absent or unusable as the expected class",
                        FieldWorksLinkReason.ProjectSettings => "a project setting has no individual FieldWorks object",
                        FieldWorksLinkReason.MissingProject => "no FieldWorks project name supplied",
                        FieldWorksLinkReason.GuidNotRecorded => "source item has no FieldWorks GUID",
                        FieldWorksLinkReason.InvalidGuid => "source item has an invalid FieldWorks GUID",
                        FieldWorksLinkReason.UnsupportedKind => "source item has no verified FieldWorks tool",
                        _ => "reason not recorded",
                    }}");
            }
            if (finding.HelpUrl is { } helpUrl) text.AppendLine($"    PanGloss reference: {helpUrl}");
            text.AppendLine($"    {YourWordsLine(finding)}");
            var limits = finding.AttributionLimits.Where(reason => reason != finding.AttributionReason).ToArray();
            if (limits.Length > 0)
                text.AppendLine($"    Attribution limits: {string.Join("; ", limits.Select(AttributionLimitText))}");
            if (finding.YourWords is { } yours)
            {
                var members = yours.Match == WarningWordsMatch.Membership ? yours.Words : yours.MembershipCandidates;
                var spelled = yours.Match == WarningWordsMatch.Spelling ? yours.Words : yours.SpellingCandidates;
                if (members.Count > 0)
                    text.AppendLine($"    Membership candidates; not confirmed uses of the named object: {WordList(members)}");
                if (spelled.Count > 0)
                    text.AppendLine($"    Spelling candidates; not confirmed uses of the phoneme: {WordList(spelled)}");
            }
        }
        AppendFindingsPage(text, response.FindingsOffset, response.Findings.Count, response.FindingsTotal, response.NextCursor, response.NextStep);
        return text.ToString();
    }

    private static void AppendMoreKinds(StringBuilder text, int kinds)
    {
        if (kinds > CliTextFormatting.KindRowLimit)
            text.AppendLine($"  and {kinds - CliTextFormatting.KindRowLimit:N0} more finding codes; --json lists every one.");
    }

    private static void AppendFindingsPage(StringBuilder text, int? offset, int shown, int? total, string? next, string? step)
    {
        if (offset is not { } from || total is not { } all) return;
        text.AppendLine(shown == 0
            ? $"No findings at offset {from} of {all:N0}."
            : $"Showing findings {from + 1:N0}-{from + shown:N0} of {all:N0}.");
        if (next is { } following)
            text.AppendLine($"Next: {step ?? $"--cursor {following} --limit {shown}"}.");
    }

    internal static string TouchedLine(WarningWordsTouched touched) => touched.IsComplete
        ? $"{touched.Words:N0} of your words use something a finding names ({touched.NoParse:N0} don't parse)"
        : (touched.Words == 0 ? "No known word matches" :
            $"At least {touched.Words:N0} of your words use something a finding names ({touched.NoParse:N0} don't parse)") +
          (touched.AttributionLimits.Count > 0 ? "; some named connections could not be followed"
              : "; word evidence is unavailable for some findings");

    internal static string? CandidateLine(int members, int spelled)
    {
        var parts = new List<string>();
        if (members > 0) parts.Add($"{members:N0} membership candidates");
        if (spelled > 0) parts.Add($"{spelled:N0} spelling candidates; not confirmed uses of the phoneme");
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static string YourWordsLine(GrammarWarning finding) => finding.AttributionState switch
    {
        WarningAttributionState.ExactUses => "Your words: " + WordList(finding.YourWords!.Words),
        WarningAttributionState.MembershipCandidates => "Your words: membership candidates only",
        WarningAttributionState.SpellingCandidates => "Your words: spelling candidates only",
        WarningAttributionState.NoneInSelection => "Your words: none in the Selection",
        WarningAttributionState.ProjectWide => "Your words: project-wide; no word attribution",
        WarningAttributionState.MissingObject => "Your words: missing object; " + (finding.AttributionReason switch
        {
            WarningAttributionReason.UnresolvedReference => "PanGloss recorded an unresolved reference",
            WarningAttributionReason.WrongClass => "its GUID belongs to a different FieldWorks class",
            _ => "its GUID is absent from the checked Baseline",
        }),
        WarningAttributionState.UnresolvedIdentity => "Your words: unresolved identity; " + (finding.AttributionReason switch
        {
            WarningAttributionReason.NamedWithoutProjectGuid => "the named subject has no project GUID",
            WarningAttributionReason.UnresolvedEnvironmentNotation => "environment notation does not identify a natural-class object",
            WarningAttributionReason.UnsupportedKind => "the named class has no supported route to words",
            _ => "PanGloss names no subject",
        }),
        _ => "Your words: evidence unavailable; no usable stored Parse all words",
    };

    private static string AttributionLimitText(WarningAttributionReason reason) => reason switch
    {
        WarningAttributionReason.UnresolvedEnvironmentNotation => "environment notation does not identify a natural-class object",
        WarningAttributionReason.UnsupportedKind => "an owner's class has no supported route to words",
        WarningAttributionReason.NoWordAttribution => "an owner has no word attribution",
        WarningAttributionReason.UnresolvedReference => "PanGloss recorded an unresolved reference",
        WarningAttributionReason.StaleGuid => "a subject's GUID is absent from the checked Baseline",
        WarningAttributionReason.WrongClass => "a subject's GUID belongs to a different FieldWorks class",
        WarningAttributionReason.NamedWithoutProjectGuid => "a named subject has no project GUID",
        _ => "PanGloss names no subject",
    };

    private static string WordList(IReadOnlyList<ObjectUseWord> words)
    {
        const int shown = 10;
        var listed = string.Join(", ", words.Take(shown).Select(word => $"{word.Row.Word} ({word.Row.Meaning})"));
        return words.Count > shown ? $"{listed} and {words.Count - shown:N0} more" : listed;
    }

    internal static string RenderGrammarCheck(GrammarCheckResponse response)
    {
        if (!response.HasBaseline)
            return "No Baseline has been captured. Run: motif baseline capture --project <fwdata>" + Environment.NewLine;

        var errorCount = response.ErrorTotal ?? response.Findings.Count(finding => finding.Severity == GrammarDiagnosticLevel.Error);
        var warningCount = response.WarningTotal ?? response.Findings.Count(finding => finding.Severity == GrammarDiagnosticLevel.Warning);
        var informationCount = response.InformationTotal ??
            response.Findings.Count(finding => finding.Severity == GrammarDiagnosticLevel.Information);
        var text = new StringBuilder();
        text.AppendLine($"Grammar findings: {response.FindingsTotal ?? response.Findings.Count:N0} " +
            $"({CliTextFormatting.CountLabel(errorCount, "error", "errors")}, {CliTextFormatting.CountLabel(warningCount, "warning", "warnings")}, " +
            $"{informationCount:N0} information)");
        text.AppendLine(CliTextFormatting.CheckedInventory(response.CheckedLexemeCount, response.CheckedRuleCount));
        foreach (var advisory in response.Advisories)
            text.AppendLine($"Advisory: {advisory.Message}");
        if (response.TranslationReadiness is { } readiness) AppendTranslationReadiness(text, readiness);
        if (response.MultiReadingTypes is { } multi) AppendMultiReadingTypes(text, multi);
        foreach (var summary in response.Summary.Take(CliTextFormatting.KindRowLimit))
            text.AppendLine($"  {summary.Code}: {summary.Count:N0} {summary.Level.ToWireValue()}");
        AppendMoreKinds(text, response.Summary.Count);
        foreach (var finding in response.Findings)
            text.AppendLine($"  {finding.Text}");
        AppendFindingsPage(text, response.FindingsOffset, response.Findings.Count, response.FindingsTotal, response.NextCursor, response.NextStep);
        return text.ToString();
    }

    private static void AppendMultiReadingTypes(StringBuilder text, MultiReadingTypes multi)
    {
        text.AppendLine($"Word types with more than one reading: {multi.Types:N0} of {multi.MeasuredTypes:N0}");
        foreach (var group in multi.Groups.Take(CliTextFormatting.KindRowLimit))
            text.AppendLine($"  {group.Pattern}: {group.Types:N0} ({string.Join(", ", group.Examples)})");
        if (multi.Groups.Count > CliTextFormatting.KindRowLimit)
            text.AppendLine($"  and {multi.Groups.Count - CliTextFormatting.KindRowLimit:N0} more patterns; --json lists every one");
    }

    private static void AppendTranslationReadiness(StringBuilder text, TranslationReadinessReport readiness)
    {
        var infl = readiness.InflectionFeatures;
        var deriv = readiness.DerivationalTransitions;
        var stems = readiness.Stems;
        if (infl.TotalFeatureValues == 0 && deriv.Total == 0 && stems.Total == 0)
            return;
        text.AppendLine("Translation readiness (advisory):");
        if (infl.TotalFeatureValues > 0)
        {
            var pct = infl.CoveragePercent is { } p ? $"{p:0.0}%" : "n/a";
            var unmapped = infl.TopUnmappedTags.Count == 0
                ? string.Empty
                : $"; unmapped: {string.Join(", ", infl.TopUnmappedTags.Select(t => $"{t.Tag} ({t.Count})"))}";
            text.AppendLine($"  Inflection features: {infl.MappedFeatureValues:N0}/{infl.TotalFeatureValues:N0} mapped " +
                $"({pct}; catalog: {infl.MappedByCatalogSourceId:N0}, Leipzig: {infl.MappedByLeipzig:N0}){unmapped}");
        }
        if (deriv.Total > 0)
            text.AppendLine($"  Derivational transitions: {deriv.Complete:N0}/{deriv.Total:N0} complete " +
                $"(missing from POS: {deriv.MissingFromPos:N0}, " +
                $"English gloss: {deriv.MissingEnglishGloss:N0})");
        if (stems.Total > 0)
        {
            var glossPct = stems.EnglishGlossCoveragePercent is { } g ? $"{g:0.0}%" : "n/a";
            var posPct = stems.PosCatalogSourceIdCoveragePercent is { } c ? $"{c:0.0}%" : "n/a";
            text.AppendLine($"  Stems: {stems.Total:N0} total; missing English gloss/definition: " +
                $"{stems.MissingEnglishGlossOrDefinition:N0} ({glossPct} covered); " +
                $"missing POS CatalogSourceId: {stems.MissingStandardPosCatalogSourceId:N0} ({posPct} covered)");
        }
    }

    // The words that use the object, the words it ran in, then what the asked-about words share.
    internal static string RenderUses(ObjectUsesResponse response)
    {
        var text = new StringBuilder();
        var name = response.Ref?.Label ?? response.Ref?.TimingKey ?? response.Ref?.GrammaticalInfoId ?? response.Ref?.AllomorphId;
        text.AppendLine(name is null ? $"Uses ({response.AssessmentId})" : $"Uses of {name} ({response.AssessmentId})");
        if (response.IsStale)
            text.AppendLine("  Warning: FieldWorks has changed since the current Baseline.");
        if (response.Facts is { } facts)
            AppendFacts(text, facts);
        if (response.Uses is { } uses)
            AppendUseWords(text, "Your words that use it", uses);
        if (response.Shared is { } shared)
        {
            text.AppendLine(shared.Count == 0 ? "  These words share no morpheme." : "  What these words share:");
            foreach (var morpheme in shared)
                text.AppendLine($"    {morpheme.Morpheme.Form} {morpheme.Morpheme.Gloss}: {CliTextFormatting.CountLabel(morpheme.Count, "word", "words")} " +
                    $"({string.Join(", ", morpheme.Words)})");
        }
        if (response.UnknownWords.Count > 0)
            text.AppendLine("  Not in this Assessment: " + string.Join(", ", response.UnknownWords));
        return text.ToString();
    }

    internal static string RenderInspect(InspectResponse response)
    {
        var text = new StringBuilder();
        var subject = response.Subject;
        var name = subject.Label ?? subject.TimingKey?.Key ?? subject.AllomorphId ?? subject.GrammaticalInfoId ??
            subject.ObjectId ?? subject.WarningCode;
        var kind = subject.Kind.ToString().ToLowerInvariant();
        text.AppendLine($"Inspect {kind} {name}" + response.Resolution switch
        {
            InspectorResolution.Resolved => "",
            InspectorResolution.NotInBaseline => ": not in the Baseline",
            InspectorResolution.Contradictory => ": the names given belong to different FieldWorks objects",
            InspectorResolution.NotAuthored => ": no FieldWorks identity",
            InspectorResolution.NoBaseline => ": no Baseline yet",
            _ => "",
        });
        if (response.IsStale)
            text.AppendLine("  Warning: FieldWorks has changed since the current Baseline.");
        if (Section(text, "In FieldWorks", response.Facts) is { } facts) AppendFacts(text, facts);
        if (Section(text, "Your words that use it", response.Uses) is { } uses) AppendUseWords(text, "Your words that use it", uses);
        if (Section(text, "Warnings that name it", response.Warnings) is { } warnings)
        {
            text.AppendLine($"  Warnings that name it: {warnings.Count:N0}");
            foreach (var finding in warnings)
                text.AppendLine($"    {finding.Group ?? finding.CodeLabel}: {(finding.Description.Length > 0 ? finding.Description : finding.Text)}");
        }
        return text.ToString();
    }

    // A section not requested prints nothing; one that could not be read says so, with its reason.
    private static T? Section<T>(StringBuilder text, string heading, InspectorSection<T> section) where T : class
    {
        if (section.Status == InspectorSectionStatus.Available) return section.Value;
        if (section.Status != InspectorSectionStatus.NotRequested)
            text.AppendLine($"  {heading}: {(section.Status == InspectorSectionStatus.Absent ? "absent" : "not read for this kind")} ({section.Reason})");
        return null;
    }

    private static void AppendFacts(StringBuilder text, ObjectFacts facts)
    {
        static string In(TraceFieldWorksTarget? target) => target is null ? "" : ", in " + target.ToolName;
        static string Joined(params string?[] parts) => string.Join(", ", parts.Where(part => !string.IsNullOrEmpty(part)));
        text.AppendLine("  In FieldWorks, from the Baseline:");
        if (facts.Entry is { } entry)
            text.AppendLine($"    Entry: {entry.Headword}" + (entry.MorphType is null ? "" : $" ({entry.MorphType})") + In(entry.FieldWorks));
        foreach (var sense in facts.Senses)
            text.AppendLine($"    Sense {sense.Number}: " + Joined(sense.Gloss, sense.Definition));
        if (facts.GrammaticalInfo is { } info)
        {
            text.AppendLine("    Grammatical info: " + Joined(info.Kind, info.Category?.Name,
                info.ResultCategory is { } result ? "makes " + result.Name : null) + In(info.Category?.FieldWorks));
            foreach (var slot in info.Slots)
                text.AppendLine($"    Slot: {slot.Name}" + (slot.Optional ? " (optional)" : "") +
                    (slot.Templates.Count == 0 ? "" : ", in " + string.Join(", ", slot.Templates.Select(template => template.Name))));
            if (info.RequiredFeatures is { } required) text.AppendLine($"    Requires: {required.Notation}");
            if (info.AddedFeatures is { } added) text.AppendLine($"    Adds: {added.Notation}");
        }
        foreach (var allomorph in facts.Allomorphs)
            text.AppendLine($"    Allomorph: {allomorph.Form}" +
                string.Concat(allomorph.Environments.Select(environment => " " + environment.Notation)) +
                (allomorph.RequiredFeatures is { } needs ? $", requires {needs.Notation}" : "") +
                (allomorph.IsAsked ? " (this one)" : ""));
        if (facts.Rule is { } rule)
            text.AppendLine($"    Rule: {rule.Kind} {rule.Name}" + In(rule.FieldWorks));
    }

    private static void AppendUseWords(StringBuilder text, string heading, ObjectUseWords words)
    {
        text.AppendLine($"  {heading}: {CliTextFormatting.CountLabel(words.Words.Count, "word", "words")}" + (words.ByMeaning.Count == 0 ? "" :
            " (" + string.Join(", ", words.ByMeaning.Select(meaning => $"{meaning.Meaning} {meaning.Words:N0}")) + ")"));
        foreach (var word in words.Words)
        {
            text.AppendLine($"    {word.Row.Word}: {word.Row.Meaning}");
            if (word.Row.MeaningDetail.Length > 0) text.AppendLine("      " + word.Row.MeaningDetail);
        }
        if (words.NotCountingDisapproved > 0)
            text.AppendLine($"    Not counting {words.NotCountingDisapproved:N0} disapproved");
    }

    internal static string RenderRejectionTrace(RejectionTraceResponse response)
    {
        var text = new StringBuilder();
        var parsed = response.MorphLine.Count > 0;
        text.AppendLine($"{(parsed ? "Parse and rejection trace" : "Rejection trace")} of {response.Input} against {response.TracedAgainst}: {response.Search.Description}, " +
            $"{response.Outputs.Count:N0} output(s), {response.Bound.PathsShown:N0} of {response.Bound.TerminalPathsRetained:N0} retained path(s) shown.");
        foreach (var line in response.MorphLine)
        {
            text.AppendLine($"  Parse {line.OutputId}: {line.Text}");
            foreach (var morph in line.Morphs)
            {
                var grammar = string.Join(", ", new[] { morph.Category, morph.InflectionClass is { } klass ? "class " + klass : null }.OfType<string>());
                text.AppendLine($"    {morph.Form ?? "?"}  {(morph.Gloss is { } gloss ? "'" + gloss + "'" : "(no gloss)")}  {morph.Kind ?? "unknown"}" +
                    (grammar.Length > 0 ? $"  {grammar}" : "") + $"  entry {morph.Entry ?? "unknown"}  msa {morph.Msa ?? "unknown"}");
            }
        }
        if (parsed && response.Paths.Any(path => path.Outcome != "accepted"))
            text.AppendLine("  Paths that stopped (rejected or cut), shown beside the parse above:");
        foreach (var path in response.Paths)
        {
            text.AppendLine($"  Path {path.PathId} ({path.Outcome}, {path.Attribution}): {path.Sentence}");
            if (path.EarliestRejection is { } stop)
            {
                var subject = stop.Subject.Resolved
                    ? string.Join(", ", stop.Subject.Ids.Where(id => id.IsSubject).Select(id => id.Id))
                    : stop.Subject.Unknown ?? "unknown";
                text.AppendLine($"    Stopped by {stop.Reason} at {stop.Stage}; subject {stop.Subject.Kind} {subject}");
            }
        }
        foreach (var note in response.Notes) text.AppendLine("  " + note);
        if (response.Bound.Truncated)
            text.AppendLine($"  Left out here: {response.Bound.PathsOmittedByCap:N0} path(s), {response.Bound.OutputsOmittedByCap:N0} output(s). Raise --max-paths to see more.");
        return text.ToString();
    }

    internal static string TraceJson(WordTraceResponse response) => ProjectionJson.Serialize(StandaloneTraceProjection.ToJsonNode(response));

    // The reading the window shows, in the same order: the answer, why attempts stopped, the path, then every name.
    internal static string RenderTrace(WordTraceResponse response)
    {
        var reading = response.Reading;
        var labels = new TraceDisplayLabels(reading.Refs);
        var text = new StringBuilder();
        var analyses = reading.Analyses.Count;
        text.AppendLine(response.Parsed
            ? $"Trace of {response.Word}: parsed, {analyses:N0} {(analyses == 1 ? "analysis" : "analyses")}"
            : $"Trace of {response.Word}: no parse");
        text.AppendLine(response.Complete
            ? "  Search: complete"
            : "  Search: stopped early. " + (response.StopReason ?? "The parser did not finish."));
        if (response.LowercaseFailure is { } lowercaseFailure)
            text.AppendLine("  " + lowercaseFailure);
        if (response.Lowercase is { } lowercase)
            text.AppendLine($"  Lowercase form {lowercase.Word}: " + (lowercase.Parsed
                ? $"parsed, {lowercase.Reading.Analyses.Count:N0} {(lowercase.Reading.Analyses.Count == 1 ? "analysis" : "analyses")}"
                : "no parse"));
        if (response.Subject is { } subject)
        {
            text.AppendLine($"  Traced against: {subject.TracedAgainst}, built from {subject.BuiltFrom}.");
            if (response.Before is { } before)
                text.AppendLine("  Before (Baseline): " + (before.Parsed
                    ? $"parsed, {before.Analyses.Count:N0} {(before.Analyses.Count == 1 ? "analysis" : "analyses")}"
                    : "no parse") + (before.Complete ? "" : "; search stopped early. " + (before.StopReason ?? "")));
            if (response.Before is { } beforeAnalyses)
                foreach (var analysis in beforeAnalyses.Analyses) text.AppendLine("    Before analysis: " + analysis);
        }
        if (response.Provenance is { Warning.Length: > 0 } provenance)
            text.AppendLine("  Warning: " + provenance.Warning);
        if (response.HostCapture?.Baseline is { } baseline)
            text.AppendLine($"  {(response.Subject is null ? "Baseline" : "Built on Baseline")}: {baseline.Token.BundleDigest}, captured {baseline.Token.CapturedUtc}, " +
                $"source saved {baseline.SourceLastWriteUtc:O}.");
        else text.AppendLine("  Baseline source not recorded");
        if (response.GrammarSourceAvailability == TraceEvidenceAvailability.NotRecorded)
            text.AppendLine("  Grammar source not recorded");
        if (!response.Parsed)
        {
            foreach (var reason in reading.NoParseReasons)
                text.AppendLine("  No parse reason: " + reason);
            if (reading.NoParseReasons.Count == 0 && reading.StopGroups.Count == 0)
                text.AppendLine("  No reason for the lack of a parse was recorded.");
        }
        else if (RefusedListedStemGuess.StemsOf(reading.RefusedListedStemGuesses) is { Count: > 0 } refusedStems)
        {
            text.AppendLine("  Refused listed stem guess: " + string.Join(", ", refusedStems));
        }
        foreach (var analysis in reading.Analyses)
        {
            foreach (var list in ShownMorphs.Of(analysis.Morphs, analysis.Occurrences))
                text.AppendLine("  Analysis: " + string.Join(" + ", list.Select(MorphText)));
            if (analysis.SplitOfListedEntry is not null) text.AppendLine("    " + CliTextFormatting.SplitsListedEntry);
        }
        if (reading.Attempts.Count == 0) text.AppendLine("  No terminal attempt recorded; tree progress retained");
        foreach (var group in reading.StopGroups)
            text.AppendLine($"  Stopped {group.Count:N0} attempt(s): " +
                (labels.Resolve(group.RuleRefId, group.Rule) is { } name ? name + ": " : "") +
                (group.Explanation ?? (group.ReasonCode is { } code
                    ? $"Recorded reason code {code}: {TraceFailureSentences.Explain(code)} Owner explanation not recorded."
                    : "Reason not recorded. Owner explanation not recorded.")));
        if (reading.RulesOnBestPath.Count > 0)
        {
            text.AppendLine(response.Parsed ? "  Rules on the parse:" : "  Rules on the closest attempt:");
            foreach (var rule in reading.RulesOnBestPath)
                text.AppendLine($"    {rule.Kind} {labels.Resolve(rule.RefId, rule.Rule)}, {rule.Outcome}: {rule.Explanation} " +
                    $"(steps {string.Join(", ", rule.StepIds)})");
        }
        foreach (var step in Walk(reading.Root))
        {
            foreach (var detail in TraceEvidenceDisplay.Details(step).Where(detail =>
                !detail.StartsWith("Recorded template slot:", StringComparison.Ordinal) &&
                !detail.StartsWith("Phonological non-unapplication:", StringComparison.Ordinal) &&
                !detail.StartsWith("Typed rejection operands", StringComparison.Ordinal)))
                text.AppendLine($"  Recorded event {step.EventEvidence?.ProducerStepId ?? step.StepId}: {detail}");
            if (step.FailureEvidence?.Payload is { ValueKind: JsonValueKind.Object } payload)
                foreach (var name in new[] { "requestedShape", "builtShape" })
                    if (payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                        text.AppendLine($"  Recorded {name}: {value.GetString()}");
        }
        if (reading.Refs.Count > 0)
        {
            text.AppendLine("  Names:");
            foreach (var reference in reading.Refs)
                text.AppendLine($"    {reference.Kind} {labels.Resolve(reference.Id, reference.Label)} [{reference.IdentityQuality}]" +
                    (reference.FieldWorks is { } fieldWorks ? $"  opens in {fieldWorks.ToolName}: {fieldWorks.Link}" : ""));
        }
        return text.ToString();

        static IEnumerable<TraceStep> Walk(TraceStep step) =>
            new[] { step }.Concat(step.Children.SelectMany(Walk));

        static string MorphText(TraceMorph morph) =>
            (morph.Form ?? morph.GuessedString ?? "?") + (morph.Gloss is { Length: > 0 } gloss ? $" ({gloss})" : "");
    }
}
