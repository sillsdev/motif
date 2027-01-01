using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The one read of a Proposal's saved Trial the CLI and the MCP server share: a bounded summary, a whole file or a
/// refreshed report.
/// </summary>
public static class ProposalTrialReads
{
    private static readonly string[] RowOnlyKeys = ["retirementRows", "signatureRows", "witnessRows", "lossLists", "comparisonComplete"];

    /// <summary>Answers <paramref name="request"/> in the one mode its flags name.</summary>
    public static CommandOutcome<ProposalTrialAnswer> Run(ProposalTrialRequest request, Actor actor, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (Validate(request, actor) is { } invalid) return Refuse(invalid);
        var review = new ReviewReadRequest("project", request.ProposalId, request.JobId, request.ReportId, Latest: request.Latest);
        if (request.Latest)
        {
            var latest = TrialReviewReads.ReadStored(request.ProjectPath, review, parserPath, asker: actor);
            return latest.Succeeded ? Answer(Noticed(request.ProjectPath, Compact(latest.Value!))) : Refuse(latest.Refusal!);
        }
        if (request.RefreshReport) return Refresh(request, review, actor, parserPath);
        if (request.Out is not null) return Out(request, review, actor, parserPath);
        return Summary(request, review, actor, parserPath, request.Limit ?? ProposalTrialRequest.DefaultLimit);
    }

    /// <summary>The bounded summary of a Trial result already read, for a caller that holds the result and not the request.</summary>
    /// <remarks>The page says whether an Apply by <paramref name="actor"/> would go through.</remarks>
    public static CommandOutcome<ProposalTrialAnswer> Summarize(string projectPath, TrialReviewResult result,
        Actor actor, string? parserPath = null, int limit = ProposalTrialRequest.DefaultLimit)
    {
        var (alerts, facts) = AlertsAndFacts(projectPath, result, limit);
        var summary = PagedSummary(projectPath, result, limit, facts, alerts, actor, parserPath);
        return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
    }

    // Says before an Apply that it would record no coverage, so that the one measurement can be made first.
    private static string Noticed(string projectPath, string json)
    {
        var answer = JsonNode.Parse(json)!.AsObject();
        if (answer["jobId"]?.GetValue<string>() is not { } jobId) return json;
        if (CoverageNotice(projectPath, jobId) is not { } notice) return json;
        answer["coverageNotice"] = notice;
        return answer.ToJsonString(Written);
    }

    private static string? CoverageNotice(string projectPath, string jobId) =>
        ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<string?>.Success(null),
            (database, project) => CommandOutcome<string?>.Success(Grammar.GrammarCoverage.ForTrial(database, project, jobId))).Value;

    // The notice is in the summary before it is measured, and on its page.
    private static (string? Json, Refusal? Refusal) PagedSummary(string projectPath, TrialReviewResult result, int limit,
        DeltaFacts? facts, AlertRead alerts, Actor actor, string? parserPath)
    {
        if (result is not AvailableTrialResult { Report: { } report }) return SummaryOf(result, limit, facts, alerts);
        var notice = CoverageNotice(projectPath, report.Pins.TrialJobId);
        var verdict = ApplyVerdict.Read(projectPath, report.Pins.ProposalId, actor, parserPath);
        using var page = new TrialPage.Source(projectPath, report, alerts, verdict, actor, notice, limit);
        return SummaryOf(result, limit, facts, alerts, page, notice);
    }

    // Letters of every script are written as they are, so a word costs its own size.
    private static readonly JsonSerializerOptions Written = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static int Bytes(JsonObject summary) => System.Text.Encoding.UTF8.GetByteCount(summary.ToJsonString(Written));

    /// <summary>The result with the Trial's Alerts beside it, rows and all, as the report's summary carries them.</summary>
    public static CommandOutcome<TrialReviewResult> WithAlerts(string projectPath, CommandOutcome<TrialReviewResult> read)
    {
        if (read.Value is not AvailableTrialResult available) return read;
        return CommandOutcome<TrialReviewResult>.Success(Beside(available, AlertsFor(projectPath, available)));
    }

    private static AvailableTrialResult Beside(AvailableTrialResult available, AlertRead read)
    {
        var alerts = AlertsOf(read, out var rows);
        if (rows is not null) alerts["rows"] = rows;
        return available with { Alerts = alerts };
    }

    /// <summary><see cref="Beside"/> for Alerts read before the result was.</summary>
    internal static CommandOutcome<TrialReviewResult> WithAlertsRead(AlertRead alerts, CommandOutcome<TrialReviewResult> read) =>
        read.Value is AvailableTrialResult available
            ? CommandOutcome<TrialReviewResult>.Success(Beside(available, alerts))
            : read;

    /// <summary>Why a Trial job of an applied Proposal is no longer there, or null when the Proposal is not applied.</summary>
    public static Refusal? AppliedRefusal(string projectPath, string proposalId) =>
        ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<string>.Success(proposalId), (database, _) =>
            ProposalAppliedRecord.ReadTrial(database, proposalId) is { } applied
                ? CommandOutcome<string>.Refused(ProposalAppliedRecord.NoTrialRows(applied))
                : CommandOutcome<string>.Success(proposalId)).Refusal;

    /// <summary>The refusal a flag combination earns before anything is read, or null.</summary>
    public static Refusal? Validate(ProposalTrialRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        static Refusal Bad(string message, params string[] allowed) => new(RefusalCodes.TrialCheckInvalid, FailureReason.InvalidArgument,
            message, allowed.Length == 0 ? null : new Dictionary<string, string> { ["allowed"] = string.Join(",", allowed) });
        if (string.IsNullOrWhiteSpace(request.ProjectPath) || string.IsNullOrWhiteSpace(request.ProposalId))
            return Bad("A project and a Proposal are required.");
        if (request.JobId is not null && request.ReportId is not null) return Bad("--job and --report are exclusive.", "job", "report");
        string?[] named = [request.JobId, request.ReportId, request.Out, request.Select, request.ExpectLoss, request.ExpectDeclaredSets,
            request.ExpectGoldDoubled, request.ExpectCapped, request.ExpectOpen, request.ExpectLostReading];
        if (named.Any(value => value is not null && string.IsNullOrWhiteSpace(value))) return Bad("A selector, file or digest cannot be blank.");
        if (TrialGateEvaluation.WorkReasonProblem(request.ExpectWork) is { } workProblem)
            return Bad(workProblem, "expect-work");
        if (TrialGateEvaluation.WorkReasonProblem(request.ExpectSplitListed, "--expect-split-listed") is { } splitListedProblem)
            return Bad(splitListedProblem, "expect-split-listed");
        if (request.Latest && (request.JobId is not null || request.ReportId is not null || request.Limit is not null || request.Out is not null ||
                request.Select is not null || request.RefreshReport || request.ExpectLoss is not null || request.ExpectDeclaredSets is not null ||
                request.ExpectCapped is not null || request.ExpectOpen is not null || request.ExpectWork is not null || request.ExpectLostReading is not null ||
                request.ExpectSplitListed is not null || request.ExpectGoldDoubled is not null))
            return Bad("--latest takes no other selector.", "latest");
        if (request.Select is not null && request.Out is null) return Bad("--select needs --out.", "out");
        if (request.Select is not null && !ValidSelect(request.Select))
            return Bad("--select is a comma-separated combination of report, rows and stopped, or open alone.", "report", "rows", "stopped", "open");
        if ((request.ExpectLoss is not null || request.ExpectCapped is not null || request.ExpectDeclaredSets is not null ||
                request.ExpectOpen is not null || request.ExpectWork is not null || request.ExpectLostReading is not null ||
                request.ExpectSplitListed is not null || request.ExpectGoldDoubled is not null) && !request.RefreshReport)
            return Bad("--expect-loss, --expect-capped, --expect-gold-doubled, --expect-open, --expect-work, --expect-lost-reading, --expect-split-listed and --expect-declared-sets need --refresh-report.", "refresh-report");
        if (request.Out is not null && OutFileGuard.Check(request.Out, request.Force, request.ProjectPath, actor) is { } outConfined)
            return outConfined;
        foreach (var (argument, inputPath) in new[]
        {
            ("expect_loss", request.ExpectLoss), ("expect_capped", request.ExpectCapped),
            ("expect_gold_doubled", request.ExpectGoldDoubled), ("expect_open", request.ExpectOpen),
            ("expect_lost_reading", request.ExpectLostReading),
        })
        {
            if (ReadFileGuard.Check(inputPath, request.ProjectPath, actor, argument: argument) is { } readConfined)
                return readConfined;
        }
        if (request.Limit is not null && (request.Out is not null || request.RefreshReport))
            return Bad("--limit is for reads only; --out and --refresh-report are whole.", "limit");
        if (request.Limit is < 1 or > 200) return Bad("--limit is from 1 to 200.");
        return null;
    }

    private static CommandOutcome<ProposalTrialAnswer> Refresh(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath)
    {
        IReadOnlyList<string>? declared = null;
        if (request.ExpectLoss is not null)
        {
            if (!File.Exists(request.ExpectLoss)) return Refuse(Invalid("--expect-loss names a file that exists."));
            var read = WordListFile.ResolveLossDeclarations(request.ExpectLoss, request.ProjectPath);
            if (!read.Succeeded) return Refuse(read.Refusal!);
            declared = read.Value!.Select(line => line.Declaration).ToArray();
        }
        IReadOnlyList<string>? goldDoubled = null;
        if (request.ExpectGoldDoubled is not null)
        {
            var (lines, problem) = DeclaredReadingChanges.ReadGoldDoubled(request.ExpectGoldDoubled);
            if (lines is null) return Refuse(Invalid(problem!));
            goldDoubled = lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        }
        IReadOnlyList<string>? open = null;
        if (request.ExpectOpen is not null)
        {
            var (lines, problem) = DeclaredReadingChanges.ReadOpen(request.ExpectOpen);
            if (lines is null) return Refuse(Invalid(problem!));
            open = lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        }
        IReadOnlyList<string>? lostReadings = null;
        if (request.ExpectLostReading is not null)
        {
            var (lines, problem) = DeclaredReadingChanges.ReadLostReadings(request.ExpectLostReading);
            if (lines is null) return Refuse(Invalid(problem!));
            lostReadings = lines;
        }
        IReadOnlyList<string>? capped = null;
        if (request.ExpectCapped is not null)
        {
            if (!File.Exists(request.ExpectCapped)) return Refuse(Invalid("--expect-capped names a file that exists."));
            var read = DeclaredReadingChanges.ReadWordList(request.ExpectCapped);
            if (!read.Succeeded) return Refuse(read.Refusal!);
            capped = read.Value;
        }
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var phases = new TrialPhaseLog();
        // The publication and the Alerts need the same patterns and opinions.
        using var reads = TrialProjectRead.Begin();
        var produced = ProjectStoreCommand.Run<TrialReviewResult>(request.ProjectPath, ProductVersionOf(), (database, project) =>
            ApplyAuthorization.WithRefusedStops(TrialReviewReads.WithFeatureNames(TrialReviewReads.WithDroppedGrammar(new TrialReviewCommands(database, parserPath)
            {
                Phases = phases,
                Reads = new(() => reads.PatternsThenRelease(database, ProjectWorkspaceKey.Compute(project)),
                    () => reads.Opinions(database, database.Project)),
            }.ProduceAsync(new ReviewProduceRequest(
                ProjectWorkspaceKey.Compute(project), request.ProposalId, review.JobId, review.ReportId, declared,
                request.ExpectDeclaredSets, goldDoubled, capped, actor.Identity, open, request.ExpectWork,
                lostReadings, request.ExpectSplitListed)).GetAwaiter().GetResult(), database), database, project), database, actor, parserPath));
        if (!produced.Succeeded) return Refuse(produced.Refusal!);
        // The refresh's own times replace the Trial's, which the saved report still holds.
        AvailableTrialResult? Timed()
        {
            if (produced.Value is not AvailableTrialResult available) return null;
            var times = TrialTimes.Totalled(phases.Recorded(TrialPhaseNames.Refresh), TrialPhaseLog.Since(started), null);
            return available with { TotalSeconds = times.TotalSeconds, Phases = times.Phases, BeforeParsedAgain = null, ParserWaitSeconds = null };
        }
        var limit = request.Limit ?? ProposalTrialRequest.DefaultLimit;
        (AlertRead Alerts, DeltaFacts? Facts) Alerts()
        {
            var mark = System.Diagnostics.Stopwatch.GetTimestamp();
            var alerts = AlertsAndFacts(request.ProjectPath, produced.Value!, limit);
            phases.Add(TrialPhaseNames.Alerts, TrialPhaseLog.Since(mark));
            return alerts;
        }
        if (request.Out is null)
        {
            var (alerts, facts) = Alerts();
            var shown = Timed() ?? produced.Value!;
            var summary = PagedSummary(request.ProjectPath, shown, limit, facts, alerts, actor, parserPath);
            return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
        }
        var refreshedId = ReportIdOf(produced.Value!);
        var writing = System.Diagnostics.Stopwatch.GetTimestamp();
        // Rows are large, so they are written only when asked for.
        var written = Out(request with { RefreshReport = false, JobId = null, ReportId = refreshedId,
                Select = request.Select ?? "report" },
            review with { JobId = null, ReportId = refreshedId }, actor, parserPath,
            knownReport: (produced.Value as AvailableTrialResult)?.Report);
        if (!written.Succeeded) return written;
        phases.Add(TrialPhaseNames.WriteOut, TrialPhaseLog.Since(writing));
        var (raised, changes) = Alerts();
        var last = Timed() ?? produced.Value!;
        var compact = PagedSummary(request.ProjectPath, last, limit, changes, raised, actor, parserPath);
        return compact.Refusal is not null ? written : Answer(compact.Json!);
    }

    private static CommandOutcome<ProposalTrialAnswer> Summary(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath, int limit)
    {
        var read = TrialReviewReads.ReadStoredWhole(request.ProjectPath, review, parserPath, asker: actor);
        if (!read.Succeeded) return Refuse(read.Refusal!);
        var (alerts, facts) = AlertsAndFacts(request.ProjectPath, read.Value!, limit);
        var summary = PagedSummary(request.ProjectPath, read.Value!, limit, facts, alerts, actor, parserPath);
        return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
    }

    private sealed record DeltaFacts(ReadingDeltaCounts Counts, IReadOnlyList<string> Changed, IReadOnlyList<string> Gained, bool? ComparisonComplete,
        TrialPartialLosses? PartialLosses);

    // One measure of the Trial serves both the Alerts and the words that changed.
    private static (AlertRead Alerts, DeltaFacts? Facts) AlertsAndFacts(string projectPath, TrialReviewResult result, int limit)
    {
        if (result is not AvailableTrialResult { Report: { } report })
            return (new(null, "The Trial has no report, so no Alerts were raised."), null);
        TrialReadingDelta.Measured? measured = null;
        var alerts = AlertsOfJob(projectPath, report.Pins.TrialJobId, found => measured = found);
        if (measured is null) return (alerts, null);
        string[] Words(string name) => TrialReadingDelta.Members(measured, name).Take(limit).Select(form => form.Word).ToArray();
        var declaredPartial = report.Losses?.LostGoldReadings?.Any(group => group.Reason is null) != true
            ? (report.Gate?.ExpectedLosses ?? []).Concat(report.Losses?.DeclaredLostReadings?.Select(item => item.Word) ?? [])
            : (report.Gate?.ExpectedLosses ?? []);
        var partial = report.Losses?.PartialLosses is null
            ? Named(projectPath, TrialReadingDelta.PartialLossesOf(measured, declaredPartial)) : null;
        bool? complete = null;
        try { complete = TrialReadingDelta.ReadComparisonComplete(projectPath, report.ReportId); }
        catch (Exception exception) when (exception is InvalidDataException or JsonException) { }
        return (alerts, new DeltaFacts(measured.Counts, Words(ReadingDeltaClasses.Changed), Words(ReadingDeltaClasses.Gained),
            complete, partial));
    }

    // A missing block would read as no Alerts, so every failure becomes an unavailable one.
    private static TrialPartialLosses Named(string projectPath, TrialPartialLosses partial)
    {
        if (partial.FeatureOnly is not { } changed) return partial;
        var read = ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<IReadOnlyList<FeatureChangeGroup>>.Success(changed.Changes), (database, project) =>
                CommandOutcome<IReadOnlyList<FeatureChangeGroup>>.Success(
                    TrialAlertReader.NamedFeatureChanges(database, project, changed.Changes)));
        return partial with { FeatureOnly = changed with { Changes = read.Value ?? changed.Changes } };
    }

    private static AlertRead AlertsFor(string projectPath, TrialReviewResult result)
    {
        if (result is not AvailableTrialResult { Report: { } report })
            return new(null, "The Trial has no report, so no Alerts were raised.");
        return AlertsOfJob(projectPath, report.Pins.TrialJobId);
    }

    /// <summary>The Alerts of a Trial job that has a report, or why they could not be raised.</summary>
    internal static AlertRead AlertsOfJob(string projectPath, string jobId,
        Action<TrialReadingDelta.Measured>? measured = null)
    {
        try
        {
            var read = TrialReadingDelta.ReadAlerts(projectPath, jobId, measured);
            return read.Succeeded ? read.Value! : new(null, "The Trial's reading changes could not be read (" + read.Refusal!.Message + "), so the Alerts are not raised.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(null, "The Trial's reading changes could not be read (" + exception.Message + "), so the Alerts are not raised.");
        }
    }

    private static CommandOutcome<ProposalTrialAnswer> Out(ProposalTrialRequest request, ReviewReadRequest review, Actor actor,
        string? parserPath, ReportView? knownReport = null)
    {
        if (request.Select == OpenSelect) return OutOpen(request, review, actor, parserPath);
        var parts = request.Select?.Split(',') ?? ["report", "rows"];
        var selection = new TrialRowsSelection(parts.Contains("report"), parts.Contains("rows"), parts.Contains("stopped"));
        var written = TrialReportRowsExport.Write(request.ProjectPath, review, request.Out!, selection, actor, parserPath, request.Force);
        if (!written.Succeeded) return Refuse(written.Refusal!);
        var node = ProjectionJson.ToNode(written.Value!)!.AsObject();
        node["written"] = string.Join(',', parts);
        if (!parts.Contains("rows"))
        {
            foreach (var key in RowOnlyKeys) node.Remove(key);
            if (!parts.Contains("stopped")) node.Remove("stoppedRows");
        }
        node["unresolvedWords"] = UnresolvedWords(request, review, parserPath, knownReport);
        return Answer(node.ToJsonString());
    }

    private const string OpenSelect = "open";

    // Every word the report holds or already excuses, so the file replaces an earlier --expect-open list whole.
    private static CommandOutcome<ProposalTrialAnswer> OutOpen(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath)
    {
        if (OutFileGuard.Check(request.Out!, request.Force, request.ProjectPath, actor) is { } confined) return Refuse(confined);
        var read = TrialReviewReads.ReadStoredWhole(request.ProjectPath, review, parserPath);
        if (!read.Succeeded) return Refuse(read.Refusal!);
        if (read.Value is AppliedTrialResult applied) return Refuse(ProposalAppliedRecord.NoTrialRows(applied));
        if (read.Value is not AvailableTrialResult { Report: { } report }) return Refuse(new Refusal(RefusalCodes.DifferenceNoTrial,
            FailureReason.NotFound, "The Proposal has no saved Trial report to read."));
        if (report.OpenWords is null && report.OpenWaivedWords is null) return Refuse(new Refusal(
            RefusalCodes.TrialOpenWordsNotRecorded, FailureReason.Refused,
            "This Trial's report does not record which words have no reading, so no list can be written. Run the Trial again: " +
            "motif trial --project <fwdata> " + report.Pins.ProposalId));
        var lines = (report.OpenWaivedWords ?? [])
            .Concat((report.OpenWords ?? []).Select(word => word + "\tno reading before or after"))
            .Order(StringComparer.Ordinal).ToArray();
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(string.Concat(lines.Select(line => line + "\n")));
        if (OutFileGuard.WriteFile(request.Out!, bytes, request.Force, request.ProjectPath, actor) is { } failed) return Refuse(failed);
        return Answer(new JsonObject
        {
            ["exportPath"] = MachineScope.FullPath(request.Out!), ["written"] = OpenSelect, ["words"] = lines.Length,
            ["reportId"] = report.ReportId,
        }.ToJsonString());
    }

    private static JsonArray UnresolvedWords(ProposalTrialRequest request, ReviewReadRequest review, string? parserPath,
        ReportView? knownReport = null)
    {
        if (knownReport is not null)
            return new JsonArray([.. (knownReport.Losses?.RetirementAttestation?.UnresolvedWords ?? [])
                .Select(word => (JsonNode?)JsonValue.Create(word))]);
        var read = TrialReviewReads.ReadStoredWhole(request.ProjectPath, review, parserPath);
        var node = read.Succeeded ? JsonNode.Parse(JsonSerializer.Serialize(read.Value, ReviewJson.Options)) : null;
        return node?["report"]?["losses"]?["retirementAttestation"]?["unresolvedWords"]?.DeepClone() as JsonArray ?? [];
    }

    private static string? ReportIdOf(TrialReviewResult result) =>
        result is AvailableTrialResult { Report: { } report } ? report.ReportId : null;

    private static string Compact(TrialReviewResult result) =>
        JsonNode.Parse(JsonSerializer.Serialize(result, ReviewJson.Options))!.ToJsonString();

    private const int DroppedGrammarBriefForms = 5;

    // PanGloss's messages and the findings past the first few stay in the report; a name can be long in any script.
    private static JsonObject BriefDroppedGrammar(DroppedGrammar dropped)
    {
        var brief = dropped.Brief();
        var node = new JsonObject
        {
            ["checked"] = dropped.Checked,
            ["count"] = dropped.Introduced.Count + dropped.OmittedFindings,
            ["preExisting"] = dropped.PreExisting,
            ["introduced"] = new JsonArray([.. brief.Introduced.Select((finding, index) => (JsonNode)new JsonObject
            {
                ["code"] = finding.Code,
                ["objects"] = ProjectionJson.ToNode(finding.Objects),
                ["objectsOmitted"] = dropped.Introduced[index].Objects.Count - finding.Objects.Count,
            })]),
            ["omitted"] = brief.OmittedFindings,
        };
        if (DroppedGrammar.Cut(dropped.NotCheckedReason, 200) is { } reason) node["notCheckedReason"] = reason;
        return node;
    }

    // The commands that show and fix what Apply will refuse, ahead of the reads of the report.
    private static IEnumerable<string> DroppedGrammarSteps(ReportView report)
    {
        if (report.DroppedGrammar is not { Introduced: { Count: > 0 } introduced }) yield break;
        yield return "motif warnings --project <fwdata> --proposal " + report.Pins.ProposalId;
        if (introduced.Any(finding => finding.Code == SIL.Motif.Host.Assess.Readiness.TemplateDroppedForNoSlots))
            yield return "motif compose-retire-affix-template --project <fwdata> --draft <draft> --intent '{\"template\":\"<id>\"}'";
    }

    internal static (string? Json, Refusal? Refusal) SummaryJson(TrialReviewResult result, int limit) => SummaryOf(result, limit);

    private static (string? Json, Refusal? Refusal) SummaryOf(TrialReviewResult result, int limit, DeltaFacts? facts = null, AlertRead? alerts = null,
        TrialPage.Source? page = null, string? coverageNotice = null)
    {
        var whole = JsonNode.Parse(JsonSerializer.Serialize(result, ReviewJson.Options))!.AsObject();
        if (result is not AvailableTrialResult) return (whole.ToJsonString(), null);
        var report = whole["report"]!.AsObject();
        var pins = report["pins"]?.AsObject();
        var summary = new JsonObject
        {
            ["schema"] = "motif.trial.summary.v1",
            ["state"] = whole["state"]?.DeepClone(),
            ["proposalId"] = pins?["proposalId"]?.DeepClone(),
            ["jobId"] = pins?["trialJobId"]?.DeepClone(),
            ["reportId"] = report["reportId"]?.DeepClone(),
            ["reportDigest"] = report["reportDigest"]?.DeepClone(),
            ["pins"] = new JsonObject
            {
                ["proposalId"] = pins?["proposalId"]?.DeepClone(), ["intentDigest"] = pins?["intentDigest"]?.DeepClone(),
                ["trialJobId"] = pins?["trialJobId"]?.DeepClone(),
                ["baselineSemanticDigest"] = pins?["baselineToken"]?["semanticSnapshotDigest"]?.DeepClone(),
            },
            ["freshness"] = report["freshness"]?.DeepClone(),
            ["gate"] = GateSummaryOf(report["gate"] as JsonObject),
        };
        static JsonObject GateSummaryOf(JsonObject? gate)
        {
            var node = new JsonObject { ["state"] = gate?["state"]?.DeepClone(), ["reason"] = gate?["reason"]?.DeepClone() };
            if (gate?["unlistedWordSets"] is JsonArray { Count: > 0 } unlistedSets)
            {
                node["unlistedWordSetsCount"] = unlistedSets.Count;
                node["unlistedWordSets"] = new JsonArray([.. unlistedSets.Take(NamedSets).Select(item => item?.DeepClone())]);
                if (unlistedSets.Count > NamedSets) node["unlistedWordSetsOmitted"] = unlistedSets.Count - NamedSets;
            }
            return node;
        }
        foreach (var key in new[] { "jobStatus", "exportPath", "exportSha256", "latestWorkingSetTrial" })
            if (whole[key] is { } value) summary[key] = value.DeepClone();
        if (((AvailableTrialResult)result).Report.StoppedUnheldLine() is { } unheld) summary["applyWillRefuse"] = unheld;
        if (facts?.ComparisonComplete is { } comparisonComplete) summary["comparisonComplete"] = comparisonComplete;
        summary["next"] = new JsonArray(
            JsonValue.Create("motif proposal trial --project <fwdata> " + pins?["proposalId"] + " --job " + pins?["trialJobId"] + " --out <file.jsonl> --select report"));
        if (((AvailableTrialResult)result).Report.DroppedGrammar is { } dropped)
            summary["droppedGrammar"] = BriefDroppedGrammar(dropped);
        if (((AvailableTrialResult)result).Report.HermitCrabDrops is { } unreadable)
            summary["hermitCrabDrops"] = ProjectionJson.ToNode(unreadable with
            {
                Introduced = unreadable.Introduced.Take(DroppedGrammarBriefForms).ToArray(),
                Omitted = unreadable.Omitted + Math.Max(0, unreadable.Introduced.Count - DroppedGrammarBriefForms),
            });
        var steps = summary["next"]!.AsArray();
        foreach (var step in DroppedGrammarSteps(((AvailableTrialResult)result).Report).Reverse())
            steps.Insert(0, JsonValue.Create(step));
        if (report["summary"]?["wordsInNoText"] is { } inNoText) summary["wordsInNoText"] = inNoText.DeepClone();
        if (report["summary"]?["parseReuse"] is JsonObject parseReuse) summary["parseReuse"] = BriefParseReuse(parseReuse);
        if (report["affected"] is { } affected) summary["affected"] = affected.DeepClone();
        if (report["canary"] is { } canary) summary["canary"] = canary.DeepClone();
        if (report["build"] is { } build) summary["build"] = build.DeepClone();
        if (report["declaredGate"] is JsonObject declaredGate) summary["declaredGate"] = FirstSetsOf(declaredGate);
        if (report["losses"]?["retirementAttestation"] is JsonObject attestation)
            summary["retirementAttestation"] = BriefAttestation(attestation);
        // Flags only: the reason itself is read in the whole report.
        if (report["expectedWorkReason"] is not null) summary["workRiseDeclared"] = true;
        if (report["unusedWorkReason"] is not null) summary["workDeclarationUnused"] = true;
        if (report["expectedSplitListedReason"] is not null) summary["splitListedDeclared"] = true;
        if (report["unusedSplitListedReason"] is not null) summary["splitListedDeclarationUnused"] = true;
        if (report["lossDeclarations"] is JsonObject declarations)
            summary["lossDeclarations"] = new JsonObject
            {
                ["startTime"] = (declarations["startTime"] as JsonArray)?.Count ?? 0,
                ["afterTrial"] = (declarations["afterTrial"] as JsonArray)?.Count ?? 0,
                ["afterTrialExcused"] = (declarations["afterTrialExcused"] as JsonArray)?.Count ?? 0,
                ["afterTrialRefused"] = (declarations["afterTrialRefused"] as JsonArray)?.Count ?? 0,
                ["declaredUtc"] = declarations["declaredUtc"]?.DeepClone(),
            };
        // A mistyped line shows here; the report lists them all.
        if (report["losses"]?["unmatchedLostReadingLines"] is JsonArray { Count: > 0 } unmatched)
            summary["unmatchedLostReadingLines"] = new JsonObject
            {
                ["count"] = unmatched.Count,
                ["first"] = new JsonArray(unmatched.Take(5).Select(line => line?.DeepClone()).ToArray()),
            };
        // Counted here and listed whole in the report: the lines could crowd the summary out of its budget.
        if (report["laterDeclarations"] is JsonArray later)
            summary["laterDeclarations"] = new JsonArray(later.Select(item => (JsonNode?)new JsonObject
            {
                ["kind"] = item!["kind"]?.DeepClone(), ["declaredBy"] = item["declaredBy"]?.DeepClone(),
                ["declaredUtc"] = item["declaredUtc"]?.DeepClone(), ["words"] = (item["lines"] as JsonArray)?.Count ?? 0,
                ["notMeasured"] = (item["notMeasured"] as JsonArray)?.Count ?? 0,
            }).ToArray());
        // Counted and sampled here; the report lists all declared words that sit outside every kept word set.
        if (report["summary"]?["wordforms"]?["untrackedDeclaredWords"] is JsonArray { Count: > 0 } untrackedDeclared)
            summary["untrackedDeclaredWords"] = new JsonObject
            {
                ["count"] = untrackedDeclared.Count,
                ["first"] = new JsonArray(untrackedDeclared.Take(10).Select(word => word?.DeepClone()).ToArray()),
            };
        var gate = report["gate"] as JsonObject;
        foreach (var name in (string[])["totalSeconds", "phases", "parserWaitSeconds", "beforeParsedAgain"])
            if (whole[name] is { } times) summary[name] = times.DeepClone();
        int Count(JsonNode? node) => node is JsonArray array ? array.Count : 0;
        var openRecorded = report["openWords"] is not null || report["openWaivedWords"] is not null;
        summary["counts"] = new JsonObject
        {
            ["lost"] = gate?["lostWords"]?.DeepClone(), ["unexpectedLosses"] = Count(gate?["unexpectedLosses"]),
            ["expectedLosses"] = Count(gate?["expectedLosses"]), ["stopped"] = report["stoppedWordsTotal"]?.GetValue<long>() ?? Count(report["stoppedWords"]),
            ["held"] = Count(report["heldWords"]), ["heldWaived"] = Count(report["heldWaivedWords"]),
            ["doubled"] = Count(report["doubledWords"]),
            ["splitListed"] = Count(report["splitListedWords"]),
            ["open"] = openRecorded ? Count(report["openWords"]) : null,
            ["openWaived"] = openRecorded ? Count(report["openWaivedWords"]) : null,
            ["noLongerOpen"] = Count(report["declaredOpenButRead"]),
            ["incomplete"] = report["summary"]?["incomplete"]?.DeepClone(), ["flags"] = report["summary"]?["flags"]?.DeepClone(),
        };
        if (facts is not null && summary["counts"] is JsonObject counted)
        {
            counted["changed"] = facts.Counts.Changed;
            counted["gained"] = facts.Counts.Gained;
            counted["newReadings"] = facts.Counts.AddedReadings;
            counted["unmeasured"] = facts.Counts.Unmeasured;
        }
        if (summary["counts"] is JsonObject partialCounts)
        {
            if (report["losses"]?["partialLosses"] is JsonObject partialLosses)
            {
                partialCounts["partialLosses"] = partialLosses["wordCount"]?.DeepClone();
                partialCounts["undeclaredPartialLosses"] = partialLosses["undeclaredWordCount"]?.DeepClone();
            }
            else if (facts?.PartialLosses is { } fallbackPartial)
            {
                partialCounts["partialLosses"] = fallbackPartial.WordCount;
                partialCounts["undeclaredPartialLosses"] = fallbackPartial.UndeclaredWordCount;
            }
            if ((((AvailableTrialResult)result).Report.Losses?.PartialLosses ?? facts?.PartialLosses)?.FeatureOnly is { } restated)
                partialCounts["featureOnlyChanges"] = FeatureOnlyOf(restated);
        }
        JsonArray? alertRows = null;
        summary = WithAlertsFirst(summary, AlertsOf(alerts ?? new AlertRead(null, "The Alerts are not raised for this answer; read them with proposal trial."), out alertRows, MaxSummaryFeatureChanges));
        if (coverageNotice is not null) summary["coverageNotice"] = coverageNotice;
        var headerBytes = Bytes(summary);
        if (headerBytes > ProposalTrialRequest.BudgetBytes)
        {
            var biggest = summary.Where(pair => pair.Key is not ("counts" or "pins" or "gate")).OrderByDescending(pair =>
                pair.Value is null ? 0 : pair.Value.ToJsonString().Length).First().Key;
            return (null, OverBudget(biggest, headerBytes));
        }
        var lists = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["unexpectedLosses"] = Words(gate?["unexpectedLosses"]), ["stopped"] = Words(report["stoppedWords"]),
            ["lost"] = Words(report["losses"]?["newNoParseWords"]).Concat(Words(report["losses"]?["newApprovedLossWords"])).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            ["held"] = Words(report["heldWords"]),
            ["doubled"] = Words(report["doubledWords"]),
            ["splitListed"] = Words(report["splitListedWords"]),
        };
        if (openRecorded) lists["open"] = Words(report["openWords"]);
        lists["noLongerOpen"] = Words(report["declaredOpenButRead"]);
        if (facts is not null)
        {
            lists["changed"] = [.. facts.Changed];
            lists["gained"] = [.. facts.Gained];
        }
        var shown = lists.ToDictionary(pair => pair.Key, pair => Math.Min(limit, pair.Value.Count), StringComparer.Ordinal);
        JsonObject Top(Func<string, int> count)
        {
            var top = new JsonObject();
            foreach (var (name, words) in lists)
                top[name] = new JsonObject
                {
                    ["words"] = new JsonArray(words.Take(count(name)).Select(word => (JsonNode?)JsonValue.Create(word)).ToArray()),
                    ["omitted"] = TotalOf(name, words.Count, facts, report["stoppedWordsTotal"]?.GetValue<long>()) - count(name),
                };
            return top;
        }
        if (page is not null)
        {
            summary["top"] = Top(_ => 0);
            FitPage(summary, page, ((AvailableTrialResult)result).Report.Pins.ProposalId);
        }
        while (true)
        {
            summary["top"] = Top(name => shown[name]);
            var json = summary.ToJsonString(Written);
            if (System.Text.Encoding.UTF8.GetByteCount(json) <= ProposalTrialRequest.BudgetBytes)
            {
                // The Alert rows are never cut and are outside the budget; everything else fits it.
                if (alertRows is not null) summary["alerts"]!["rows"] = alertRows;
                return (summary.ToJsonString(Written), null);
            }
            var longest = shown.OrderByDescending(pair => pair.Value).First();
            if (longest.Value == 0) return (null, OverBudget("top", System.Text.Encoding.UTF8.GetByteCount(json)));
            shown[longest.Key] = longest.Value / 2;
        }
    }

    // Shorter names until the page fits, then the further questions asked for.
    private static void FitPage(JsonObject summary, TrialPage.Source source, string proposal)
    {
        for (var level = 0; level < TrialPage.Source.Levels; level++)
        {
            var page = source.Build(level);
            var decisions = page["decisions"]!.AsArray();
            var beyond = new List<JsonNode?>();
            while (decisions.Count > TrialPage.DecisionsShown)
            {
                beyond.Insert(0, decisions[^1]);
                decisions.RemoveAt(decisions.Count - 1);
            }
            var unasked = (int?)page["notShown"] ?? 0;
            var moreLine = page["moreDecisions"]?.GetValue<string>();
            if (beyond.Count > 0) TrialPage.More(page, proposal, unasked + beyond.Count);
            summary["page"] = page;
            if (Bytes(summary) > ProposalTrialRequest.BudgetBytes) continue;
            var added = 0;
            foreach (var question in beyond)
            {
                decisions.Add(question);
                var left = unasked + beyond.Count - added - 1;
                if (left > 0) TrialPage.More(page, proposal, left);
                else
                {
                    page.Remove("moreDecisions");
                    page.Remove("notShown");
                }
                if (Bytes(summary) > ProposalTrialRequest.BudgetBytes)
                {
                    decisions.RemoveAt(decisions.Count - 1);
                    TrialPage.More(page, proposal, unasked + beyond.Count - added);
                    return;
                }
                added++;
            }
            return;
        }
        summary["page"] = source.Least();
        // With no room for even that, answer without a page rather than refuse.
        if (Bytes(summary) > ProposalTrialRequest.BudgetBytes) summary.Remove("page");
    }

    /// <summary>The most declared word sets a summary names; the report names them all.</summary>
    private const int NamedSets = 5;

    /// <summary>The most feature changes a summary lists; the full review lists all.</summary>
    private const int MaxSummaryFeatureChanges = 10;

    // A project can declare many word sets, so the summary keeps digests compact and names the first few sets.
    private static JsonObject FirstSetsOf(JsonObject declaredGate)
    {
        var brief = new JsonObject();
        if (declaredGate["policyDigest"] is { } policy) brief["policyDigest"] = ShortDigest(policy);
        if (declaredGate["scopeDigest"] is { } scope) brief["scopeDigest"] = ShortDigest(scope);
        if (declaredGate["wordSets"] is JsonArray wordSets)
        {
            brief["wordSetCount"] = wordSets.Count;
            brief["wordSets"] = new JsonArray([.. wordSets.Take(NamedSets).Select(item =>
                item is JsonObject obj ? (JsonNode?)new JsonObject { ["id"] = obj["id"]?.DeepClone() } : item?.DeepClone())]);
            if (wordSets.Count > NamedSets) brief["wordSetsOmitted"] = wordSets.Count - NamedSets;
        }
        if (declaredGate["declaredSets"] is JsonObject declaredSets)
        {
            var briefDeclared = new JsonObject();
            if (declaredSets["digest"] is { } digest) briefDeclared["digest"] = digest.DeepClone();
            if (declaredSets["sets"] is JsonArray sets)
            {
                briefDeclared["setCount"] = sets.Count;
                briefDeclared["sets"] = new JsonArray([.. sets.Take(NamedSets).Select(item =>
                    item is JsonObject obj
                        ? (JsonNode?)new JsonObject
                        {
                            ["id"] = obj["id"]?.DeepClone(),
                            ["kind"] = obj["kind"]?.DeepClone(),
                            ["count"] = obj["count"]?.DeepClone(),
                            ["sha256"] = ShortDigest(obj["sha256"]),
                        }
                        : item?.DeepClone())]);
                if (sets.Count > NamedSets) briefDeclared["setsOmitted"] = sets.Count - NamedSets;
            }
            brief["declaredSets"] = briefDeclared;
        }
        return brief;
    }

    private static JsonObject BriefAttestation(JsonObject attestation)
    {
        var brief = new JsonObject
        {
            ["reportDigest"] = attestation["reportDigest"]?.DeepClone(),
            ["complete"] = attestation["complete"]?.DeepClone(),
            ["caseCount"] = attestation["caseCount"]?.DeepClone(),
            ["lostCopies"] = attestation["lostCopies"]?.DeepClone(),
            ["rowCount"] = attestation["rowCount"]?.DeepClone(),
            ["limitations"] = attestation["limitations"]?.DeepClone(),
        };
        foreach (var (key, omitted) in new[] { ("waivedWords", "waivedWordsOmitted"), ("unresolvedWords", "unresolvedWordsOmitted") })
        {
            if (attestation[key] is not JsonArray all)
            {
                brief[key] = attestation[key]?.DeepClone();
                continue;
            }
            if (all.Count <= NamedSets)
            {
                brief[key] = all.DeepClone();
                continue;
            }
            brief[key] = new JsonArray([.. all.Take(NamedSets).Select(item => item?.DeepClone())]);
            brief[omitted] = all.Count - NamedSets;
        }
        return brief;
    }

    private static JsonObject BriefParseReuse(JsonObject parseReuse)
    {
        static JsonObject Side(JsonObject side)
        {
            var brief = new JsonObject
            {
                ["reusedWords"] = side["reusedWords"]?.DeepClone(),
                ["parsedWords"] = side["parsedWords"]?.DeepClone(),
            };
            if (side["reuseRefusedReason"] is JsonValue reasonValue &&
                reasonValue.TryGetValue<string>(out var reason) && !string.IsNullOrWhiteSpace(reason))
            {
                var single = reason.ReplaceLineEndings(" ").Trim();
                if (single.Length > 200)
                {
                    var cut = char.IsHighSurrogate(single[196]) ? 196 : 197;
                    brief["reuseRefusedReason"] = single[..cut] + "...";
                }
                else
                {
                    brief["reuseRefusedReason"] = single;
                }
            }
            return brief;
        }
        var result = new JsonObject();
        if (parseReuse["before"] is JsonObject before) result["before"] = Side(before);
        if (parseReuse["after"] is JsonObject after) result["after"] = Side(after);
        return result;
    }

    private static JsonNode? ShortDigest(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return node?.DeepClone();
        var prefix = text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? text[..7] : "";
        var hex = prefix.Length > 0 ? text[7..] : text;
        return JsonValue.Create(hex.Length > 12 ? prefix + hex[..12] : text);
    }

    private static JsonObject WithAlertsFirst(JsonObject summary, JsonObject alerts)
    {
        var ordered = new JsonObject();
        var entries = summary.ToList();
        summary.Clear();
        foreach (var (key, value) in entries.Take(2)) ordered[key] = value;
        ordered["alerts"] = alerts;
        foreach (var (key, value) in entries.Skip(2)) ordered[key] = value;
        return ordered;
    }

    // The summary's alerts block with the rows held apart, so the budget need not count them.
    private static JsonObject AlertsOf(AlertRead read, out JsonArray? rows, int? featureChangesLimit = null)
    {
        rows = null;
        if (read.Result is not { } result) return new JsonObject { ["status"] = "unavailable", ["reason"] = read.Unavailable };
        var summary = result.Alerts.Summary;
        rows = new JsonArray([.. result.Alerts.Rows.Select(alert =>
        {
            var row = new JsonObject { ["word"] = alert.Word, ["changeId"] = alert.ChangeId, ["group"] = alert.Group, ["kind"] = alert.Kind };
            if (alert.Mechanism is not null) row["mechanism"] = alert.Mechanism;
            return (JsonNode)row;
        })]);
        var alerts = new JsonObject
        {
            ["status"] = "available",
            ["regressions"] = summary.Regressions,
            ["total"] = summary.Total,
            ["kinds"] = new JsonObject([.. summary.Kinds.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)JsonValue.Create(pair.Value)))]),
            ["doubled"] = new JsonObject
            {
                ["words"] = summary.DoubledWords, ["parsedBefore"] = summary.ParsedBefore,
                ["share"] = summary.DoubledShare, ["slop"] = summary.Slop,
            },
        };
        if (summary.FeatureChanges is { Count: > 0 } featureChanges)
        {
            var shown = featureChangesLimit is { } cap ? featureChanges.Take(cap) : featureChanges;
            alerts["featureChanges"] = new JsonArray([.. shown.Select(item => (JsonNode)new JsonObject
            {
                ["morpheme"] = item.Morpheme,
                ["feature"] = item.Feature,
                ["value"] = item.Value,
                ["change"] = item.Change,
                ["count"] = item.Count,
                ["exampleWord"] = item.ExampleWord,
            })]);
            if (featureChangesLimit is { } max && featureChanges.Count > max)
                alerts["featureChangesOmitted"] = featureChanges.Count - max;
        }
        return alerts;
    }

    private static JsonObject FeatureOnlyOf(TrialFeatureOnlyChanges changed)
    {
        var shown = new JsonObject
        {
            ["words"] = changed.WordCount,
            ["changes"] = new JsonArray([.. changed.Changes.Take(MaxSummaryFeatureChanges).Select(item => (JsonNode)new JsonObject
            {
                ["morpheme"] = item.Morpheme, ["feature"] = item.Feature, ["value"] = item.Value,
                ["change"] = item.Change, ["words"] = item.Count, ["exampleWord"] = item.ExampleWord,
            })]),
        };
        if (changed.Changes.Count > MaxSummaryFeatureChanges)
            shown["changesOmitted"] = changed.Changes.Count - MaxSummaryFeatureChanges;
        return shown;
    }

    private static long TotalOf(string list, int listed, DeltaFacts? facts, long? stoppedTotal) => list switch
    {
        "changed" when facts is not null => facts.Counts.Changed,
        "gained" when facts is not null => facts.Counts.Gained,
        "stopped" when stoppedTotal is { } total => total,
        _ => listed,
    };

    private static List<string> Words(JsonNode? list) => list is JsonArray array
        ? [.. array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text :
            item?["word"]?.GetValue<string>() ?? item?["submittedForm"]?.GetValue<string>() ?? "").Where(word => word.Length > 0)]
        : [];

    private static Refusal OverBudget(string field, int bytes) => new(RefusalCodes.TrialSummaryOverBudget, FailureReason.Refused,
        $"The answer holds {bytes} bytes in '{field}', over the {ProposalTrialRequest.BudgetBytes} byte budget, and no list is ever cut. " +
        "Write it to a file with: motif proposal trial --project <fwdata> <proposalId> --out <file.jsonl> --select report",
        new Dictionary<string, string> { ["field"] = field, ["bytes"] = bytes.ToString(), ["budget"] = ProposalTrialRequest.BudgetBytes.ToString() });

    private static bool ValidSelect(string select)
    {
        if (select == OpenSelect) return true;
        var parts = select.Split(',');
        return parts.Length > 0 && parts.All(part => part is "report" or "rows" or "stopped");
    }

    private static Refusal Invalid(string message) => new(RefusalCodes.TrialCheckInvalid, FailureReason.InvalidArgument, message);

    private static CommandOutcome<ProposalTrialAnswer> Answer(string json) =>
        CommandOutcome<ProposalTrialAnswer>.Success(new ProposalTrialAnswer(json));

    private static CommandOutcome<ProposalTrialAnswer> Refuse(Refusal refusal) => CommandOutcome<ProposalTrialAnswer>.Refused(refusal);

    private static string ProductVersionOf() => SIL.Motif.Host.MotifProductVersion.CurrentText;
}
