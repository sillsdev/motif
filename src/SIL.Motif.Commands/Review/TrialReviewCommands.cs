using SIL.Motif.Host.Config;
using System.Text.Json;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>Reads and explicitly produces the shared report for one Trial.</summary>
public sealed class TrialReviewCommands(MotifDatabase database, string? parserPath = null)
{
    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    // The parser's key is read once per command object; the unavailable detail is built only when the key is null.
    private readonly Lazy<(string? Key, string? Detail)> _parser = new(() =>
    {
        var location = parserPath ?? JobRunnerLaunchOptions.ResolveParserPath();
        var key = ParserIdentity.ReadFreshKey(location);
        return (key, key is null ? PanGlossExecutable.UnavailableMessage(location) : null);
    });

    /// <summary>Reads frozen report facts without starting a parser or opening a live project.</summary>
    public CommandOutcome<TrialReviewResult> Read(ReviewReadRequest request) =>
        ReadCore(request, includeRegressions: true, trialListings: null);

    /// <summary>
    /// Reads frozen report facts for gate admission without attaching user-facing regression context.
    /// </summary>
    internal CommandOutcome<TrialReviewResult> ReadForGate(ReviewReadRequest request,
        IReadOnlyList<TrialJobListing>? trialListings = null) =>
        ReadCore(request, includeRegressions: false, trialListings: trialListings);

    private CommandOutcome<TrialReviewResult> ReadCore(ReviewReadRequest request, bool includeRegressions,
        IReadOnlyList<TrialJobListing>? trialListings)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Validate() is { } problem) return Invalid(problem);
        if (request.Trace)
        {
            var read = ReadCore(request with { Trace = false, Side = null, Cursor = null },
                includeRegressions, trialListings);
            if (!read.Succeeded) return read;
            if (read.Value is not AvailableTrialResult { Report.Word: { } word } available) return read;
            var trace = new ReviewTraceCommands(_database).Produce(new ReviewTraceRequest(request.ProjectKey,
                new ReviewReportId(available.Report.ReportId), word.Row.CaseKey, request.EffectiveSide!.Value,
                request.Cursor, request.Limit ?? 50));
            var traced = trace.Succeeded ? trace.Value! with { Links = [Resource(request.ProjectKey, available.Report.ReportId,
                "trace", "traces/" + Uri.EscapeDataString(trace.Value!.TraceId) + "?limit=" + (request.Limit ?? 50) +
                (request.Cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(request.Cursor)))] } : null;
            return trace.Succeeded ? CommandOutcome<TrialReviewResult>.Success(new AvailableTrialResult(
                available.Report with { Trace = traced }) { Gate = available.Gate }) : CommandOutcome<TrialReviewResult>.Refused(trace.Refusal!);
        }
        // Rows an Apply has not released yet answer only a read that names them.
        if (request.JobId is null && request.ReportId is null &&
            ProposalAppliedRecord.ReadTrial(_database, request.ProposalId) is { } applied)
        {
            if (ProposalAppliedRecord.MissingFromProject(_database, applied) is { } missing)
                return CommandOutcome<TrialReviewResult>.Refused(missing);
            var answer = NamingKeptReport(request, applied);
            return request.Latest ? BoundLatest(answer) : CommandOutcome<TrialReviewResult>.Success(answer);
        }
        // An unqualified read shows the gate Trial; --latest and an explicit job id keep the Trial they name.
        var listings = request.ReportId is null
            ? trialListings ?? Trials.OrderedListingsFor(_database, request.ProjectKey)
            : null;
        var job = listings is null ? null : Trials.SelectJob(listings, request.ProposalId, request.JobId);
        if (job is not null && request.JobId is null && !request.Latest &&
            Trials.SelectGateJob(listings!, request.ProposalId) is { } gateJob) job = gateJob;
        // A killed command leaves its row running; reading it says so and writes nothing.
        var status = job is null ? default
            : !JobStateMachine.IsTerminal(job.Status) &&
              new JobRepository(_database).GetWithoutDryRun(job.JobId) is { } row &&
              SIL.Motif.Worker.Jobs.InCommandClaim.IsAbandoned(_database, row)
                ? JobStatus.Interrupted : job.Status;
        if (request.ReportId is null && job is null)
        {
            if (ProposalAppliedRecord.ReadTrial(_database, request.ProposalId) is { } appliedRecord)
            {
                if (ProposalAppliedRecord.MissingFromProject(_database, appliedRecord) is { } missing)
                    return CommandOutcome<TrialReviewResult>.Refused(missing);
                return request.Latest ? BoundLatest(appliedRecord) : CommandOutcome<TrialReviewResult>.Success(appliedRecord);
            }
            var none = NoTrial(request.ProposalId);
            return request.Latest ? BoundLatest(none) : CommandOutcome<TrialReviewResult>.Success(none);
        }
        if (request.Latest)
        {
            var identity = LatestReport(request.ProjectKey, request.ProposalId, job!.JobId);
            var latestJob = new JobRepository(_database).Get(job.JobId)!;
            var frozen = SIL.Motif.Worker.Jobs.TrialJobInput.Parse(latestJob.InputJson);
            var completedAudit = latestJob.ResultJson is null ? null
                : SIL.Motif.Worker.Jobs.TrialJobHandler.TryParseCompletionReview(latestJob.ResultJson)?.AffectedAudit;
            var affected = completedAudit is not null && frozen.Affected is not null
                ? frozen.Affected with { Audit = completedAudit }
                : frozen.Affected;
            return BoundLatest(new TrialJobResult(request.ProposalId, job.JobId, status, identity?.Id, identity?.Digest)
                { Affected = affected, Canary = frozen.Canary, Build = SIL.Motif.Worker.Jobs.TrialBuildIdentity.MadeBy(latestJob.ResultJson) });
        }
        if (job is not null && !JobStateMachine.IsTerminal(status))
            return CommandOutcome<TrialReviewResult>.Success(new PendingTrialResult(request.ProposalId, job.JobId,
                status.ToString(), null, []));
        var reportId = request.ReportId ?? LatestReport(request.ProjectKey, request.ProposalId, job!.JobId)?.Id;
        if (reportId is null)
        {
            return CommandOutcome<TrialReviewResult>.Success(new TrialJobResult(
                request.ProposalId, job!.JobId, status, null, null));
        }
        var repository = new ReviewReportRepository(_database);
        var stored = repository.ReadManifest(new ReviewReportId(reportId));
        if (stored is null || stored.Summary.Pins.ProjectKey != request.ProjectKey ||
            stored.Summary.Pins.ProposalId != request.ProposalId)
            return ReportNotFound(request.ProposalId);
        var report = stored.Summary with
        {
            Detail = request.EffectiveDetail,
            Freshness = Freshness(stored.Summary.Pins, request.JobId is null && request.ReportId is null ? job : null),
        };
        if (includeRegressions && request.EffectiveDetail == DetailLevel.Summary)
            report = TrialRegressionReader.Attach(repository, report, request.ProposalId,
                () => RegressionContext.Load(_database, request.ProjectKey, request.ProposalId));
        if (request.EffectiveDetail == DetailLevel.Failures)
        {
            try { report = report with { Sections = FailureSections(repository, report, request.Section, request.Set, request.Limit) }; }
            catch (ReviewDetailUnavailableException) { }
            catch (ArgumentException exception) { return Invalid(exception.Message); }
        }
        if (request.EffectiveDetail == DetailLevel.Full)
        {
            try
            {
                if (request.Word is not null || request.Case is not null)
                {
                    var lookupWord = request.Word;
                    if (!string.IsNullOrWhiteSpace(lookupWord))
                    {
                        var resolved = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWord(_database, _database.Project, lookupWord);
                        if (!resolved.Succeeded) return CommandOutcome<TrialReviewResult>.Refused(resolved.Refusal!);
                        lookupWord = resolved.Value;
                    }
                    var cases = repository.FindCases(request.ProjectKey, new ReviewReportId(reportId), lookupWord, request.Case);
                    if (cases.Count == 0) return Refused(RefusalCodes.DifferenceInvalidWord, FailureReason.InvalidArgument, "No matching case was found.");
                    if (cases.Count != 1) return Invalid("The word matches multiple cases: " + string.Join(", ", cases));
                    if (request.Section is "readings" or "expectations" or "sources" or "memberships")
                    {
                        var child = repository.ReadChildren(new ReviewChildPageRequest(request.ProjectKey,
                            new ReviewReportId(reportId), request.Section, cases[0], Cursor: request.Cursor, Limit: request.Limit ?? 50)
                        { Side = request.Side });
                        report = report with { Page = child };
                    }
                    else
                    {
                        var word = repository.ReadWord(request.ProjectKey, new ReviewReportId(reportId), cases[0], request.Limit ?? 50);
                        if (request.Side is not null)
                            word = word with { Readings = repository.ReadChildren(new ReviewChildPageRequest(request.ProjectKey,
                                new ReviewReportId(reportId), "readings", cases[0], Limit: request.Limit ?? 50) { Side = request.Side }) };
                        word = word with { TraceRequest = null };
                        report = report with { Word = word };
                    }
                }
                else
                {
                    var page = repository.ReadPage(new ReviewPageRequest(request.ProjectKey, new ReviewReportId(reportId),
                        request.Section ?? "wordforms", request.Set, request.Outcome, request.Flag, request.Filter,
                        request.Cursor, request.Limit ?? 50));
                    report = report with { Page = page };
                }
            }
            catch (ReviewDetailUnavailableException exception)
            {
                var facts = new Dictionary<string, string> { ["reason"] = exception.Reason };
                if (exception.SummaryUri is not null) facts["summaryUri"] = exception.SummaryUri;
                return CommandOutcome<TrialReviewResult>.Refused(new Refusal(RefusalCodes.ReviewDetailUnavailable,
                    FailureReason.Refused, (exception.Explanation ?? "Report detail is no longer retained.") +
                    " Rerun the Trial to get it back.", facts));
            }
            catch (ReviewCursorInvalidException) { return Refused(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, "The continuation does not match this report selection."); }
            catch (ArgumentException exception) { return Invalid(exception.Message); }
        }
        var links = new List<ReadTarget> { Resource(request.ProjectKey, reportId, "summary", null) };
        if (report.Word is { } selectedWord)
            links.Add(Resource(request.ProjectKey, reportId, "case", "cases/" + Uri.EscapeDataString(selectedWord.Row.CaseKey)));
        if (report.Page is { } selectedPage && request.Word is null && request.Case is null && request.Set is null && request.Outcome is null && request.Flag is null && request.Filter is null)
            links.Add(Resource(request.ProjectKey, reportId, "section", "sections/" + Uri.EscapeDataString(selectedPage.Section) +
                "?limit=" + (request.Limit ?? 50) + (request.Cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(request.Cursor))));
        report = report with { Links = links, Gate = report.Gate ?? new TrialGate(TrialGateState.Unmeasured,
            "The saved report has no compact named gate evidence. Use refresh-report to rebuild from exact retained evidence, or rerun the Trial.",
            0, [], [], []) };
        var workingSet = listings is not null
            ? Trials.NewerWorkingSetJob(listings, request.ProposalId, report.Pins.TrialJobId)
            : Trials.NewerWorkingSetJob(_database, request.ProjectKey, request.ProposalId, report.Pins.TrialJobId);
        return CommandOutcome<TrialReviewResult>.Success(new AvailableTrialResult(report)
            { Gate = report.Gate, LatestWorkingSetTrial = workingSet?.JobId });
    }

    private AppliedTrialResult NamingKeptReport(ReviewReadRequest request, AppliedTrialResult applied)
    {
        var job = SelectJob(request.ProjectKey, request.ProposalId, null);
        return job is null || LatestReport(request.ProjectKey, request.ProposalId, job.JobId) is null ? applied
            : applied with { Note = applied.Note + " Its last Trial report can still be read by naming job " +
                job.JobId + " (--job)." };
    }

    private static ReadTarget Resource(string project, string report, string name, string? suffix) => new(TargetKind.Resource,
        name, $"motif://projects/{Uri.EscapeDataString(project)}/trial-reports/{Uri.EscapeDataString(report)}" +
        (suffix is null ? "" : "/" + suffix), null, null);

    /// <summary>Where <see cref="ProduceAsync"/> records its time, when a caller states it.</summary>
    internal SIL.Motif.Worker.Jobs.TrialPhaseLog? Phases { get; init; }

    /// <summary>The caller's own loads of the project, used by <see cref="ProduceAsync"/> in place of new ones.</summary>
    internal SharedProjectReads? Reads { get; init; }

    /// <summary>Produces a report explicitly from the selected retained Trial.</summary>
    public async Task<CommandOutcome<TrialReviewResult>> ProduceAsync(ReviewProduceRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Validate() is { } problem) return Invalid(problem);
        var jobId = request.JobId;
        if (request.ReportId is not null)
        {
            var old = new ReviewReportRepository(_database).ReadPins(new ReviewReportId(request.ReportId));
            if (old is null || old.ProjectKey != request.ProjectKey || old.ProposalId != request.ProposalId)
                return ReportNotFound(request.ProposalId);
            jobId = old.TrialJobId;
        }
        if (jobId is null && ProposalAppliedRecord.ReadTrial(_database, request.ProposalId) is { } done)
            return CommandOutcome<TrialReviewResult>.Refused(ProposalAppliedRecord.NoTrialRows(_database, done));
        var job = SelectJob(request.ProjectKey, request.ProposalId, jobId);
        if (job is null)
            return ProposalAppliedRecord.ReadTrial(_database, request.ProposalId) is { } applied
                ? CommandOutcome<TrialReviewResult>.Refused(ProposalAppliedRecord.NoTrialRows(_database, applied))
                : CommandOutcome<TrialReviewResult>.Success(NoTrial(request.ProposalId));
        if (!JobStateMachine.IsTerminal(job.Status))
            return CommandOutcome<TrialReviewResult>.Success(new PendingTrialResult(request.ProposalId, job.JobId, job.Status.ToString(), null, []));
        var declares = request.ExpectedLosses is { Count: > 0 } || request.ExpectedGoldDoubled is { Count: > 0 } ||
            request.ExpectedCapped is { Count: > 0 } || request.ExpectedOpen is { Count: > 0 } ||
            request.ExpectedWork is not null || request.ExpectedLostReadings is { Count: > 0 } ||
            request.ExpectedSplitListed is not null;
        if (declares && string.IsNullOrWhiteSpace(request.DeclaredBy)) return Invalid("A declaration needs the identity that makes it.");
        if (declares && TrialSampleKind.IsWorkingSet(job.Sample))
            return Refused(RefusalCodes.ApplyTrialGate, FailureReason.Refused,
                "The Trial " + job.JobId + " is a working-set Trial that measured only a chosen word list, so what is declared on it " +
                "could not authorize Apply. Name the full-sample Trial with --job <id>.");
        var (expectedLosses, expectedGoldDoubled, expectedCapped, expectedOpen) =
            (request.ExpectedLosses, request.ExpectedGoldDoubled, request.ExpectedCapped, request.ExpectedOpen);
        var expectedLostReadings = request.ExpectedLostReadings;
        if (declares)
        {
            var scriptIndex = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ReadIndex(_database, _database.Project);
            if (!scriptIndex.Succeeded) return CommandOutcome<TrialReviewResult>.Refused(scriptIndex.Refusal!);
            var index = scriptIndex.Value!;
            if (!index.IsEmpty)
            {
                var rLoss = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, expectedLosses);
                if (!rLoss.Succeeded) return CommandOutcome<TrialReviewResult>.Refused(rLoss.Refusal!);
                var rGold = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, expectedGoldDoubled);
                if (!rGold.Succeeded) return CommandOutcome<TrialReviewResult>.Refused(rGold.Refusal!);
                var rCapped = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, expectedCapped);
                if (!rCapped.Succeeded) return CommandOutcome<TrialReviewResult>.Refused(rCapped.Refusal!);
                var rOpen = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, expectedOpen);
                if (!rOpen.Succeeded) return CommandOutcome<TrialReviewResult>.Refused(rOpen.Refusal!);
                (expectedLosses, expectedGoldDoubled, expectedCapped, expectedOpen) =
                    (rLoss.Value, rGold.Value, rCapped.Value, rOpen.Value);
                var rLost = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveLostReadingLines(index, expectedLostReadings);
                if (!rLost.Succeeded) return CommandOutcome<TrialReviewResult>.Refused(rLost.Refusal!);
                expectedLostReadings = rLost.Value;
            }
        }
        if (request.ExpectedDeclaredSets is { } expectedText)
        {
            var expectedSets = DeclaredWordSets.NormalizeDigest(expectedText);
            if (expectedSets is null)
                return Invalid("expect-declared-sets takes a SHA-256 digest: 64 hex digits, with or without the sha256: prefix.");
            var (gated, unreadable) = TrialCoverage.FrozenDeclaredSets(_database,
                new JobRepository(_database).Get(job.JobId) ?? throw new KeyNotFoundException("Job '" + job.JobId + "' was not found."));
            if (unreadable is not null)
                return Refused(RefusalCodes.TrialDeclaredSetsMismatch, FailureReason.Refused,
                    "The Trial " + job.JobId + "'s frozen declared word sets cannot be read (" + unreadable + "), so they cannot be checked.");
            if (gated?.Digest != expectedSets)
                return Refused(RefusalCodes.TrialDeclaredSetsMismatch, FailureReason.Refused,
                    "The Trial " + job.JobId + " gated " + (gated is null ? "no declared word sets" : "declared sets " + gated.Summary()) +
                    ", not " + expectedSets + ". Regenerate the lane's word sets or run a Trial on them.");
        }
        // A declaration on another build's Trial could authorize nothing.
        if (declares && TrialBuildCheck.RefuseJob(_database, _database.Project.FullFwDataPath, request.ProposalId, job.JobId, parserPath) is { } differs)
            return CommandOutcome<TrialReviewResult>.Refused(differs);
        try
        {
            var id = await new TrialReviewPublisher(_database) { Phases = Phases, Reads = Reads }.PublishAsync(new ReviewPublishRequest(job.JobId, expectedLosses,
                expectedGoldDoubled, expectedCapped, request.DeclaredBy, expectedOpen, request.ExpectedWork,
                expectedLostReadings, request.ExpectedSplitListed), ct).ConfigureAwait(false);
            return Read(new ReviewReadRequest(request.ProjectKey, request.ProposalId, ReportId: id.Value));
        }
        catch (ReviewReportMovedException exception)
        { return Refused(RefusalCodes.ProjectBusy, FailureReason.Busy, exception.Message); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        { return Refused(RefusalCodes.DifferenceNoBefore, FailureReason.Refused,
            "Exact retained evidence is unavailable; rerun the Trial. " + exception.Message); }
        catch (SIL.Motif.Worker.Runtime.Review.TrialGoldDoubledWaiversUnreadableException exception)
        { return Refused(RefusalCodes.TrialGoldDoubledWaiversUnreadable, FailureReason.InvalidArgument, exception.Message); }
        catch (InvalidDataException exception)
        { return Refused(RefusalCodes.DifferenceUnreadable, FailureReason.StoreInconsistent, exception.Message); }
        // An ordinary Trial state, such as one that captured no review inputs.
        catch (InvalidOperationException exception)
            when (exception is not (SIL.Motif.Host.LcmUtils.WritingSystemLibraryException or ObjectDisposedException))
        { return Refused(RefusalCodes.DifferenceNoBefore, FailureReason.Refused, exception.Message); }
    }

    /// <summary>Reads one indexed page within the exact saved report.</summary>
    public CommandOutcome<TrialReviewResult> Page(ReviewPageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Validate() is { } problem) return Invalid(problem);
        var pins = new ReviewReportRepository(_database).ReadPins(request.ReportId);
        if (pins is null || pins.ProjectKey != request.ProjectKey)
            return Refused(RefusalCodes.DifferenceNoTrial, FailureReason.NotFound, "The report was not found.");
        return Read(new ReviewReadRequest(request.ProjectKey, pins.ProposalId, ReportId: request.ReportId.Value,
            Detail: DetailLevel.Full, Section: request.Section, Set: request.Set, Outcome: request.Outcome,
            Flag: request.Flag, Filter: request.Filter, Cursor: request.Cursor, Limit: request.Limit));
    }

    private static IReadOnlyList<SectionView> FailureSections(ReviewReportRepository repository, ReportView report, string? selected, string? set, int? limit)
    {
        var groups = new (string Section, string Label, string Cause, string Outcome)[]
        {
            ("wordforms", "Wordforms and analyses", "no-parse", "new-no-parse"),
            ("wordforms", "Wordforms and analyses", "approved-reading-lost", "approved-reading-lost"),
            ("controls", "Reference and regression controls", "reference-reading-lost", "reference-reading-lost"),
            ("negative-controls", "Negative controls", "negative-now-parsing", "negative-now-parsing"),
            ("incomplete", "Incomplete", "incomplete/work-limit", "incomplete/work-limit"),
            ("incomplete", "Incomplete", "incomplete/compound-depth", "incomplete/compound-depth"),
            ("incomplete", "Incomplete", "incomplete/time-limit", "incomplete/time-limit"),
            ("incomplete", "Incomplete", "incomplete/not-measured", "incomplete/not-measured"),
            ("incomplete", "Incomplete", "incomplete/invalid-evidence", "incomplete/invalid-evidence"),
        };
        var sections = new List<SectionView>();
        var remaining = limit ?? 30;
        foreach (var section in groups.Where(group => selected is null || group.Section == selected).GroupBy(group => (group.Section, group.Label)))
        {
            var causes = new List<CauseGroup>();
            long? total = null;
            var unit = "words";
            foreach (var group in section)
            {
                var page = repository.ReadPage(new ReviewPageRequest(report.Pins.ProjectKey, new ReviewReportId(report.ReportId),
                    group.Section, Set: set, Outcome: group.Outcome, Limit: Math.Max(1, Math.Min(5, remaining))));
                (total, unit) = (page.TotalInSection, page.Unit);
                var count = page.TotalMatching;
                if (count == 0) continue;
                var samples = repository.ReadFailureSamples(new ReviewPageRequest(report.Pins.ProjectKey,
                    new ReviewReportId(report.ReportId), group.Section, Set: set, Outcome: group.Outcome), Math.Min(5, remaining));
                remaining -= samples.Count;
                var target = new ReadTarget(TargetKind.Tool, group.Cause, null, "motif_proposal_trial",
                    new ReadArguments(ProposalId: report.Pins.ProposalId, ReportId: report.ReportId));
                causes.Add(new CauseGroup(group.Cause, count, page.Unit, samples,
                    count is null ? null : Math.Max(0, count.Value - samples.Count), target));
            }
            if (causes.Count > 0 || selected is not null)
                sections.Add(new SectionView(section.Key.Section, section.Key.Label, "Stored Trial evidence", report.Pins.EvidenceManifestDigest,
                    new SectionCounts(unit, total, null, null), causes, [], []));
        }
        foreach (var section in new[] { "warnings", "parsimony" }.Where(section => selected is null || section == selected))
        {
            IReadOnlyList<(string Group, long Count)> eventGroups;
            try { eventGroups = repository.ReadFailureEventGroups(report.Pins.ProjectKey, new ReviewReportId(report.ReportId), section); }
            catch (ReviewDetailUnavailableException) { continue; }
            var causes = new List<CauseGroup>();
            foreach (var (group, count) in eventGroups)
            {
                var outcome = (section == "warnings" ? "warning/" : "parsimony/") + group;
                var request = new ReviewPageRequest(report.Pins.ProjectKey, new ReviewReportId(report.ReportId), section,
                    Outcome: outcome, Flag: ReviewFlagId.NewWarningsOrParsimony, Limit: Math.Max(1, Math.Min(5, remaining)));
                var page = repository.ReadPage(request);
                var samples = remaining == 0 ? [] : page.Items.Take(remaining).ToArray();
                remaining -= samples.Length;
                var target = new ReadTarget(TargetKind.Tool, outcome, null, "motif_proposal_trial",
                    new ReadArguments(ProposalId: report.Pins.ProposalId, ReportId: report.ReportId));
                causes.Add(new CauseGroup(outcome, count, page.Unit, samples, count - samples.Length, target));
            }
            if (causes.Count > 0 || selected is not null)
                sections.Add(new SectionView(section, section == "warnings" ? "Warnings" : "Parsimony", "Stored Trial evidence",
                    report.Pins.EvidenceManifestDigest, new SectionCounts(section == "warnings" ? "diagnostics" : "findings",
                        eventGroups.Sum(group => group.Count), null, null), causes, [], []));
        }
        foreach (var (id, label) in new[]
        {
            ("sampled-tokens", "Sampled example sentences"), ("paradigm-cells", "Verb paradigm cells")
        }.Where(item => selected == item.Item1))
        {
            var outcomes = id == "sampled-tokens" ? new[] { "new-no-parse", "approved-reading-lost", "incomplete" } :
                new[] { "lost", "uncovered", "unknown" };
            var causes = new List<CauseGroup>();
            long? total = null;
            foreach (var outcome in outcomes)
            {
                var request = new ReviewPageRequest(report.Pins.ProjectKey,
                    new ReviewReportId(report.ReportId), id, Set: set, Outcome: outcome, Limit: Math.Max(1, Math.Min(5, remaining)));
                var page = repository.ReadPage(request);
                total = page.TotalInSection;
                var link = new ReadTarget(TargetKind.Tool, outcome, null, "motif_proposal_trial",
                    new ReadArguments(ProposalId: report.Pins.ProposalId, ReportId: report.ReportId));
                if (id == "sampled-tokens")
                {
                    var forms = repository.ReadSampledFailureForms(request, Math.Min(5, remaining));
                    if (forms.Forms == 0) continue;
                    remaining -= forms.Samples.Count;
                    causes.Add(new CauseGroup(outcome, forms.Forms, "words", forms.Samples,
                        forms.Forms - forms.Samples.Count, link) { SamplePositionsTotal = forms.Positions });
                }
                else
                {
                    if (page.TotalMatching == 0) continue;
                    var samples = page.Items.Take(remaining).ToArray();
                    remaining -= samples.Length;
                    causes.Add(new CauseGroup(outcome, page.TotalMatching, page.Unit, samples,
                        page.TotalMatching is null ? null : page.TotalMatching - samples.Length, link));
                }
            }
            sections.Add(new SectionView(id, label, "Stored Trial evidence", report.Pins.EvidenceManifestDigest,
                new SectionCounts(id == "sampled-tokens" ? "positions" : "cells", total, null, null), causes,
                report.Limitations.Where(item => item.SectionIds.Contains(id)).ToArray(),
                [new ReadTarget(TargetKind.Tool, label, null, "motif_proposal_trial",
                    new ReadArguments(ProposalId: report.Pins.ProposalId, ReportId: report.ReportId))]));
        }
        foreach (var (id, label) in new[] { ("effects", "Changes to the project"), ("evidence", "What was measured") }
            .Where(item => selected == item.Item1))
        {
            var target = new ReadTarget(TargetKind.Tool, label, null, "motif_proposal_trial",
                new ReadArguments(ProposalId: report.Pins.ProposalId, ReportId: report.ReportId));
            var limitations = report.Limitations.Where(item => item.SectionIds.Contains(id)).ToList();
            try
            {
                var page = repository.ReadPage(new ReviewPageRequest(report.Pins.ProjectKey,
                    new ReviewReportId(report.ReportId), id, Set: set, Limit: Math.Max(1, Math.Min(5, remaining))));
                var samples = page.Items.Take(remaining).ToArray();
                remaining -= samples.Length;
                var groupsForSection = page.TotalMatching == 0 ? Array.Empty<CauseGroup>() :
                    [new CauseGroup(id, page.TotalMatching, page.Unit, samples,
                        page.TotalMatching is null ? null : page.TotalMatching - samples.Length, target)];
                sections.Add(new SectionView(id, label, "Stored Trial evidence", report.Pins.EvidenceManifestDigest,
                    new SectionCounts(page.Unit, page.TotalInSection, page.TotalMatching, null), groupsForSection, limitations, [target]));
            }
            catch (ReviewDetailUnavailableException)
            {
                limitations.Add(new Limitation("section-unavailable", [id], "This section was not retained.", []));
                sections.Add(new SectionView(id, label, "Stored Trial evidence", report.Pins.EvidenceManifestDigest,
                    new SectionCounts("rows", null, null, null), [], limitations, []));
            }
        }
        return sections;
    }

    private TrialJobListing? SelectJob(string project, string proposal, string? id) =>
        Trials.SelectJob(_database, project, proposal, id);

    private (string Id, string Digest)? LatestReport(string project, string proposal, string job)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ReportId, ManifestDigest FROM ReviewReports
            WHERE ProjectKey=$project AND ProposalId=$proposal AND TrialJobId=$job
            ORDER BY {ReviewReportRepository.JudgedAtSql()} DESC, ReportId DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$project", project);
        command.Parameters.AddWithValue("$proposal", proposal);
        command.Parameters.AddWithValue("$job", job);
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetString(0), row.GetString(1)) : null;
    }

    internal Freshness EvidenceFreshness(JobRecord job, string proposal, TrialJobListing? newest = null,
        Func<string, string?>? currentIntent = null, Func<BaselineToken?>? currentBaseline = null,
        Func<string, AssessmentRecord>? readBefore = null,
        (TrialJobInput Input, Contract.Model.Proposal Proposal, string IntentDigest)? parsed = null)
    {
        TrialJobInput? tried = parsed?.Input;
        TrialJobInput Tried() => tried ??= TrialJobInput.Parse(job.InputJson);
        if (LatestReport(job.ProjectKey, proposal, job.JobId) is { } identity)
        {
            var saved = new ReviewReportRepository(_database).ReadPins(new ReviewReportId(identity.Id));
            if (saved is not null) return Freshness(saved, newest, currentIntent, currentBaseline, Tried, job.ResultJson);
        }
        var pins = TrialJobPins.ReadPins(job, Tried(),
            new AssessmentRepository(_database), readBefore,
            parsed is { } given ? (given.Proposal.ProposalId.Value, given.IntentDigest) : null);
        return pins is null ? new Freshness(FreshnessRelation.Unknown, ["freshness-unavailable"])
            : Freshness(pins, newest, currentIntent, currentBaseline, Tried, job.ResultJson);
    }

    // A read answers over an unreadable settings file; Apply reads the file itself and fails on it.
    private static bool RefusedWhenReading(string fwDataPath)
    {
        try { return ListedStemGuesses.RefusedFor(fwDataPath); }
        catch (ProjectConfigurationException) { return false; }
    }

    private Freshness Freshness(ReportPins pins, TrialJobListing? newest = null,
        Func<string, string?>? currentIntent = null, Func<BaselineToken?>? currentBaseline = null,
        Func<TrialJobInput?>? triedInput = null, string? trialResultJson = null)
    {
        var reasons = new List<string>();
        try
        {
            // A gating Trial is displaced only by a newer gating Trial of its own Proposal.
            var pinned = SelectJob(pins.ProjectKey, pins.ProposalId, pins.TrialJobId);
            // A pin naming no Trial of this Proposal in this project is stale, not classified.
            if (pinned is null) reasons.Add("newer-trial");
            newest = pinned is not null && !TrialSampleKind.IsWorkingSet(pinned.Sample)
                ? Trials.SelectGateJob(_database, pins.ProjectKey, pins.ProposalId) ?? newest
                : newest ?? SelectJob(pins.ProjectKey, pins.ProposalId, null);
        }
        catch (Exception exception) when (Trials.IsUnreadableStoredProposal(exception) || exception is ArgumentException) { }
        var unknown = newest is null || newest.Status != JobStatus.Completed;
        if (newest is not null && newest.JobId != pins.TrialJobId) reasons.Add("newer-trial");
        currentIntent ??= CurrentIntentDigest;
        var current = currentIntent(pins.ProposalId);
        if (current is null) unknown = true;
        else if (current != pins.IntentDigest) reasons.Add("proposal-changed");
        foreach (var prerequisite in pins.Prerequisites)
        {
            current = currentIntent(prerequisite.ProposalId);
            if (current is null) reasons.Add("prerequisite-unavailable");
            else if (current != prerequisite.IntentDigest) reasons.Add("prerequisite-changed");
        }
        var baseline = currentBaseline is null
            ? new BaselineRepository(_database).GetCurrentEvidence(pins.ProjectKey)?.Baseline.Token
            : currentBaseline();
        if (baseline is null) unknown = true;
        else if (!baseline.HasSameSemanticIdentity(pins.BaselineToken)) reasons.Add("baseline-changed");
        var (parser, detail) = _parser.Value;
        var effectiveParser = parser is null ? null
            : EffectiveParserKey.FromDigest(parser, RefusedWhenReading(_database.Project.FullFwDataPath));
        if (effectiveParser is not null)
        {
            var checkpoints = pins.Checkpoints.Select(pin => (pin.Side == Side.After, pin.ParserDigest)).ToArray();
            var needsResult = effectiveParser.RefusesListedStemGuesses && checkpoints.Any(pin =>
                pin.Item1 && !string.IsNullOrWhiteSpace(pin.ParserDigest) &&
                !string.Equals(pin.ParserDigest, effectiveParser.Value, StringComparison.Ordinal));
            var resultJson = trialResultJson ?? (needsResult
                ? new JobRepository(_database).GetWithoutDryRun(pins.TrialJobId)?.ResultJson : null);
            var parserFreshness = effectiveParser.CompareTrialCheckpoints(checkpoints, resultJson);
            if (parserFreshness.Kind is ParserFreshnessKind.SettingOnlyChanged or ParserFreshnessKind.ParserChanged)
            {
                reasons.Add(parserFreshness.Code!);
                if (parserFreshness.Kind == ParserFreshnessKind.SettingOnlyChanged)
                    detail = parserFreshness.Reason + ".";
            }
        }
        // A parser that cannot be launched is its own reason, with the paths probed and the fix, not a bare unknown.
        var parserUnavailable = parser is null;
        static bool NoBeforeRun(CheckpointPin pin) =>
            pin is { Side: Side.Before, AssessmentIds.Count: 0 } && string.IsNullOrWhiteSpace(pin.ParserDigest);
        if (parserUnavailable ||
            pins.Checkpoints.Any(pin => string.IsNullOrWhiteSpace(pin.ParserDigest) && !NoBeforeRun(pin)) ||
            !pins.Checkpoints.Any(pin => pin.Side == Side.Before) || !pins.Checkpoints.Any(pin => pin.Side == Side.After))
            unknown = true;
        // Only a Trial that worked out an empty Affected Set may lack a before run to name a parser.
        if (!unknown && reasons.Count == 0 && pins.Checkpoints.Any(NoBeforeRun))
        {
            var input = triedInput?.Invoke() ?? (new JobRepository(_database).GetWithoutDryRun(pins.TrialJobId) is { } row
                ? TrialJobInput.Parse(row.InputJson) : null);
            unknown = !TrialBaselines.WorkedOutEmpty(input?.Affected);
        }
        if (parserUnavailable) reasons.Add("parser-unavailable");
        if (reasons.Count != 0 && !(parserUnavailable && reasons.All(reason => reason == "parser-unavailable")))
        {
            // A refreshed gate can read green here, and Apply would still refuse it.
            if (reasons.Contains("baseline-changed"))
                detail = string.Join(" ", new[] { detail,
                    "Apply refuses this report with baseline-changed whatever its gate says; run a fresh Trial." }
                    .Where(line => line is not null));
            return new Freshness(FreshnessRelation.Historical, reasons.Distinct().ToArray()) { Detail = detail };
        }
        if (!unknown) return new Freshness(FreshnessRelation.Current, []);
        return new Freshness(FreshnessRelation.Unknown, parserUnavailable ? ["parser-unavailable"] : ["freshness-unavailable"])
            { Detail = detail };
    }

    private string? CurrentIntentDigest(string proposalId)
    {
        if (!CanonicalId.TryParse(proposalId, out var id)) return null;
        try
        {
            var record = new ProposalRepository(_database).Get(id);
            return Trials.ReadCurrentIntentDigest(record);
        }
        catch (Exception exception) when (Trials.IsUnreadableStoredProposal(exception) ||
            exception is ArgumentException or KeyNotFoundException)
        {
            return null;
        }
    }

    internal static CommandOutcome<TrialReviewResult> BoundLatest(TrialReviewResult result) =>
        JsonSerializer.SerializeToUtf8Bytes(new { ok = true, result }, ReviewJson.Options).Length <= ReviewReadRequest.LatestMaximumUtf8Bytes
            ? CommandOutcome<TrialReviewResult>.Success(result)
            : Refused(RefusalCodes.TrialLatestTooLarge, FailureReason.Refused,
                "The latest Trial identity exceeds 2 KiB. Use the stored report read for this Proposal.");

    private static CommandOutcome<TrialReviewResult> Invalid(string message) =>
        Refused(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, message);
    private CommandOutcome<TrialReviewResult> ReportNotFound(string proposal) =>
        ProposalAppliedRecord.ReadTrial(_database, proposal) is { } applied
            ? CommandOutcome<TrialReviewResult>.Refused(ProposalAppliedRecord.NoTrialRows(_database, applied))
            : Refused(RefusalCodes.DifferenceNoTrial, FailureReason.NotFound, "The report was not found for this Proposal.");

    private static NoTrialResult NoTrial(string proposal) => new(proposal,
        [new ReadTarget(TargetKind.Tool, "Start a Trial", null, "motif_trial", new ReadArguments(Proposal: proposal))]);
    private static CommandOutcome<TrialReviewResult> Refused(string code, FailureReason reason, string message) =>
        CommandOutcome<TrialReviewResult>.Refused(new Refusal(code, reason, message));
}
