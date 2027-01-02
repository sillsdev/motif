using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Assess;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The stored-report reads the CLI and the MCP server share, so both surfaces return the same
/// <see cref="TrialReviewResult"/> for the same Trial.
/// </summary>
public static class TrialReviewReads
{
    /// <summary>Reads a saved report without creating or upgrading the project's store.</summary>
    public static CommandOutcome<TrialReviewResult> ReadStored(string projectPath, ReviewReadRequest request,
        string? parserPath = null, Actor? asker = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(projectPath, Absent(request), (database, project) =>
            TrialRetirementPaging.Apply(
                WithSizeGuidance(WithGuideSections(Refused(ReadReport(database, parserPath,
                    request with { ProjectKey = ProjectWorkspaceKey.Compute(project) }),
                    database, parserPath, asker), database, project), database, project),
                request.EffectiveDetail == DetailLevel.Full ? null : request.Cursor,
                request.EffectiveDetail == DetailLevel.Full ? null : request.Limit));
    }

    /// <summary>Reads a saved report with every retirement row, unpaged, for a caller that writes them to a file.</summary>
    public static CommandOutcome<TrialReviewResult> ReadStoredWhole(string projectPath, ReviewReadRequest request,
        string? parserPath = null, Actor? asker = null, bool includeSizeGuidance = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(projectPath, Absent(request), (database, project) =>
        {
            var read = Refused(ReadReport(database, parserPath, request with { ProjectKey = ProjectWorkspaceKey.Compute(project) }),
                database, parserPath, asker);
            return includeSizeGuidance ? WithSizeGuidance(read, database, project) : read;
        });
    }

    private static CommandOutcome<TrialReviewResult> Refused(CommandOutcome<TrialReviewResult> read,
        SIL.Motif.Host.Store.MotifDatabase database, string? parserPath, Actor? asker) =>
        asker is null ? read : ApplyAuthorization.WithRefusedStops(read, database, asker, parserPath);

    // Only the summary carries the guidance-only size line.
    internal static CommandOutcome<TrialReviewResult> WithSizeGuidance(CommandOutcome<TrialReviewResult> read,
        SIL.Motif.Host.Store.MotifDatabase database, SIL.Motif.Contract.Projects.ProjectLocator project) =>
        read.Value is AvailableTrialResult { Report.Detail: DetailLevel.Summary } available
            ? CommandOutcome<TrialReviewResult>.Success(available with
            {
                SizeGuidance = ProposalSizeGuidance.Read(database, project, available.Report.Pins.ProposalId, available.Report),
            })
            : read;

    // Only the summary names the Guide sections the Proposal affects (#1282).
    private static CommandOutcome<TrialReviewResult> WithGuideSections(CommandOutcome<TrialReviewResult> read,
        SIL.Motif.Host.Store.MotifDatabase database, SIL.Motif.Contract.Projects.ProjectLocator project,
        TrialProjectRead? shared = null)
    {
        read = WithFeatureNames(read, database, project);
        return read.Value is AvailableTrialResult { Report.Detail: DetailLevel.Summary } available
            ? CommandOutcome<TrialReviewResult>.Success(available with
            {
                Report = available.Report with
                {
                    GuideSections = shared is null
                        ? ProposalGuideSections.Read(database, project, available.Report.Pins.ProposalId)
                        : ProposalGuideSections.ReadShared(database, project, available.Report.Pins.ProposalId, shared),
                    Reaffirmations = ProposalGuideSections.Reaffirmations(database, available.Report.Pins.ProposalId),
                },
            })
            : read;
    }

    // The stored report names changed features, allomorphs, and senses by id without project objects.
    internal static CommandOutcome<TrialReviewResult> WithFeatureNames(CommandOutcome<TrialReviewResult> read,
        SIL.Motif.Host.Store.MotifDatabase database, SIL.Motif.Contract.Projects.ProjectLocator project) =>
        read.Value is AvailableTrialResult { Report.Losses.PartialLosses: { } partial } available &&
        (partial.FeatureOnly is not null || partial.AllomorphOnly is not null || partial.SenseReduced is not null)
            ? CommandOutcome<TrialReviewResult>.Success(available with
            {
                Report = available.Report with
                {
                    Losses = available.Report.Losses with
                    {
                        PartialLosses = TrialAlertReader.NamedPartialChanges(database, project, partial),
                    },
                },
            })
            : read;

    /// <summary>
    /// Reads a stored report with what its Trial job found the parser dropped. Every reader that shows a report's
    /// gate reads it here.
    /// </summary>
    public static CommandOutcome<TrialReviewResult> ReadReport(
        SIL.Motif.Host.Store.MotifDatabase database, string? parserPath, ReviewReadRequest request) =>
        WithDroppedGrammar(new TrialReviewCommands(database, parserPath).Read(request), database);

    // The stored report is about words; what the parser left out of the grammar comes from the Trial job's result.
    internal static CommandOutcome<TrialReviewResult> WithDroppedGrammar(CommandOutcome<TrialReviewResult> read,
        SIL.Motif.Host.Store.MotifDatabase database)
    {
        if (read.Value is not AvailableTrialResult) return read;
        read = WithTimes(read, database);
        var available = (AvailableTrialResult)read.Value!;
        var dropped = Trials.DroppedGrammarOfJob(database, available.Report.Pins.TrialJobId);
        if (dropped is null) return read;
        var unreadable = Trials.HermitCrabDropsOfJob(database, available.Report.Pins.TrialJobId);
        return CommandOutcome<TrialReviewResult>.Success(available with
        {
            Report = available.Report with { HermitCrabDrops = unreadable, DroppedGrammar = dropped, Gate = Gated(available.Report.Gate, dropped) },
            Gate = Gated(available.Gate, dropped),
        });
    }

    private static CommandOutcome<TrialReviewResult> WithTimes(CommandOutcome<TrialReviewResult> read,
        SIL.Motif.Host.Store.MotifDatabase database)
    {
        var available = (AvailableTrialResult)read.Value!;
        var job = new SIL.Motif.Worker.Jobs.JobRepository(database).Get(available.Report.Pins.TrialJobId);
        if (job is null || TrialTimes.Of(job) is not { } times) return read;
        return CommandOutcome<TrialReviewResult>.Success(available with
        {
            TotalSeconds = times.TotalSeconds, Phases = times.Phases, BeforeParsedAgain = times.BeforeParsedAgain,
            ParserWaitSeconds = times.ParserWaitSeconds,
        });
    }

    /// <summary>The same answer with its total measured by the command that ran the Trial.</summary>
    public static CommandOutcome<TrialReviewResult> WithCommandTime(CommandOutcome<TrialReviewResult> read,
        TimeSpan elapsed) => WithCommandTime(read, elapsed, null);

    /// <summary>The same answer with its total measured by the command that ran the Trial, naming the CLI report read.</summary>
    public static CommandOutcome<TrialReviewResult> WithCommandTime(CommandOutcome<TrialReviewResult> read,
        TimeSpan elapsed, TimeSpan? cliReport)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (read.Value is not AvailableTrialResult { Phases: { } phases } available) return read;
        var reportSeconds = cliReport is { } report ? Math.Round(Math.Max(0, report.TotalSeconds), 3) : 0;
        var all = reportSeconds > 0
            ? phases.Concat([new TrialPhase(TrialPhaseNames.CliReport, reportSeconds)]).ToArray()
            : phases;
        var times = TrialTimes.Totalled(all, elapsed.TotalSeconds, available.BeforeParsedAgain);
        return CommandOutcome<TrialReviewResult>.Success(available with
        {
            TotalSeconds = times.TotalSeconds, Phases = times.Phases, ParserWaitSeconds = times.ParserWaitSeconds,
        });
    }

    // Only a green verdict changes state; the others already fail a script.
    internal static TrialGate? Gated(TrialGate? gate, DroppedGrammar dropped)
    {
        if (gate is null || dropped.IsClean) return gate;
        var found = dropped.Introduced.Count > 0;
        var code = found ? RefusalCodes.ApplyDroppedGrammar : RefusalCodes.ApplyNotReady;
        var count = found ? dropped.Introduced.Count + dropped.OmittedFindings : 1;
        var hold = new TrialHold(found ? TrialHoldKind.DroppedGrammar : TrialHoldKind.UncheckedGrammar, count, [],
            found ? "Change the Proposal so the parser keeps the whole grammar, then run a fresh Trial."
                : "Run a fresh Trial whose grammar is checked.", null);
        if (gate.State != TrialGateState.Green)
            return TrialGateEvaluation.AlsoHolds(gate, hold, $"Apply will also refuse this Proposal ({code}).");
        var detail = found
            ? $"Apply will refuse this Proposal ({code}): " +
              $"{Readiness.DescribeDroppedGrammar(dropped, brief: true)}. The word results are separate and unchanged by this."
            : $"Apply will refuse this Proposal ({code}): " + Readiness.DescribeUncheckedGrammar(dropped) + ".";
        return TrialGateEvaluation.AlsoHolds(gate, hold, detail) with
        {
            State = found ? TrialGateState.DroppedGrammar : TrialGateState.Unmeasured,
        };
    }

    /// <summary>The outcome of a read when the project has no Motif store yet.</summary>
    public static CommandOutcome<TrialReviewResult> Absent(ReviewReadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Validate() is { } invalid)
            return CommandOutcome<TrialReviewResult>.Refused(new Refusal(
                RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, invalid));
        if (request.ReportId is not null)
            return CommandOutcome<TrialReviewResult>.Refused(new Refusal(
                RefusalCodes.DifferenceNoTrial, FailureReason.NotFound,
                "The report was not found for this Proposal."));
        var missing = new NoTrialResult(request.ProposalId,
            [new ReadTarget(TargetKind.Tool, "Start a Trial", null, "motif_trial",
                new ReadArguments(Proposal: request.ProposalId))]);
        return request.Latest ? TrialReviewCommands.BoundLatest(missing) : CommandOutcome<TrialReviewResult>.Success(missing);
    }

    /// <summary>
    /// Reads the summary report of a finished Trial job, producing it from the job's retained evidence the
    /// first time, and attaches the gate a waiting caller gates on.
    /// </summary>
    /// <param name="projectPath">The project file.</param>
    /// <param name="productVersion">The running product version.</param>
    /// <param name="proposal">The proposal id.</param>
    /// <param name="job">The finished Trial job id.</param>
    /// <param name="parserPath">The active parser override, when supplied by the caller.</param>
    public static CommandOutcome<TrialReviewResult> ReadJob(
        string projectPath, string productVersion, string proposal, string job, string? parserPath = null) =>
        ReadJob(projectPath, productVersion, proposal, job, parserPath, withAlerts: false, static step => step(), onProgress: null);

    // Alerts first, so evidence is decoded before a project is held; only store steps retry.
    private static CommandOutcome<TrialReviewResult> ReadJob(
        string projectPath, string productVersion, string proposal, string job, string? parserPath, bool withAlerts,
        Func<Func<CommandOutcome<TrialReviewResult>>, CommandOutcome<TrialReviewResult>> storeStep,
        Action<string>? onProgress, Actor? asker = null)
    {
        using var reads = TrialProjectRead.Begin();
        AlertRead? alerts = null;
        if (withAlerts)
        {
            var reported = false;
            var ready = storeStep(() => ProjectStoreCommand.Run<TrialReviewResult>(projectPath, productVersion, (database, project) =>
            {
                var reports = new ReviewReportRepository(database);
                // Reading a stored report loads the Baseline, so only a missing one is read, and built, here.
                var hasReport = reports.HasReportForJob(job);
                if (!hasReport) onProgress?.Invoke("Building Trial report.");
                var built = hasReport ? null : Stored(new TrialReviewCommands(database, parserPath),
                    ProjectWorkspaceKey.Compute(project), proposal, job);
                if (built is { Succeeded: false }) return built;
                reported = reports.HasReportForJob(job);
                if (reported) reads.ReadAheadOfTheBaseline(database, project, proposal);
                return CommandOutcome<TrialReviewResult>.Success(
                    new TrialJobResult(proposal, job, JobStatus.Completed, null, null));
            }));
            if (!ready.Succeeded) return ready;
            if (reported)
            {
                onProgress?.Invoke("Reading Trial Alerts.");
                alerts = ProposalTrialReads.AlertsOfJob(projectPath, job);
            }
        }
        onProgress?.Invoke("Reading Trial report.");
        var answer = storeStep(() => ProjectStoreCommand.Run<TrialReviewResult>(projectPath, productVersion, (database, project) =>
        {
            var commands = new TrialReviewCommands(database, parserPath);
            var key = ProjectWorkspaceKey.Compute(project);
            var read = Stored(commands, key, proposal, job);
            if (!read.Succeeded || read.Value is not AvailableTrialResult available) return read;
            var gate = InProject(available.Report.Gate ?? GateOf(available, [], ReadGateWords(commands, key, proposal, available)),
                database.Project.FullFwDataPath, available.Report.Pins.ProposalId);
            var gated = CommandOutcome<TrialReviewResult>.Success(available with
            {
                Gate = gate, Report = available.Report.Gate is null ? available.Report : available.Report with { Gate = gate },
            });
            return TrialRetirementPaging.Apply(WithSizeGuidance(Refused(
                WithGuideSections(WithDroppedGrammar(gated, database), database, project, shared: withAlerts ? reads : null),
                database, parserPath, asker), database, project));
        }));
        return alerts is null ? answer : ProposalTrialReads.WithAlertsRead(alerts, answer);
    }

    // The job's stored report, built from the job's retained evidence when there is none yet.
    private static CommandOutcome<TrialReviewResult> Stored(TrialReviewCommands commands, string key, string proposal,
        string job)
    {
        var read = commands.Read(new ReviewReadRequest(key, proposal, JobId: job));
        return read.Value is TrialJobResult { ReportId: null }
            ? commands.ProduceAsync(new ReviewProduceRequest(key, proposal, job, null)).GetAwaiter().GetResult()
            : read;
    }

    /// <summary>
    /// As <see cref="ReadJob(string, string, string, string, string?)"/> for a caller whose wait has just seen the job end: the runner may still hold the store's
    /// write lock then, so a busy store is retried until <paramref name="timeout"/> instead of ending the command.
    /// </summary>
    /// <param name="projectPath">The project file.</param>
    /// <param name="productVersion">The running product version.</param>
    /// <param name="proposal">The proposal id.</param>
    /// <param name="job">The finished Trial job id.</param>
    /// <param name="timeout">How long a busy store is retried.</param>
    /// <param name="cancellationToken">Ends the retry and the wait for the report.</param>
    /// <param name="parserPath">The active parser override, when supplied by the caller.</param>
    /// <param name="reportWait">How long to wait for a report another process is building, or null to wait it out.</param>
    /// <param name="onProgress">Told when the read waits for that report.</param>
    /// <param name="withAlerts">Whether the Trial's Alerts are read with the result.</param>
    /// <param name="asker">Who would apply; with one, the answer says what Apply would refuse them.</param>
    /// <param name="onReadElapsed">Told how long reading the report took after the worker released the report turn.</param>
    public static CommandOutcome<TrialReviewResult> ReadJobAfterWait(
        string projectPath, string productVersion, string proposal, string job, TimeSpan timeout,
        CancellationToken cancellationToken = default, string? parserPath = null, TimeSpan? reportWait = null,
        Action<string>? onProgress = null, bool withAlerts = false, Actor? asker = null,
        Action<TimeSpan>? onReadElapsed = null)
    {
        var fullPath = SIL.Motif.Host.MachineScope.FullPath(projectPath);
        var store = ProjectDatabaseCatalog.DatabasePathFor(
            new SIL.Motif.Contract.Projects.ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath)));
        IDisposable? turn;
        try
        {
            turn = TrialReportTurn.TryTakeOrGoOn(store, job, reportWait,
                exception => onProgress?.Invoke("Could not take turns over the Trial report: " + exception.Message),
                cancellationToken,
                () => onProgress?.Invoke("Waiting for the Trial report to be written."));
        }
        catch (OperationCanceledException)
        {
            return CommandOutcome<TrialReviewResult>.Refused(new Refusal(RefusalCodes.JobWaitCancelled, FailureReason.Cancelled,
                "Waiting for job '" + job + "' was cancelled while its Trial report was being written.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["jobId"] = job }));
        }
        if (turn is null)
            return CommandOutcome<TrialReviewResult>.Refused(new Refusal(RefusalCodes.JobWaitTimeout, FailureReason.Busy,
                "Timed out after " + reportWait + " waiting for job '" + job + "': its Trial report is still being written. " +
                "This is a wait timeout, not a failed job. Read the report with 'proposal trial " + proposal +
                " --project <fwdata>'.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["jobId"] = job }));
        using (turn)
        {
            var readStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                return ReadJob(projectPath, productVersion, proposal, job, parserPath, withAlerts,
                    step => JobWait.RunStoreWithinAsync(step, job, timeout, cancellationToken, startsJob: true)
                        .GetAwaiter().GetResult(),
                    onProgress, asker);
            }
            finally
            {
                onReadElapsed?.Invoke(System.Diagnostics.Stopwatch.GetElapsedTime(readStarted));
            }
        }
    }

    /// <summary>The gate with the project and Proposal written into its commands, so they run as printed.</summary>
    internal static TrialGate InProject(TrialGate gate, string fwDataPath, string proposalId)
    {
        var project = Queries.TrialAdvice.ProjectArg(fwDataPath);
        string Written(string text) => text.Replace("<fwdata>", project, StringComparison.Ordinal)
            .Replace("<proposalId>", proposalId, StringComparison.Ordinal);
        return gate with
        {
            Reason = gate.Reason is { } reason ? Written(reason) : null,
            Holds = gate.Holds?.Select(hold => hold with { Remedy = Written(hold.Remedy) }).ToArray()!,
        };
    }

    /// <summary>The words a report's rows name, when the report can list them.</summary>
    /// <param name="LostWords">Words that went from analysed to no analysis, or lost a confirmed reading.</param>
    /// <param name="StoppedWords">Words stopped by a budget or timeout that had a Reading or finished in the Baseline.</param>
    public sealed record GateWords(IReadOnlyList<string>? LostWords, IReadOnlyList<string>? StoppedWords);

    /// <summary>Evaluates captured facts with the shared Trial gate policy.</summary>
    public static TrialGate GateOf(AvailableTrialResult result, IReadOnlyCollection<string> expectedLosses, GateWords words) =>
        TrialGateEvaluation.GateOf(result, expectedLosses, new(words.LostWords, words.StoppedWords));

    private static GateWords ReadGateWords(TrialReviewCommands commands, string key, string proposal,
        AvailableTrialResult available)
    {
        var lost = new List<string>();
        var lostListed = true;
        foreach (var flag in new[] { ReviewFlagId.NewWordFailures, ReviewFlagId.ConfirmedReadingsLost })
        {
            if (PageWords(commands, key, proposal, available, flag, null) is { } rows)
                lost.AddRange(rows.Select(row => row.Word));
            else lostListed = false;
        }
        var stopped = PageWords(commands, key, proposal, available, null, "incomplete")?
            .Where(row => (row.OtherCases ?? []).Select(other => (other.Before, other.After)).Prepend((row.Before, row.After))
                .Any(one => one.After.Completion == Completion.Stopped && one.Before.ObservedReadingCount > 0))
            .Select(row => row.Word).ToArray();
        return new GateWords(lostListed ? lost : null, stopped);
    }

    private static IReadOnlyList<SIL.Motif.Contract.Review.WordRow>? PageWords(TrialReviewCommands commands, string key,
        string proposal, AvailableTrialResult available, ReviewFlagId? flag, string? filter)
    {
        var rows = new List<SIL.Motif.Contract.Review.WordRow>();
        string? cursor = null;
        do
        {
            var page = commands.Read(new ReviewReadRequest(key, proposal, ReportId: available.Report.ReportId,
                Detail: DetailLevel.Full, Section: "wordforms", Flag: flag, Filter: filter, Cursor: cursor, Limit: 200));
            if (!page.Succeeded || page.Value is not AvailableTrialResult { Report.Page: { } items }) return null;
            rows.AddRange(items.Items.OfType<SIL.Motif.Contract.Review.WordRow>());
            cursor = items.NextCursor;
        } while (cursor is not null);
        return rows;
    }

    /// <summary>The recorded incompleteness that prevents a Trial from establishing a green gate.</summary>
    public static string? UnusableReason(TrialReviewResult result) => TrialGateEvaluation.UnusableReason(result);

    /// <summary>
    /// Why a Trial job that ended without a finished measurement must not look green, or <see langword="null"/>
    /// for a completed job.
    /// </summary>
    public static string? UnfinishedReason(JobStatusResponse job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Status is JobStatus.Completed or null ? null
            : "The Trial did not finish measuring: job " + job.JobId + " ended as " + JobStatusJson.ToWire(job.Status.Value) +
              (job.FailureCategory is { } category and not JobFailureCategory.None
                  ? " (" + JobFailureCategoryJson.ToWire(category) + ")" : "") +
              (job.FailureDetail is { Length: > 0 } detail ? ": " + detail.TrimEnd('.') : "") +
              ". Read `motif jobs show` for the failure detail.";
    }
}
