using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The one read of a Proposal's saved Trial the CLI and the MCP server share: a bounded summary, a whole file, a check
/// against expectations, or a refreshed report.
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
            var latest = TrialReviewReads.ReadStored(request.ProjectPath, review, parserPath);
            return latest.Succeeded ? Answer(Compact(latest.Value!)) : Refuse(latest.Refusal!);
        }
        if (request.RefreshReport) return Refresh(request, review, actor, parserPath);
        if (request.Out is not null) return Out(request, review, actor, parserPath);
        if (request.AsksForCheck()) return CheckOnly(request, review, actor, parserPath);
        return Summary(request, review, parserPath, request.Limit ?? ProposalTrialRequest.DefaultLimit);
    }

    /// <summary>The bounded summary of a Trial result already read, for a caller that holds the result and not the request.</summary>
    public static CommandOutcome<ProposalTrialAnswer> Summarize(string projectPath, TrialReviewResult result)
    {
        var summary = SummaryOf(result, ProposalTrialRequest.DefaultLimit, null, AlertsFor(projectPath, result));
        return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
    }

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
            request.ExpectRetired, request.ExpectAdded, request.ExpectGoldDoubled, request.ExpectCapped, request.ExpectOpen, request.ExpectLostReading, request.WriteReceipt];
        if (named.Any(value => value is not null && string.IsNullOrWhiteSpace(value))) return Bad("A selector, file or digest cannot be blank.");
        if (TrialGateEvaluation.WorkReasonProblem(request.ExpectWork) is { } workProblem)
            return Bad(workProblem, "expect-work");
        if (request.Latest && (request.JobId is not null || request.ReportId is not null || request.Limit is not null || request.Out is not null ||
                request.Select is not null || request.RefreshReport || request.ExpectLoss is not null || request.ExpectDeclaredSets is not null ||
                request.ExpectCapped is not null || request.ExpectOpen is not null || request.ExpectWork is not null || request.ExpectLostReading is not null || request.AsksForCheck() || request.KeepCase || request.WriteReceipt is not null))
            return Bad("--latest takes no other selector.", "latest");
        if (request.Select is not null && request.Out is null) return Bad("--select needs --out.", "out");
        if (request.Select is not null && !ValidSelect(request.Select))
            return Bad("--select is a comma-separated combination of report, rows and stopped, or open alone.", "report", "rows", "stopped", "open");
        if (request.Select == OpenSelect && request.AsksForCheck()) return Bad("--select open takes no check flags.", "select");
        if (request.RefreshReport && (request.AsksForCheck() || request.KeepCase || request.WriteReceipt is not null))
            return Bad("--refresh-report takes no check flags.", "refresh-report");
        if ((request.ExpectLoss is not null || request.ExpectCapped is not null || request.ExpectDeclaredSets is not null ||
                request.ExpectOpen is not null || request.ExpectWork is not null || request.ExpectLostReading is not null) &&
            !request.RefreshReport)
            return Bad("--expect-loss, --expect-capped, --expect-open, --expect-work, --expect-lost-reading and --expect-declared-sets need --refresh-report.", "refresh-report");
        if ((request.KeepCase || request.WriteReceipt is not null) && !request.AsksForCheck())
            return Bad("--keep-case and --write-receipt need a check expectation.", "expect-retired", "expect-added", "max-doubled", "max-doubled-frac", "expect-gold-doubled");
        if (request.WriteReceipt is not null && OutFileGuard.Check(request.WriteReceipt, true, request.ProjectPath, actor) is { } receiptConfined)
            return receiptConfined;
        if (request.Out is not null && OutFileGuard.Check(request.Out, request.Force, request.ProjectPath, actor) is { } outConfined)
            return outConfined;
        foreach (var (argument, inputPath) in new[]
        {
            ("expect_loss", request.ExpectLoss), ("expect_capped", request.ExpectCapped),
            ("expect_retired", request.ExpectRetired), ("expect_added", request.ExpectAdded),
            ("expect_gold_doubled", request.ExpectGoldDoubled), ("expect_open", request.ExpectOpen),
            ("expect_lost_reading", request.ExpectLostReading),
        })
        {
            if (ReadFileGuard.Check(inputPath, request.ProjectPath, actor, argument: argument) is { } readConfined)
                return readConfined;
        }
        if (request.Limit is not null && (request.Out is not null || request.AsksForCheck() || request.RefreshReport))
            return Bad("--limit is for reads only; --out, a check and --refresh-report are whole.", "limit");
        if (request.Limit is < 1 or > 200) return Bad("--limit is from 1 to 200.");
        if (request.MaxDoubled is < 0) return Bad("--max-doubled must be zero or more.");
        if (request.MaxDoubledFrac is < 0 or > 1) return Bad("--max-doubled-frac must be between 0 and 1.");
        return null;
    }

    private static CommandOutcome<ProposalTrialAnswer> Refresh(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath)
    {
        IReadOnlyList<string>? declared = null;
        if (request.ExpectLoss is not null)
        {
            if (!File.Exists(request.ExpectLoss)) return Refuse(Invalid("--expect-loss names a file that exists."));
            declared = File.ReadAllLines(request.ExpectLoss).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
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
            TrialReviewReads.WithDroppedGrammar(new TrialReviewCommands(database, parserPath)
            {
                Phases = phases,
                Reads = new(() => reads.Patterns(database, ProjectWorkspaceKey.Compute(project)),
                    () => reads.Opinions(database, database.Project)),
            }.ProduceAsync(new ReviewProduceRequest(
                ProjectWorkspaceKey.Compute(project), request.ProposalId, review.JobId, review.ReportId, declared,
                request.ExpectDeclaredSets, goldDoubled, capped, actor.Identity, open, request.ExpectWork,
                lostReadings)).GetAwaiter().GetResult(), database));
        if (!produced.Succeeded) return Refuse(produced.Refusal!);
        // The refresh's own times replace the Trial's, which the saved report still holds.
        AvailableTrialResult? Timed()
        {
            if (produced.Value is not AvailableTrialResult available) return null;
            var times = TrialTimes.Totalled(phases.Recorded(TrialPhaseNames.Refresh), TrialPhaseLog.Since(started), null);
            return available with { TotalSeconds = times.TotalSeconds, Phases = times.Phases, BeforeParsedAgain = null };
        }
        AlertRead Alerts()
        {
            var mark = System.Diagnostics.Stopwatch.GetTimestamp();
            var alerts = AlertsFor(request.ProjectPath, produced.Value!);
            phases.Add(TrialPhaseNames.Alerts, TrialPhaseLog.Since(mark));
            return alerts;
        }
        if (request.Out is null)
        {
            var alerts = Alerts();
            var summary = SummaryOf(Timed() ?? produced.Value!, request.Limit ?? ProposalTrialRequest.DefaultLimit, null, alerts);
            return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
        }
        var refreshedId = ReportIdOf(produced.Value!);
        var writing = System.Diagnostics.Stopwatch.GetTimestamp();
        // The declarations are in the refreshed report; left on the request they would read as a check.
        // Rows run to hundreds of megabytes, so a refresh writes them only when asked.
        var written = Out(request with { RefreshReport = false, ExpectGoldDoubled = null, JobId = null, ReportId = refreshedId,
                Select = request.Select ?? "report" },
            review with { JobId = null, ReportId = refreshedId }, actor, parserPath);
        if (!written.Succeeded) return written;
        phases.Add(TrialPhaseNames.WriteOut, TrialPhaseLog.Since(writing));
        var raised = Alerts();
        var compact = SummaryOf(Timed() ?? produced.Value!, request.Limit ?? ProposalTrialRequest.DefaultLimit, null, raised);
        return compact.Refusal is not null ? written : Answer(compact.Json!);
    }

    private static CommandOutcome<ProposalTrialAnswer> Summary(ProposalTrialRequest request, ReviewReadRequest review, string? parserPath, int limit)
    {
        var read = TrialReviewReads.ReadStoredWhole(request.ProjectPath, review, parserPath);
        if (!read.Succeeded) return Refuse(read.Refusal!);
        var summary = SummaryOf(read.Value!, limit, DeltaFactsOf(request, read.Value!, limit), AlertsFor(request.ProjectPath, read.Value!));
        return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
    }

    private sealed record DeltaFacts(ReadingDeltaCounts Counts, IReadOnlyList<string> Changed, IReadOnlyList<string> Gained, bool? ComparisonComplete,
        TrialPartialLosses? PartialLosses);

    private static DeltaFacts? DeltaFactsOf(ProposalTrialRequest request, TrialReviewResult result, int limit)
    {
        if (result is not AvailableTrialResult { Report: { } report }) return null;
        var jobId = report.Pins.TrialJobId;
        var delta = TrialReadingDelta.Read(new ReadTrialDeltaRequest(request.ProjectPath, JobId: jobId,
            Classes: [ReadingDeltaClasses.Changed, ReadingDeltaClasses.Gained], Limit: limit));
        if (!delta.Succeeded) return null;
        IReadOnlyList<string> Rows(string name) => delta.Value!.Classes.Where(item => item.Class == name)
            .SelectMany(item => item.Rows.Select(row => row.Word)).ToArray();
        TrialPartialLosses? partial = null;
        if (report.Losses?.PartialLosses is null)
        {
            var measuredPartial = TrialReadingDelta.ReadPartialLosses(request.ProjectPath, jobId, report.Gate?.ExpectedLosses ?? []);
            if (measuredPartial.Succeeded) partial = measuredPartial.Value;
        }
        bool? complete = null;
        try { complete = TrialReadingDelta.ReadComparisonComplete(request.ProjectPath, report.ReportId); }
        catch (Exception exception) when (exception is InvalidDataException or JsonException) { }
        return new DeltaFacts(delta.Value!.Counts, Rows(ReadingDeltaClasses.Changed), Rows(ReadingDeltaClasses.Gained), complete, partial);
    }

    // A missing block would read as no Alerts, so every failure becomes an unavailable one.
    private static AlertRead AlertsFor(string projectPath, TrialReviewResult result)
    {
        if (result is not AvailableTrialResult { Report: { } report })
            return new(null, "The Trial has no report, so no Alerts were raised.");
        return AlertsOfJob(projectPath, report.Pins.TrialJobId);
    }

    /// <summary>The Alerts of a Trial job that has a report, or why they could not be raised.</summary>
    internal static AlertRead AlertsOfJob(string projectPath, string jobId)
    {
        try
        {
            var read = TrialReadingDelta.ReadAlerts(projectPath, jobId);
            return read.Succeeded ? read.Value! : new(null, "The Trial's reading changes could not be read (" + read.Refusal!.Message + "), so the Alerts are not raised.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(null, "The Trial's reading changes could not be read (" + exception.Message + "), so the Alerts are not raised.");
        }
    }

    private static CommandOutcome<ProposalTrialAnswer> CheckOnly(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath)
    {
        var checkedRun = RunCheck(request, review, actor, parserPath, bounded: true);
        if (checkedRun.Refusal is not null) return Refuse(checkedRun.Refusal);
        return Answer(checkedRun.Body!.ToJsonString(), checkedRun.Green);
    }

    private static CommandOutcome<ProposalTrialAnswer> Out(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath)
    {
        if (request.Select == OpenSelect) return OutOpen(request, review, actor, parserPath);
        // A check alone writes only its row; --select asks for more.
        var parts = request.Select?.Split(',') ?? (request.AsksForCheck() ? [] : new[] { "report", "rows" });
        Check? held = null;
        if (request.AsksForCheck())
        {
            held = RunCheck(request, review, actor, parserPath, bounded: false);
            if (held.Refusal is not null) return Refuse(held.Refusal);
        }
        var selection = new TrialRowsSelection(parts.Contains("report"), parts.Contains("rows"), held?.Body?.ToJsonString(), parts.Contains("stopped"));
        var written = TrialReportRowsExport.Write(request.ProjectPath, review, request.Out!, selection, actor, parserPath, request.Force);
        if (!written.Succeeded)
        {
            if (request.WriteReceipt is not null && held?.Receipt == true) TryDelete(request.WriteReceipt);
            return Refuse(written.Refusal!);
        }
        var node = ProjectionJson.ToNode(written.Value!)!.AsObject();
        node["written"] = string.Join(',', held is null ? parts : [.. parts, "check"]);
        if (!parts.Contains("rows"))
        {
            foreach (var key in RowOnlyKeys) node.Remove(key);
            if (!parts.Contains("stopped")) node.Remove("stoppedRows");
        }
        node["unresolvedWords"] = UnresolvedWords(request, review, parserPath);
        if (held is not null) node["check"] = held.Summary;
        return Answer(node.ToJsonString(), held?.Green ?? true);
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

    private sealed record Check(JsonObject? Body, JsonObject? Summary, bool Green, bool Receipt, Refusal? Refusal);

    private static Check RunCheck(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath, bool bounded)
    {
        var read = TrialReviewReads.ReadStoredWhole(request.ProjectPath, review, parserPath);
        if (!read.Succeeded) return new(null, null, false, false, read.Refusal);
        if (read.Value is AppliedTrialResult applied) return new(null, null, false, false, ProposalAppliedRecord.NoTrialRows(applied));
        if (read.Value is not AvailableTrialResult { Report: { } report }) return new(null, null, false, false,
            new Refusal(RefusalCodes.DifferenceNoTrial, FailureReason.NotFound, "The Proposal has no saved Trial report to check."));
        var (expectations, problem) = Expectations(request);
        if (problem is not null) return new(null, null, false, false, problem);
        var gate = ((AvailableTrialResult)read.Value).Gate;
        // Expected rows and limits say nothing about a word with no reading, so a check cannot pass over its hold.
        var open = report.OpenWords is { Count: > 0 } words ? TrialGateEvaluation.OpenReason(words)
            : TrialGateEvaluation.HoldsOnUnjudgedOpenWords(gate) ? gate!.Reason : null;
        // Nor do they say how much the parser had to search.
        var work = TrialGateEvaluation.UndeclaredWorkRise(report) is { } rise ? TrialGateEvaluation.WorkReason(rise) : null;
        var holds = new[] { TrialGateEvaluation.HoldsOnMeasurement(gate) ? gate!.Reason : null, open, work }.OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
        var gateHold = holds.Length == 0 ? null : string.Join(" ", holds);
        var delta = TrialReadingDelta.Check(new ReadTrialDeltaRequest(request.ProjectPath, JobId: report.Pins.TrialJobId), expectations!, actor,
            new ManifestOptions(false, request.KeepCase), request.WriteReceipt, null, bounded ? Vet : null,
            withholdReceipt: gateHold is not null || report.DroppedGrammar is { IsClean: false });
        if (!delta.Succeeded) return new(null, null, false, false, delta.Refusal);
        var body = ProjectionJson.ToNode(delta.Value!)!.AsObject();
        foreach (var key in new[] { "classes", "manifests", "groups", "remapped" }) body.Remove(key);
        var state = delta.Value!.Expectations?.State ?? ReadingExpectationStates.Green;
        var summary = SummaryOfCheck(body);
        if (report.DroppedGrammar is { } dropped)
        {
            body["droppedGrammar"] = bounded ? BriefDroppedGrammar(dropped) : ProjectionJson.ToNode(dropped);
            summary["droppedGrammar"] = BriefDroppedGrammar(dropped);
        }
        // The report's own gate, which a file holding only this line would otherwise not say.
        if (report.Gate is { } own)
            body["gate"] = new JsonObject { ["state"] = own.State.Name(), ["reason"] = own.Reason };
        if (gateHold is not null)
        {
            body["gateHold"] = gateHold;
            summary["gateHold"] = gateHold;
        }
        var green = gateHold is null && state == ReadingExpectationStates.Green && report.DroppedGrammar is null or { IsClean: true };
        return new(body, summary, green, delta.Value.Receipt is not null, null);
    }

    private static string Dotted(params string[] path) => string.Join('.', path);

    internal static Refusal? Vet(ReadingDelta delta)
    {
        var body = ProjectionJson.ToNode(delta)!.AsObject();
        foreach (var key in new[] { "classes", "manifests", "groups", "remapped" }) body.Remove(key);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(body.ToJsonString());
        if (bytes <= ProposalTrialRequest.BudgetBytes) return null;
        return OverBudget(LargestField(body), bytes);
    }

    private static string LargestField(JsonObject body)
    {
        static int Size(JsonNode? node) => node is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(node.ToJsonString());
        var top = body.OrderByDescending(pair => Size(pair.Value)).FirstOrDefault();
        if (top.Key == "expectations" && top.Value is JsonObject expectations && expectations.Count > 0)
            return Dotted("expectations", expectations.OrderByDescending(pair => Size(pair.Value)).First().Key);
        return top.Key ?? Dotted("expectations", "doubledWords");
    }

    private static JsonObject SummaryOfCheck(JsonObject body)
    {
        var summary = new JsonObject();
        var expectations = body["expectations"]?.AsObject();
        if (expectations is not null)
            foreach (var key in new[] { "state", "reason", "mismatchedWords", "manifestWordsNotMeasured", "doubled", "doubledDeclared",
                         "doubledUndeclared", "doubledParsedBefore", "maxDoubled", "maxDoubledFrac", "doubledOverCap", "trialWordCount" })
                if (expectations[key] is { } value) summary[key] = value.DeepClone();
        if (body["counts"] is { } counts) summary["counts"] = counts.DeepClone();
        if (body["receipt"] is { } receipt) summary["receipt"] = receipt.DeepClone();
        return summary;
    }

    private static (TrialExpectations? Expectations, Refusal? Problem) Expectations(ProposalTrialRequest request)
    {
        IReadOnlyList<string>? Rows(string? path, string flag, out Refusal? problem)
        {
            problem = null;
            if (path is null) return null;
            if (!File.Exists(path))
            {
                problem = Invalid($"--{flag} names a file that exists; '{path}' does not.");
                return null;
            }
            return File.ReadAllLines(path);
        }
        var retired = Rows(request.ExpectRetired, "expect-retired", out var first);
        var added = Rows(request.ExpectAdded, "expect-added", out var second);
        var gold = Rows(request.ExpectGoldDoubled, "expect-gold-doubled", out var third);
        var problem = first ?? second ?? third;
        return problem is not null ? (null, problem)
            : (new TrialExpectations(retired, added, request.MaxDoubled, request.MaxDoubledFrac, gold), null);
    }

    private static JsonArray UnresolvedWords(ProposalTrialRequest request, ReviewReadRequest review, string? parserPath)
    {
        var read = TrialReviewReads.ReadStoredWhole(request.ProjectPath, review, parserPath);
        var node = read.Succeeded ? JsonNode.Parse(JsonSerializer.Serialize(read.Value, ReviewJson.Options)) : null;
        return node?["report"]?["losses"]?["retirementAttestation"]?["unresolvedWords"]?.DeepClone() as JsonArray ?? [];
    }

    private static string? ReportIdOf(TrialReviewResult result) =>
        result is AvailableTrialResult { Report: { } report } ? report.ReportId : null;

    private static string Compact(TrialReviewResult result) =>
        JsonNode.Parse(JsonSerializer.Serialize(result, ReviewJson.Options))!.ToJsonString();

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

    private static (string? Json, Refusal? Refusal) SummaryOf(TrialReviewResult result, int limit, DeltaFacts? facts = null, AlertRead? alerts = null)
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
            ["gate"] = new JsonObject { ["state"] = report["gate"]?["state"]?.DeepClone(), ["reason"] = report["gate"]?["reason"]?.DeepClone() },
        };
        foreach (var key in new[] { "jobStatus", "exportPath", "exportSha256", "latestWorkingSetTrial" })
            if (whole[key] is { } value) summary[key] = value.DeepClone();
        if (facts?.ComparisonComplete is { } comparisonComplete) summary["comparisonComplete"] = comparisonComplete;
        summary["next"] = new JsonArray(
            JsonValue.Create("motif proposal trial --project <fwdata> " + pins?["proposalId"] + " --job " + pins?["trialJobId"] + " --out <file.jsonl> --select report"),
            JsonValue.Create("motif proposal trial --project <fwdata> " + pins?["proposalId"] + " --job " + pins?["trialJobId"] + " --out <file.jsonl> --max-doubled 0"));
        if (((AvailableTrialResult)result).Report.DroppedGrammar is { } dropped)
            summary["droppedGrammar"] = BriefDroppedGrammar(dropped);
        var steps = summary["next"]!.AsArray();
        foreach (var step in DroppedGrammarSteps(((AvailableTrialResult)result).Report).Reverse())
            steps.Insert(0, JsonValue.Create(step));
        if (report["affected"] is { } affected) summary["affected"] = affected.DeepClone();
        if (report["canary"] is { } canary) summary["canary"] = canary.DeepClone();
        if (report["build"] is { } build) summary["build"] = build.DeepClone();
        if (report["declaredGate"] is JsonObject declaredGate) summary["declaredGate"] = FirstSetsOf(declaredGate);
        if (report["losses"]?["retirementAttestation"] is JsonObject attestation)
            summary["retirementAttestation"] = new JsonObject
            {
                ["reportDigest"] = attestation["reportDigest"]?.DeepClone(), ["complete"] = attestation["complete"]?.DeepClone(),
                ["caseCount"] = attestation["caseCount"]?.DeepClone(), ["lostCopies"] = attestation["lostCopies"]?.DeepClone(),
                ["rowCount"] = attestation["rowCount"]?.DeepClone(), ["limitations"] = attestation["limitations"]?.DeepClone(),
                ["waivedWords"] = attestation["waivedWords"]?.DeepClone(), ["unresolvedWords"] = attestation["unresolvedWords"]?.DeepClone(),
            };
        // Flags only: the reason itself is read in the whole report.
        if (report["expectedWorkReason"] is not null) summary["workRiseDeclared"] = true;
        if (report["unusedWorkReason"] is not null) summary["workDeclarationUnused"] = true;
        if (report["lossDeclarations"] is { } declarations) summary["lossDeclarations"] = declarations.DeepClone();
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
        var gate = report["gate"] as JsonObject;
        foreach (var name in (string[])["totalSeconds", "phases", "beforeParsedAgain"])
            if (whole[name] is { } times) summary[name] = times.DeepClone();
        int Count(JsonNode? node) => node is JsonArray array ? array.Count : 0;
        var openRecorded = report["openWords"] is not null || report["openWaivedWords"] is not null;
        summary["counts"] = new JsonObject
        {
            ["lost"] = gate?["lostWords"]?.DeepClone(), ["unexpectedLosses"] = Count(gate?["unexpectedLosses"]),
            ["expectedLosses"] = Count(gate?["expectedLosses"]), ["stopped"] = report["stoppedWordsTotal"]?.GetValue<long>() ?? Count(report["stoppedWords"]),
            ["held"] = Count(report["heldWords"]), ["heldWaived"] = Count(report["heldWaivedWords"]),
            ["doubled"] = Count(report["doubledWords"]),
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
        }
        JsonArray? alertRows = null;
        summary = WithAlertsFirst(summary, AlertsOf(alerts ?? new AlertRead(null, "The Alerts are not raised for this answer; read them with proposal trial."), out alertRows));
        var header = summary.ToJsonString();
        var headerBytes = System.Text.Encoding.UTF8.GetByteCount(header);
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
        };
        if (openRecorded) lists["open"] = Words(report["openWords"]);
        lists["noLongerOpen"] = Words(report["declaredOpenButRead"]);
        if (facts is not null)
        {
            lists["changed"] = [.. facts.Changed];
            lists["gained"] = [.. facts.Gained];
        }
        var shown = lists.ToDictionary(pair => pair.Key, pair => Math.Min(limit, pair.Value.Count), StringComparer.Ordinal);
        while (true)
        {
            var top = new JsonObject();
            foreach (var (name, words) in lists)
                top[name] = new JsonObject
                {
                    ["words"] = new JsonArray(words.Take(shown[name]).Select(word => (JsonNode?)JsonValue.Create(word)).ToArray()),
                    ["omitted"] = TotalOf(name, words.Count, facts, report["stoppedWordsTotal"]?.GetValue<long>()) - shown[name],
                };
            summary["top"] = top;
            var json = summary.ToJsonString();
            if (System.Text.Encoding.UTF8.GetByteCount(json) <= ProposalTrialRequest.BudgetBytes)
            {
                // The Alert rows are never cut and are outside the budget; everything else fits it.
                if (alertRows is not null) summary["alerts"]!["rows"] = alertRows;
                return (summary.ToJsonString(), null);
            }
            var longest = shown.OrderByDescending(pair => pair.Value).First();
            if (longest.Value == 0) return (null, OverBudget("top", System.Text.Encoding.UTF8.GetByteCount(json)));
            shown[longest.Key] = longest.Value / 2;
        }
    }

    /// <summary>The most declared word sets a summary names; the report names them all.</summary>
    private const int NamedSets = 5;

    // A project can declare many word sets, so the summary names the first few and counts the rest.
    private static JsonObject FirstSetsOf(JsonObject declaredGate)
    {
        var brief = declaredGate.DeepClone().AsObject();
        foreach (var (owner, key, omitted) in new[] { (brief, "wordSets", "wordSetsOmitted"), (brief["declaredSets"] as JsonObject, "sets", "setsOmitted") })
        {
            if (owner?[key] is not JsonArray all || all.Count <= NamedSets) continue;
            owner[key] = new JsonArray([.. all.Take(NamedSets).Select(item => item?.DeepClone())]);
            owner[omitted] = all.Count - NamedSets;
        }
        return brief;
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
    private static JsonObject AlertsOf(AlertRead read, out JsonArray? rows)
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
        return new JsonObject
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

    private static CommandOutcome<ProposalTrialAnswer> Answer(string json, bool green = true) =>
        CommandOutcome<ProposalTrialAnswer>.Success(new ProposalTrialAnswer(json, green));

    private static CommandOutcome<ProposalTrialAnswer> Refuse(Refusal refusal) => CommandOutcome<ProposalTrialAnswer>.Refused(refusal);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string ProductVersionOf() => SIL.Motif.Host.MotifProductVersion.CurrentText;
}
