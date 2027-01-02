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
        var summary = PagedSummary(projectPath, result, limit, facts, alerts, actor, parserPath, request: null);
        return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
    }

    // Says before an Apply that it would record no coverage, so that the one measurement can be made first.
    private static string Noticed(string projectPath, string json)
    {
        var answer = JsonNode.Parse(json)!.AsObject();
        if (answer["jobId"]?.GetValue<string>() is not { } jobId) return json;
        if (CoverageNotice(projectPath, jobId) is not { } notice) return json;
        answer["coverageNotice"] = notice;
        return answer.ToJsonString(BoundedReviewSummary.Written);
    }

    private static string? CoverageNotice(string projectPath, string jobId) =>
        ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<string?>.Success(null),
            (database, project) => CommandOutcome<string?>.Success(Grammar.GrammarCoverage.ForTrial(database, project, jobId))).Value;

    // The notice is in the summary before it is measured, and on its page.
    private static (string? Json, Refusal? Refusal) PagedSummary(string projectPath, TrialReviewResult result, int limit,
        BoundedReviewSummary.DeltaFacts? facts, AlertRead alerts, Actor actor, string? parserPath,
        ProposalTrialRequest? request, string? savedReportId = null)
    {
        var budget = BoundedReviewSummary.SummaryBudget.Default(limit);
        if (result is not AvailableTrialResult { Report: { } report })
        {
            var unpaged = BoundedReviewSummary.Project(result, alerts, facts, page: null, coverageNotice: null, request, budget, savedReportId);
            return (unpaged.Json, unpaged.Refusal);
        }
        var notice = CoverageNotice(projectPath, report.Pins.TrialJobId);
        var verdict = ApplyVerdict.Read(projectPath, report.Pins.ProposalId, actor, parserPath);
        using var page = new TrialPage.Source(projectPath, report, alerts, verdict, actor, notice, limit,
            (result as AvailableTrialResult)?.SizeGuidance);
        var projected = BoundedReviewSummary.Project(result, alerts, facts, page, notice, request, budget, savedReportId);
        return (projected.Json, projected.Refusal);
    }

    /// <summary>The result with the Trial's Alerts beside it, rows and all, as the report's summary carries them.</summary>
    public static CommandOutcome<TrialReviewResult> WithAlerts(string projectPath, CommandOutcome<TrialReviewResult> read)
    {
        if (read.Value is not AvailableTrialResult available) return read;
        return CommandOutcome<TrialReviewResult>.Success(Beside(available, AlertsFor(projectPath, available)));
    }

    private static AvailableTrialResult Beside(AvailableTrialResult available, AlertRead read)
    {
        var alerts = BoundedReviewSummary.AlertsOf(read, out var rows);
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
                ? CommandOutcome<string>.Refused(ProposalAppliedRecord.NoTrialRows(database, applied))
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
            return Bad("--select is a comma-separated combination of report, rows, stopped, gained and lost, or open, doubled or lost-readings alone.",
                "report", "rows", "stopped", "gained", "lost", "open", "doubled", "lost-readings");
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
            TrialReviewReads.WithSizeGuidance(ApplyAuthorization.WithRefusedStops(TrialReviewReads.WithFeatureNames(TrialReviewReads.WithDroppedGrammar(new TrialReviewCommands(database, parserPath)
            {
                Phases = phases,
                Reads = new(() => reads.PatternsThenRelease(database, ProjectWorkspaceKey.Compute(project)),
                    () => reads.Opinions(database, database.Project)),
            }.ProduceAsync(new ReviewProduceRequest(
                ProjectWorkspaceKey.Compute(project), request.ProposalId, review.JobId, review.ReportId, declared,
                request.ExpectDeclaredSets, goldDoubled, capped, actor.Identity, open, request.ExpectWork,
                lostReadings, request.ExpectSplitListed)).GetAwaiter().GetResult(), database), database, project), database, actor, parserPath), database, project));
        if (!produced.Succeeded) return Refuse(produced.Refusal!);
        // The refresh's own times replace the Trial's, which the saved report still holds.
        AvailableTrialResult? Timed()
        {
            if (produced.Value is not AvailableTrialResult available) return null;
            var times = TrialTimes.Totalled(phases.Recorded(TrialPhaseNames.Refresh), TrialPhaseLog.Since(started), null);
            return available with { TotalSeconds = times.TotalSeconds, Phases = times.Phases, BeforeParsedAgain = null, ParserWaitSeconds = null };
        }
        var limit = request.Limit ?? ProposalTrialRequest.DefaultLimit;
        (AlertRead Alerts, BoundedReviewSummary.DeltaFacts? Facts) Alerts()
        {
            var mark = System.Diagnostics.Stopwatch.GetTimestamp();
            var alerts = AlertsAndFacts(request.ProjectPath, produced.Value!, limit);
            phases.Add(TrialPhaseNames.Alerts, TrialPhaseLog.Since(mark));
            return alerts;
        }
        var refreshedId = ReportIdOf(produced.Value!);
        if (request.Out is null)
        {
            var (alerts, facts) = Alerts();
            var shown = Timed() ?? produced.Value!;
            var summary = PagedSummary(request.ProjectPath, shown, limit, facts, alerts, actor, parserPath, request, refreshedId);
            return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
        }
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
        var compact = PagedSummary(request.ProjectPath, last, limit, changes, raised, actor, parserPath, request, refreshedId);
        return compact.Refusal is not null ? written : Answer(compact.Json!);
    }

    private static CommandOutcome<ProposalTrialAnswer> Summary(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath, int limit)
    {
        var read = TrialReviewReads.ReadStoredWhole(request.ProjectPath, review, parserPath, asker: actor, includeSizeGuidance: true);
        if (!read.Succeeded) return Refuse(read.Refusal!);
        var (alerts, facts) = AlertsAndFacts(request.ProjectPath, read.Value!, limit);
        var summary = PagedSummary(request.ProjectPath, read.Value!, limit, facts, alerts, actor, parserPath, request);
        return summary.Refusal is not null ? Refuse(summary.Refusal) : Answer(summary.Json!);
    }

    // One measure of the Trial serves both the Alerts and the words that changed.
    private static (AlertRead Alerts, BoundedReviewSummary.DeltaFacts? Facts) AlertsAndFacts(string projectPath, TrialReviewResult result, int limit)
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
        return (alerts, new BoundedReviewSummary.DeltaFacts(measured.Counts, Words(ReadingDeltaClasses.Changed), Words(ReadingDeltaClasses.Gained),
            complete, partial));
    }

    // A missing block would read as no Alerts, so every failure becomes an unavailable one.
    private static TrialPartialLosses Named(string projectPath, TrialPartialLosses partial)
    {
        if (partial.FeatureOnly is null && partial.AllomorphOnly is null && partial.SenseReduced is null)
            return partial;
        var read = ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<TrialPartialLosses>.Success(partial), (database, project) =>
                CommandOutcome<TrialPartialLosses>.Success(
                    TrialAlertReader.NamedPartialChanges(database, project, partial)));
        return read.Value ?? partial;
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
        if (request.Select == DoubledSelect) return OutDoubled(request, review, actor, parserPath);
        if (request.Select == LostReadingsSelect) return OutLostReadings(request, review, actor, parserPath);
        var parts = request.Select?.Split(',') ?? ["report", "rows"];
        var selection = new TrialRowsSelection(parts.Contains("report"), parts.Contains("rows"), parts.Contains("stopped"),
            parts.Contains("gained"), parts.Contains("lost"));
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
    private const string DoubledSelect = "doubled";
    private const string LostReadingsSelect = "lost-readings";

    // Every word the report holds or already excuses, so the file replaces an earlier --expect-open list whole.
    private static CommandOutcome<ProposalTrialAnswer> OutOpen(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath)
    {
        if (ReadReportForDeclaration(request, review, actor, parserPath, out var report) is { } refused) return Refuse(refused);
        if (report!.OpenWords is null && report.OpenWaivedWords is null) return Refuse(new Refusal(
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

    // Keeps existing reasons; undeclared words get an empty reason so they keep holding.
    private static CommandOutcome<ProposalTrialAnswer> OutDoubled(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath)
    {
        if (ReadReportForDeclaration(request, review, actor, parserPath, out var report) is { } refused) return Refuse(refused);
        if (report!.HeldWords is null && report.DoubledWords is null && report.HeldWaivedWords is null)
            return Refuse(new Refusal(RefusalCodes.TrialExportUnavailable, FailureReason.Refused,
                "This Trial's report does not record which words doubled, so no list can be written. Run the Trial again: " +
                "motif trial --project <fwdata> " + report.Pins.ProposalId));
        var byWord = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var waived in report.HeldWaivedWords ?? [])
        {
            var key = waived.Split('\t', 2)[0].Trim().Normalize(System.Text.NormalizationForm.FormC);
            if (key.Length > 0) byWord.TryAdd(key, waived);
        }
        foreach (var word in (report.HeldWords ?? []).Concat(report.DoubledWords ?? []))
        {
            var key = word.Trim().Normalize(System.Text.NormalizationForm.FormC);
            if (key.Length > 0) byWord.TryAdd(key, word + "\t");
        }
        var lines = byWord.Values.Order(StringComparer.Ordinal).ToArray();
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(string.Concat(lines.Select(line => line + "\n")));
        if (OutFileGuard.WriteFile(request.Out!, bytes, request.Force, request.ProjectPath, actor) is { } failed) return Refuse(failed);
        return Answer(new JsonObject
        {
            ["exportPath"] = MachineScope.FullPath(request.Out!), ["written"] = DoubledSelect, ["words"] = lines.Length,
            ["reportId"] = report.ReportId,
        }.ToJsonString());
    }

    // Keeps existing reasons; undeclared causes get an empty reason so they keep holding.
    private static CommandOutcome<ProposalTrialAnswer> OutLostReadings(ProposalTrialRequest request, ReviewReadRequest review, Actor actor, string? parserPath)
    {
        if (ReadReportForDeclaration(request, review, actor, parserPath, out var report) is { } refused) return Refuse(refused);
        if (report!.Losses?.LostGoldReadings is not { } groups)
            return Refuse(new Refusal(RefusalCodes.TrialExportUnavailable, FailureReason.Refused,
                "This Trial's report does not record lost-reading causes, so no list can be written. Run the Trial again: " +
                "motif trial --project <fwdata> " + report.Pins.ProposalId));
        var byCause = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in groups.Where(item => item.Reason is not null))
            byCause.TryAdd(group.Cause, group.DeclarationLine(group.Reason!));
        foreach (var group in groups.Where(item => item.Reason is null))
            byCause.TryAdd(group.Cause, group.DeclarationLine(string.Empty));
        var lines = byCause.Values.Order(StringComparer.Ordinal).ToArray();
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(string.Concat(lines.Select(line => line + "\n")));
        if (OutFileGuard.WriteFile(request.Out!, bytes, request.Force, request.ProjectPath, actor) is { } failed) return Refuse(failed);
        return Answer(new JsonObject
        {
            ["exportPath"] = MachineScope.FullPath(request.Out!), ["written"] = LostReadingsSelect, ["causes"] = lines.Length,
            ["reportId"] = report.ReportId,
        }.ToJsonString());
    }

    private static Refusal? ReadReportForDeclaration(ProposalTrialRequest request, ReviewReadRequest review, Actor actor,
        string? parserPath, out ReportView? report)
    {
        report = null;
        if (OutFileGuard.Check(request.Out!, request.Force, request.ProjectPath, actor) is { } confined) return confined;
        var read = TrialReviewReads.ReadStoredWhole(request.ProjectPath, review, parserPath);
        if (!read.Succeeded) return read.Refusal!;
        if (read.Value is AppliedTrialResult applied) return ProposalAppliedRecord.NoTrialRows(request.ProjectPath, applied);
        if (read.Value is not AvailableTrialResult { Report: { } found }) return new Refusal(RefusalCodes.DifferenceNoTrial,
            FailureReason.NotFound, "The Proposal has no saved Trial report to read.");
        report = found;
        return null;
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

    internal static (string? Json, Refusal? Refusal) SummaryJson(TrialReviewResult result, int limit)
    {
        var projected = BoundedReviewSummary.Project(result, alerts: null, facts: null, page: null,
            coverageNotice: null, request: null, BoundedReviewSummary.SummaryBudget.Default(limit));
        return (projected.Json, projected.Refusal);
    }

    private static bool ValidSelect(string select)
    {
        if (select is OpenSelect or DoubledSelect or LostReadingsSelect) return true;
        var parts = select.Split(',');
        return parts.Length > 0 && parts.All(part => part is "report" or "rows" or "stopped" or "gained" or "lost");
    }

    private static Refusal Invalid(string message) => new(RefusalCodes.TrialCheckInvalid, FailureReason.InvalidArgument, message);

    private static CommandOutcome<ProposalTrialAnswer> Answer(string json) =>
        CommandOutcome<ProposalTrialAnswer>.Success(new ProposalTrialAnswer(json));

    private static CommandOutcome<ProposalTrialAnswer> Refuse(Refusal refusal) => CommandOutcome<ProposalTrialAnswer>.Refused(refusal);

    private static string ProductVersionOf() => SIL.Motif.Host.MotifProductVersion.CurrentText;
}
