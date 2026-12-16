using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The one report on a Proposal: its grammar change, its latest Trial's words gained, lost and changed, parser work and open
/// warnings. It reads what is stored; it starts no parser and no Trial.
/// </summary>
public static class ProposalReport
{
    /// <summary>The report's document schema.</summary>
    public const string Schema = "motif.proposal.report.v1";

    private static readonly string[] ChangedKinds =
    [
        BaselineSet.Doubled, BaselineSet.MoreReadings, BaselineSet.FewerReadings, BaselineSet.MsaRetarget,
        BaselineSet.FeaturesChanged, BaselineSet.ReadingsChanged,
    ];

    /// <summary>Reads the report for one saved Proposal or Draft.</summary>
    public static CommandOutcome<ProposalReportResponse> Read(ProposalReportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var format = request.Format ?? "md";
        var words = request.Words ?? ProposalReportRequest.DefaultWords;
        if (format is not ("md" or "json"))
            return Invalid($"--format is md or json, not '{request.Format}'.");
        if (words is < 1 or > ProposalReportRequest.MaximumWords)
            return Invalid($"--words is 1 to {ProposalReportRequest.MaximumWords}, not {words}.");
        if (string.IsNullOrWhiteSpace(request.ProposalId))
            return Invalid("A Proposal id is required.");
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<ProposalReportResponse>.Refused(ProposalCommands.ProposalLoadRefusal(
                new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found."))),
            (database, project) => Build(request, database, project, format, words));
    }

    /// <summary>Reads the report inside a store session the caller already holds.</summary>
    internal static CommandOutcome<ProposalReportResponse> Read(MotifDatabase database, ProjectLocator project, ProposalReportRequest request) =>
        Build(request, database, project, request.Format ?? "md", request.Words ?? ProposalReportRequest.DefaultWords);

    private static CommandOutcome<ProposalReportResponse> Invalid(string message) =>
        CommandOutcome<ProposalReportResponse>.Refused(new Refusal(RefusalCodes.ProposalReportInvalid, FailureReason.InvalidArgument, message));

    private static CommandOutcome<ProposalReportResponse> Build(ProposalReportRequest request, MotifDatabase database,
        ProjectLocator project, string format, int cap)
    {
        var repository = new SIL.Motif.Worker.Store.ProposalRepository(database);
        SIL.Motif.Worker.Store.ProposalRecord record;
        try
        {
            record = repository.Get(CanonicalId.Parse(ProposalCommands.NormalizeId(request.ProposalId)))
                ?? throw new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found.");
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException)
        {
            return CommandOutcome<ProposalReportResponse>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }
        var id = record.ProposalId.Value;
        var report = new JsonObject
        {
            ["schema"] = Schema,
            ["proposalId"] = id,
            ["label"] = record.Label,
            ["status"] = record.Status,
            ["grammarChange"] = GrammarChange(repository, record, cap),
        };

        var trial = Trials.LatestStratifiedReadFor(database, project, id)?.Record
            ?? Trials.GateTrialReadFor(database, project, id)?.Record;
        if (trial is null)
        {
            report["trial"] = null;
            report["words"] = null;
            report["parserWork"] = null;
            report["warnings"] = null;
            report["noTrialYet"] = true;
            report["next"] = $"motif proposal trial {id} --project <fwdata>";
        }
        else
        {
            var read = new TrialReviewCommands(database).Read(new ReviewReadRequest(
                ProjectWorkspaceKey.Compute(project), id, trial.JobId, Detail: DetailLevel.Summary));
            var available = read.Value as AvailableTrialResult;
            var gate = available?.Gate ?? available?.Report.Gate;
            report["trial"] = new JsonObject
            {
                ["jobId"] = trial.JobId,
                ["scope"] = trial.AllWords ? "all" : "affected",
                ["finishedUtc"] = trial.CompletedUtc?.ToString("o"),
                ["current"] = trial.Freshness == TrialFreshness.Current,
                ["gate"] = gate is null ? null : new JsonObject
                {
                    ["state"] = gate.State.ToString().ToLowerInvariant(),
                    ["lostWords"] = gate.LostWords,
                    ["stoppedWords"] = gate.StoppedWords.Count,
                },
            };
            report["words"] = trial.Status == SIL.Motif.Contract.Jobs.JobStatus.Completed
                ? WordChanges(database, trial.JobId, cap)
                : new JsonObject { ["unavailable"] = $"The Trial is {trial.Status.ToString().ToLowerInvariant()}, not completed." };
            var summary = available?.Report.Summary;
            report["parserWork"] = summary is null ? null : new JsonObject
            {
                ["percentChange"] = summary.ParserWork.PercentChange,
                ["words"] = summary.ParserWork.WordCount,
                ["comparison"] = summary.ParserWork.Comparison.ToString().ToLowerInvariant(),
            };
            report["warnings"] = summary is null ? null : new JsonObject
            {
                ["open"] = summary.Warnings.PreExistingCount + summary.Warnings.NewCount,
                ["added"] = summary.Warnings.NewCount,
                ["removed"] = summary.Warnings.ResolvedCount,
            };
            report["noTrialYet"] = false;
            report["next"] = trial.Freshness == TrialFreshness.Current
                ? $"motif proposal show {id} --project <fwdata>"
                : $"motif proposal trial {id} --project <fwdata>";
        }
        if (request.Parsimony) report["parsimony"] = Parsimony(database);

        var text = format == "json" ? report.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) : Markdown(report);
        return CommandOutcome<ProposalReportResponse>.Success(new ProposalReportResponse(report, text));
    }

    private static JsonObject GrammarChange(SIL.Motif.Worker.Store.ProposalRepository repository,
        SIL.Motif.Worker.Store.ProposalRecord record, int cap)
    {
        var rows = new List<(string Kind, string? Target, string Summary)>();
        if (record.DraftName is not null)
        {
            foreach (var operation in ProposalCommands.DeserializeDraft(record.ProposalJson!).Operations)
                rows.Add((operation.Kind, operation.Target, ChangeVocabulary.Of(operation).Title));
        }
        else
        {
            foreach (var operation in repository.GetFinalized(record.ProposalId).Envelope.Operations)
                rows.Add((operation.Kind, operation.Target?.Value, ChangeVocabulary.Of(operation).Title));
        }
        var operations = new JsonArray();
        foreach (var (kind, target, summary) in rows.Take(cap))
            operations.Add(new JsonObject { ["kind"] = kind, ["target"] = target, ["summary"] = summary });
        return new JsonObject
        {
            ["operations"] = operations,
            ["operationCount"] = rows.Count,
            ["omitted"] = Math.Max(0, rows.Count - cap),
        };
    }

    // Each word is judged by the classifier `query words --vs` uses, over the Trial's retained readings.
    private static JsonObject WordChanges(MotifDatabase database, string jobId, int cap)
    {
        if (TrialReadingDelta.FormsOfJob(database, jobId) is not { } forms)
            return new JsonObject { ["unavailable"] = $"Trial {jobId} kept no evidence: it was cleared, or never ran. Run the Trial again to bring its details back." };
        var kinds = new Dictionary<string, List<(string Form, string Kind, long Before, long After)>>(StringComparer.Ordinal);
        foreach (var form in forms)
        {
            var cell = BaselineSet.Compare(Readings(form.BeforeReadings), Readings(form.AfterReadings));
            if (!kinds.TryGetValue(cell.ChangeKind, out var list)) kinds[cell.ChangeKind] = list = [];
            list.Add((form.Word, cell.ChangeKind, form.BeforeCount, form.AfterCount));
        }

        JsonObject Section(params string[] names)
        {
            var rows = names.SelectMany(name => kinds.GetValueOrDefault(name) ?? [])
                .OrderBy(row => row.Form, StringComparer.Ordinal).ToList();
            var top = new JsonArray();
            foreach (var row in rows.Take(cap))
                top.Add(new JsonObject { ["form"] = row.Form, ["kind"] = row.Kind, ["before"] = row.Before, ["after"] = row.After });
            return new JsonObject { ["count"] = rows.Count, ["top"] = top, ["omitted"] = Math.Max(0, rows.Count - cap) };
        }

        var changed = Section(ChangedKinds);
        var byKind = new JsonObject();
        foreach (var kind in ChangedKinds) if (kinds.TryGetValue(kind, out var list)) byKind[kind] = list.Count;
        changed["byKind"] = byKind;
        return new JsonObject
        {
            ["gained"] = Section(BaselineSet.Gained),
            ["lost"] = Section(BaselineSet.Lost),
            ["changed"] = changed,
            ["same"] = kinds.GetValueOrDefault(BaselineSet.Same)?.Count ?? 0,
            ["unjudged"] = (kinds.GetValueOrDefault(BaselineSet.Unknown)?.Count ?? 0) + (kinds.GetValueOrDefault(BaselineSet.Unpaired)?.Count ?? 0),
        };
    }

    private static WordReadings Readings(IReadOnlyList<SIL.Motif.Contract.HandAnalysis.ReadingSignature> signatures) =>
        new(ReadingStates.Parsed, [.. signatures.Select(signature => new WordReading(
            [.. signature.Morphemes.Select(morpheme => new ReadingMorph(morpheme.AllomorphId ?? "", morpheme.MsaId ?? "", "", 0, 0,
                morpheme.InflectionTypeId, morpheme.EntryId))],
            signature.Id, signature.Id))]);

    private static JsonObject Parsimony(MotifDatabase database)
    {
        var latest = new SIL.Motif.Worker.Store.ReportRepository(database).GetLatest("parsimony");
        var shown = latest is null ? null : ParsimonyCommands.ReadReport(latest);
        return shown is { Succeeded: true }
            ? new JsonObject { ["state"] = "measured", ["reportId"] = shown.Value!.ReportId, ["findings"] = shown.Value.Findings.Count }
            : new JsonObject { ["state"] = "not-measured" };
    }

    private static string Markdown(JsonObject report)
    {
        var text = new StringBuilder();
        text.Append("# Proposal ").Append(report["proposalId"]).Append(report["label"] is { } label ? " " + label : "")
            .Append(" (").Append(report["status"]).AppendLine(")").AppendLine();
        var change = report["grammarChange"]!;
        text.AppendLine("## Grammar change").AppendLine();
        text.Append(change["operationCount"]).AppendLine(" operation(s).");
        foreach (var operation in change["operations"]!.AsArray())
            text.Append("- ").Append(operation!["summary"]).Append(operation["target"] is { } target ? " (" + target + ")" : "").AppendLine();
        if ((int)change["omitted"]! > 0) text.Append("- and ").Append(change["omitted"]).AppendLine(" more");
        text.AppendLine();
        if (report["trial"] is not JsonObject trial)
        {
            text.AppendLine("no Trial yet. Run `motif proposal trial <id>`.");
        }
        else
        {
            var gate = trial["gate"] as JsonObject;
            text.Append("## Latest Trial ").Append(trial["jobId"]).Append(" (").Append(trial["scope"]).Append(")")
                .Append(gate is null ? "" : ", gate: " + gate["state"])
                .Append((bool)trial["current"]! ? "" : ", not current").AppendLine().AppendLine();
            if (report["words"] is JsonObject missing && missing["unavailable"] is { } why)
                text.Append("- words unavailable: ").AppendLine(why.ToString());
            else if (report["words"] is JsonObject words)
            {
                foreach (var name in new[] { "gained", "lost", "changed" })
                {
                    var section = words[name]!;
                    text.Append("- ").Append(name).Append(' ').Append(section["count"]).AppendLine(" words");
                    foreach (var word in section["top"]!.AsArray())
                        text.Append("  - ").Append(word!["form"]).Append(' ').AppendLine(word["kind"]?.ToString());
                    if ((int)section["omitted"]! > 0) text.Append("  - and ").Append(section["omitted"]).AppendLine(" more");
                }
                text.Append("- same ").Append(words["same"]).Append(", unjudged ").AppendLine(words["unjudged"]!.ToString());
            }
            text.AppendLine();
            if (report["parserWork"] is JsonObject work)
                text.AppendLine("## Parser work").AppendLine().Append(work["words"]).Append(" words, ")
                    .Append(work["comparison"]).Append(work["percentChange"] is { } change2 ? ", " + change2 + "% change" : "").AppendLine().AppendLine();
            if (report["warnings"] is JsonObject warnings)
                text.AppendLine("## Open warnings").AppendLine().Append(warnings["open"]).Append(" open, ").Append(warnings["added"])
                    .Append(" added, ").Append(warnings["removed"]).AppendLine(" removed").AppendLine();
        }
        if (report["parsimony"] is JsonObject parsimony)
            text.AppendLine("## Parsimony").AppendLine().AppendLine(parsimony["state"]!.ToString() == "measured"
                ? $"Report {parsimony["reportId"]}: {parsimony["findings"]} finding(s)" : "not measured");
        text.Append("Next: ").AppendLine(report["next"]?.ToString() ?? "");
        return text.ToString();
    }
}
