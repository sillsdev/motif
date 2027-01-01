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

/// <summary>Human text renderers for Parsimony, notebook record-type, and composer-search responses.</summary>
internal static class ParsimonyTextRenderer
{
    private static string ParsimonyThresholdOperatorText(ParsimonyThresholdOperator threshold) => threshold switch
    {
        ParsimonyThresholdOperator.GreaterThan => ">",
        ParsimonyThresholdOperator.GreaterThanOrEqual => ">=",
        ParsimonyThresholdOperator.Equal => "=",
        ParsimonyThresholdOperator.RankedOnly => "ranked-only",
        _ => threshold.ToString(),
    };

    internal static string RenderNotebookRecordTypes(NotebookRecordTypesResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Notebook record types ({response.RecordTypes.Count:N0}):");
        foreach (var type in response.RecordTypes.Take(CliTextFormatting.TextListLimit))
            text.AppendLine($"  {type.Name} ({type.Id})");
        CliTextFormatting.AppendTextListOverflow(text, response.RecordTypes.Count, CliTextFormatting.TextListLimit);
        return text.ToString();
    }

    internal static string RenderParsimonyMeasureCatalog(ParsimonyMeasureCatalogResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Parsimony measure set {response.MeasureSetVersion}: {response.MeasuresTotal ?? response.Measures.Count:N0} measure(s).");
        foreach (var measure in response.Measures)
        {
            text.AppendLine($"  {measure.Id}: {measure.Axis}; {measure.Tier} tier; counts {measure.Unit}; " +
                $"recipe {measure.RecipeLink}." +
                (measure.Partial is null ? string.Empty : " " + measure.Partial));
            text.AppendLine($"    Attaches to: {measure.AttachesTo}" +
                (measure.AuthoredObjectKind is null ? string.Empty : $" / {measure.AuthoredObjectKind}") +
                (measure.GroupKind is null ? string.Empty : $" / {measure.GroupKind}") + ".");
            text.AppendLine("    Threshold: " + (measure.Threshold is null ? "none." :
                $"{ParsimonyThresholdOperatorText(measure.Threshold.Operator)} " +
                $"{measure.Threshold.Value?.ToString("G", CultureInfo.CurrentCulture) ?? "ranked only"} " +
                $"({measure.Threshold.Version})."));
            CliTextFormatting.RenderLimitedValues(text, "    required capabilities", measure.RequiredCapabilities, capability => capability);
            CliTextFormatting.RenderLimitedValues(text, "    citations", measure.CitationKeys, citation => citation);
        }
        CliTextFormatting.AppendPageFooter(text, response.Out, response.NextCursor, response.NextStep,
            response.Measures.Count, response.RowTotal);
        return text.ToString();
    }

    internal static string RenderParsimonyReport(ParsimonyReportResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine("Parsimony Report " + response.ReportId);
        text.AppendLine("  Baseline bundle: " + response.Inputs.BundleId);
        text.AppendLine("  Assessments: " + (response.AssessmentIds.Count == 0
            ? "(none)" : string.Join(", ", response.AssessmentIds)));
        text.Append(response.Text);
        if (response.NextStep is { } next)
        {
            text.AppendLine($"  {response.Findings.Count:N0} of {response.FindingsTotal:N0} findings: " +
                string.Join(", ", response.Findings.Select(finding => finding.FindingId)));
            text.AppendLine(next);
        }
        if (response.Out is { } written) text.AppendLine($"Wrote the whole report to {written.Path} ({written.Rows:N0} findings, {written.Sha256}).");
        return text.ToString();
    }

    internal static string RenderParsimonyReportSet(ParsimonyReportSetResponse response)
    {
        var text = new StringBuilder();
        text.AppendLine($"Parsimony job {response.JobId}: {response.Reports.Count} Reports on bundle {response.BundleId}");
        foreach (var report in response.Reports)
        {
            text.AppendLine();
            text.AppendLine(RenderParsimonyReport(report).TrimEnd());
        }
        if (response.Out is { } written)
            text.AppendLine($"Wrote every Report to {written.Path} ({written.Rows:N0} findings, {written.Sha256}).");
        if (response.Note is { } note)
        {
            text.AppendLine();
            text.AppendLine(note);
        }
        return text.ToString();
    }

    internal static string RenderParsimonyExpectations(ParsimonyExpectationProjection projection)
    {
        var text = new StringBuilder();
        text.AppendLine($"Parsimony expectations {projection.Contract}");
        text.AppendLine($"Project: {projection.ProjectId}");
        text.AppendLine($"Digest:  {projection.Digest}");
        text.AppendLine($"Reviewed negatives: {projection.Totals?.ReviewedNegatives ?? projection.ReviewedNegatives.Count}");
        foreach (var item in projection.ReviewedNegatives)
        {
            var target = item.Target is SurfaceNegativeTarget ? "surface" : "reading";
            text.AppendLine($"  {item.Status}  {target}  {item.WritingSystem}:{item.Form}  case={item.CaseId}");
            text.AppendLine($"    context: {item.Context}");
            if (item.Target is ReadingNegativeTarget reading)
                foreach (var morph in reading.Morphs)
                    text.AppendLine($"    morph: form={morph.Identity.Form ?? "(unavailable)"} " +
                        $"msa={morph.Identity.Msa ?? "(unavailable)"} inflType={morph.Identity.InflType ?? "(none)"}");
            if (item.Issue is not null) text.AppendLine($"    issue: {item.Issue}");
        }
        RenderNative("Approved readings", projection.Totals?.ApprovedReadings, projection.ApprovedReadings);
        RenderNative("Disapproved readings", projection.Totals?.DisapprovedReadings, projection.DisapprovedReadings);
        text.AppendLine($"Issues: {projection.Totals?.Issues ?? projection.Issues.Count}");
        foreach (var issue in projection.Issues)
            text.AppendLine($"  {issue.SourceKind} {issue.SourceId} [{issue.Code}]: {issue.Detail}");
        CliTextFormatting.AppendPageFooter(text, projection.Out, projection.NextCursor, projection.NextStep,
            projection.ReviewedNegatives.Count + projection.ApprovedReadings.Count + projection.DisapprovedReadings.Count + projection.Issues.Count,
            projection.RowTotal);
        return text.ToString();

        void RenderNative(string title, int? total, IReadOnlyList<NativeReadingExpectation> readings)
        {
            text.AppendLine($"{title}: {total ?? readings.Count}");
            foreach (var reading in readings)
            {
                text.AppendLine($"  {reading.WritingSystem}:{reading.Form}  morphs={reading.Morphs.Count} " +
                    $"wordforms={reading.SourceWordformIds.Count} analyses={reading.SourceAnalysisIds.Count}");
                foreach (var morph in reading.Morphs)
                    text.AppendLine($"    morph: form={morph.Form ?? "(unavailable)"} " +
                        $"msa={morph.Msa ?? "(unavailable)"} inflType={morph.InflType ?? "(none)"}");
                if (reading.SourceWordformIds.Count > 0)
                    text.AppendLine($"    wordform ids: {string.Join(", ", reading.SourceWordformIds)}");
                if (reading.SourceAnalysisIds.Count > 0)
                    text.AppendLine($"    analysis ids: {string.Join(", ", reading.SourceAnalysisIds)}");
                if (reading.UnavailableReason is not null)
                    text.AppendLine($"    unavailable: {reading.UnavailableReason}");
            }
        }
    }

    internal static string RenderFindComposer(FindComposerResponse found)
    {
        if (found.NoMatch)
        {
            var lines = new StringBuilder();
            lines.AppendLine(found.Missing);
            if (found.NearestSubjects is { Count: > 0 } subjects)
                lines.Append("Nearest Subjects: ").AppendLine(string.Join(", ", subjects.Select(s => s.Id + " (" + s.Title + ")")));
            if (found.NearestComposers is { Count: > 0 } composers)
                lines.Append("Weakest overlap: ").AppendLine(string.Join(", ", composers.Select(c => c.Verb + " " + c.Score)));
            lines.Append(found.Next);
            return lines.ToString();
        }
        if (found.Results.Count == 0)
            return "No composer fits that goal. Try other words, or list a Subject with --subject <id>.";
        var text = new StringBuilder();
        foreach (var match in found.Results)
        {
            text.Append(match.Verb).Append(" - ").AppendLine(match.Title);
            text.Append("  ").AppendLine(match.Description);
            text.Append("  Subjects: ").AppendLine(string.Join(", ", match.Subjects));
            if (match.Redirect is not null)
                text.Append("  Wrong choice? ").AppendLine(match.Redirect);
            if (match.Guides is { Count: > 0 })
                text.Append("  Guides: ").AppendLine(string.Join(", ", match.Guides.Select(guide => "encoding/" + guide)));
            text.AppendLine(match.IntentSchema is null
                ? "  Intent: described on the Help page (motif help " + match.Verb + ")."
                : "  Intent schema: use --json.");
            if (match.Example is not null)
                text.AppendLine("  Example:").AppendLine(string.Join(Environment.NewLine,
                    match.Example.Split('\n').Select(line => "    " + line)));
            if (match.SubjectPage is { } page)
                text.Append("  ").Append(page.Title).Append(": ").AppendLine(page.Excerpt ?? "No page.");
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }
}
