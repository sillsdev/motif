using SIL.Motif.Host.PanGloss;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Projection;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Reads the most recent stored Trial evidence for a Proposal.</summary>
public static class Trials
{
    /// <summary>
    /// Reads the newest Trial job for <paramref name="proposalId"/> across all job states, or null if none is recorded.
    /// </summary>
    public static TrialRecord? LatestFor(MotifDatabase database, ProjectLocator project, string proposalId,
        string? parserPath = null) =>
        ReadLatest(database, project, proposalId, includeWordResults: false, parserPath);

    /// <summary>
    /// Reads the newest gating Trial, skipping working-set Trials, for the
    /// summaries that stand in for a gate; null when only working-set Trials exist.
    /// </summary>
    public static TrialRecord? LatestStratifiedFor(MotifDatabase database, ProjectLocator project, string proposalId,
        string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        var id = CanonicalId.Parse(proposalId);
        var context = CreateReadContext(database, project, parserPath);
        return ReadStratified(context, id)?.Record;
    }

    /// <summary><see cref="LatestStratifiedFor"/> with the Dry Run its record was built from, parsed once.</summary>
    internal static TrialRead? LatestStratifiedReadFor(MotifDatabase database, ProjectLocator project, string proposalId,
        string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        return ReadStratified(CreateReadContext(database, project, parserPath), CanonicalId.Parse(proposalId));
    }

    private static TrialRead? ReadStratified(TrialReadContext context, CanonicalId id)
    {
        var selected = IdentifyJobs(context.Jobs, id.Value, requireIdentity: true)
            .FirstOrDefault(item => !TrialSampleKind.IsWorkingSet(item.Listing.Sample));
        return selected is null ? null : ReadSelected(selected, context, includeWordResults: false);
    }

    /// <summary>
    /// The gating Trial's record (or the specific <paramref name="jobId"/> that admitted Apply), or the newest Trial's
    /// when only word-list Trials exist, reading no Dry Run and no Assessment words: enough for its standing.
    /// </summary>
    internal static TrialRecord? GateStandingFor(MotifDatabase database, ProjectLocator project, CanonicalId id,
        string? jobId = null)
    {
        var context = CreateReadContext(database, project, standingOnly: true);
        var trials = IdentifyJobs(context.Jobs, id.Value, requireIdentity: true).ToArray();
        var selected = jobId is not null
            ? trials.FirstOrDefault(item => item.Listing.JobId == jobId)
            : trials.FirstOrDefault(item => !TrialSampleKind.IsWorkingSet(item.Listing.Sample)) ?? trials.FirstOrDefault();
        return selected is null ? null : ReadSelected(selected, context, includeWordResults: false, includeDryRun: false)?.Record;
    }

    /// <summary>Reads the latest Trial for a Proposal, returning a successful null when none exists.</summary>
    public static CommandOutcome<TrialRecord?> Read(ReadTrialRequest request, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ProjectStoreCommand.ReadExisting(request.ProjectPath, CommandOutcome<TrialRecord?>.Success(null),
            (database, project) =>
            CommandOutcome<TrialRecord?>.Success(ReadLatest(database, project, request.ProposalId,
                request.IncludeWordResults, parserPath)));
    }

    /// <summary>
    /// Reads every Proposal's chosen Trial in one pass over the project's Trial jobs, keyed by Proposal id. A
    /// Proposal with no readable Trial is absent; <see cref="TrialStanding.Of"/> reads that as not tried.
    /// </summary>
    /// <param name="database">The project's store.</param>
    /// <param name="project">The project.</param>
    /// <param name="parserPath">The parser whose bytes decide freshness.</param>
    public static IReadOnlyDictionary<string, TrialRecord> LatestForAll(MotifDatabase database,
        ProjectLocator project, string? parserPath = null) =>
        LatestForAll(database, project, parserPath, null, null, includeDryRun: true);

    /// <summary>
    /// <see cref="LatestForAll(MotifDatabase, ProjectLocator, string?)"/> for the Proposals <paramref name="wanted"/> names,
    /// reading Assessments through <paramref name="shared"/> so a Baseline the caller also reads is loaded once.
    /// </summary>
    internal static IReadOnlyDictionary<string, TrialRecord> LatestForAll(MotifDatabase database,
        ProjectLocator project, string? parserPath, Func<string, bool>? wanted, SharedAssessmentReads? shared,
        bool includeDryRun = false)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        return ReadLatestForAll(CreateReadContext(database, project, parserPath, shared), wanted, includeDryRun)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Record, StringComparer.Ordinal);
    }

    /// <summary>
    /// The chosen Trial of each wanted Proposal without any Assessment words: a record then gives its standing, words
    /// and scope, and <see cref="WithWork"/> adds the measured work. <paramref name="known"/> names the digest and
    /// label of each Proposal the caller has read, so none of those is read again.
    /// </summary>
    internal static IReadOnlyDictionary<string, TrialRead> LatestStandingsFor(MotifDatabase database,
        ProjectLocator project, string? parserPath, Func<string, bool> wanted,
        IReadOnlyDictionary<string, (string? IntentDigest, string? Label)> known) =>
        ReadLatestForAll(CreateReadContext(database, project, parserPath, standingOnly: true, known: known), wanted,
            includeDryRun: false);

    /// <summary>
    /// A record from <see cref="LatestStandingsFor"/> with its measured work, or null when its Assessment words cannot
    /// be read.
    /// </summary>
    internal static TrialRecord? WithWork(MotifDatabase database, TrialRead standing, SharedAssessmentReads shared)
    {
        if (standing.Record.Freshness == TrialFreshness.ContentUnreadable) return standing.Record;
        try
        {
            var assessments = new AssessmentRepository(database);
            var rootAssessmentId = standing.Record.AssessmentIds.GetValueOrDefault(AssessmentKinds.Coverage);
            if (rootAssessmentId is null) return standing.Record;
            var after = assessments.GetForTrialBefore(rootAssessmentId);
            var before = MergeBefore(database, after, standing.BaselineAssessmentIds, id =>
            {
                try { return shared.GetForWork(id); }
                catch (KeyNotFoundException) { throw new AssessmentExpiredException(id); }
            }, id =>
            {
                try { return shared.GetHeader(id); }
                catch (KeyNotFoundException) { return null; }
            });
            return standing.Record with { Work = TrialWorkComparison.Compare(before, after, before is not null) };
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or KeyNotFoundException)
        {
            return null;
        }
    }

    internal static AssessmentRecord? MergeBefore(MotifDatabase database, AssessmentRecord after,
        IReadOnlyList<string>? baselineAssessmentIds, Func<string, AssessmentRecord> read,
        Func<string, AssessmentRecord?>? readHeader = null)
    {
        readHeader ??= new AssessmentRepository(database).GetHeader;
        return Assess.BeforeEvidenceMerge.Merge(
            (baselineAssessmentIds ?? [])
                // A header names the Kind without reading a word; a missing id is still passed to the read.
                .Where(id => readHeader(id) is not { } header ||
                    header.Kind == AssessmentKinds.Coverage)
                .Select(read)
                .Where(record => record.Assessor == after.Assessor &&
                    Assess.BeforeAssessmentReuse.MatchesBaseline(database, record, after))
                .ToArray(), after);
    }

    private static Dictionary<string, TrialRead> ReadLatestForAll(TrialReadContext context, Func<string, bool>? wanted,
        bool includeDryRun)
    {
        var latest = new Dictionary<string, TrialRead>(StringComparer.Ordinal);
        foreach (var group in IdentifyJobs(context.Jobs, proposalId: null, requireIdentity: true).GroupBy(candidate => candidate.ProposalId))
        {
            if (wanted is not null && !wanted(group.Key.Value)) continue;
            // A store that cannot give the content fails the read; content that cannot be parsed has no standing.
            context.LoadUnlessKnown(group.Key);
            try { _ = context.CurrentIntentDigest(group.Key); }
            catch (Exception exception) when (IsUnreadableStoredProposal(exception)) { continue; }
            if (ReadSelected(group.First(), context, includeWordResults: false, includeDryRun) is { } read)
                latest[read.Record.ProposalId] = read;
        }
        return latest;
    }

    /// <summary>Lists this Proposal's Trials newest first.</summary>
    public static IReadOnlyList<TrialRecord> ListFor(MotifDatabase database, ProjectLocator project,
        string proposalId, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        var id = CanonicalId.Parse(proposalId);
        var context = CreateReadContext(database, project, parserPath);
        var identified = IdentifyJobs(context.Jobs, id.Value, requireIdentity: true).ToArray();
        // Each Trial is read in full only as its record is built.
        return identified.Select(item => ReadFull(context.Database, item.Listing.JobId)).OfType<JobRecord>()
            .Select(job => ReadRecord(job, context, includeWordResults: false, identified[0].Listing))
            .Where(read => read is not null)
            .Select(read => read!.Record)
            .ToArray();
    }

    /// <summary>
    /// The dropped-grammar result of each completed Trial of this Proposal, keyed by every Assessment id the Trial
    /// recorded: a not-checked result when the Trial recorded none. Reads only the Trial jobs' stored results, so
    /// a Review refresh does not rebuild every Trial.
    /// </summary>
    internal static IReadOnlyDictionary<string, DroppedGrammar> DroppedGrammarByAssessment(MotifDatabase database,
        ProjectLocator project, CanonicalId proposalId) =>
        DroppedGrammarByAssessment(ReadJobs(database, ProjectWorkspaceKey.Compute(project), proposalId.Value));

    internal static IReadOnlyDictionary<string, DroppedGrammar> DroppedGrammarByAssessment(IEnumerable<JobRecord> jobs)
    {
        var byAssessment = new Dictionary<string, DroppedGrammar>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            if (job.Status != JobStatus.Completed) continue;
            TrialCompletion? completion;
            try { completion = ReadCompletion(job.ResultJson); }
            catch (Exception exception) when (exception is JsonException or InvalidDataException) { continue; }
            if (completion is null) continue;
            var dropped = WithTrialJobContext(
                completion.DroppedGrammar ?? DroppedGrammar.NotChecked("The Trial recorded no dropped-grammar check."),
                job.JobId);
            foreach (var assessmentId in completion.AssessmentIds) byAssessment.TryAdd(assessmentId, dropped);
        }
        return byAssessment;
    }

    /// <summary>What one completed Trial recorded: every Assessment, and the writing system of each.</summary>
    internal sealed record RecordedTrial(IReadOnlyList<string> AssessmentIds,
        IReadOnlyList<ReviewAfterPartition>? Partitions, string JobId = "")
    {
        /// <summary>Whether the Trial measured its words separately in more than one writing system.</summary>
        internal bool SeveralWritingSystems => Partitions is { Count: > 1 };
    }

    /// <summary>What each completed Trial of this Proposal recorded, newest first.</summary>
    internal static IReadOnlyList<RecordedTrial> RecordedTrials(MotifDatabase database, ProjectLocator project,
        CanonicalId proposalId) =>
        RecordedTrials(ReadJobs(database, ProjectWorkspaceKey.Compute(project), proposalId.Value));

    internal static IReadOnlyList<RecordedTrial> RecordedTrials(IEnumerable<JobRecord> jobs)
    {
        var trials = new List<RecordedTrial>();
        foreach (var job in jobs)
        {
            if (job.Status != JobStatus.Completed) continue;
            try
            {
                if (ReadCompletion(job.ResultJson) is { } completion)
                    trials.Add(new RecordedTrial(completion.AssessmentIds, completion.ReviewAfter, job.JobId));
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException) { }
        }
        return trials;
    }

    /// <summary>The completed Trial that recorded the Assessment, with the build that made it, or null when none is stored.</summary>
    internal static (string JobId, TrialBuild? Build)? TrialBehindAssessment(MotifDatabase database, ProjectLocator project,
        CanonicalId proposalId, string assessmentId) =>
        TrialBehindAssessment(ReadJobs(database, ProjectWorkspaceKey.Compute(project), proposalId.Value), assessmentId);

    internal static (string JobId, TrialBuild? Build)? TrialBehindAssessment(IEnumerable<JobRecord> jobs,
        string assessmentId)
    {
        foreach (var job in jobs)
        {
            if (job.Status != JobStatus.Completed) continue;
            try
            {
                if (ReadCompletion(job.ResultJson) is { } completion &&
                    completion.AssessmentIds.Contains(assessmentId, StringComparer.Ordinal))
                    return (job.JobId, completion.Build);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException) { }
        }
        return null;
    }

    /// <summary>The dropped-grammar result a completed Trial job stored; null when the job is not a completed Trial.</summary>
    internal static DroppedGrammar? DroppedGrammarOfJob(MotifDatabase database, string jobId)
    {
        if (ReadFull(database, jobId) is not { Status: JobStatus.Completed } job) return null;
        TrialCompletion? completion;
        try { completion = ReadCompletion(job.ResultJson); }
        catch (Exception exception) when (exception is JsonException or InvalidDataException) { return null; }
        return completion is null ? null
            : WithTrialJobContext(
                completion.DroppedGrammar ?? DroppedGrammar.NotChecked("The Trial recorded no dropped-grammar check."),
                jobId);
    }

    /// <summary>What a completed Trial job stored about forms HermitCrab drops; null when there are none.</summary>
    internal static HermitCrabDrops? HermitCrabDropsOfJob(MotifDatabase database, string jobId)
    {
        if (ReadFull(database, jobId) is not { Status: JobStatus.Completed } job) return null;
        try { return ReadCompletion(job.ResultJson)?.HermitCrabDrops; }
        catch (Exception exception) when (exception is JsonException or InvalidDataException) { return null; }
    }

    private static DroppedGrammar WithTrialJobContext(DroppedGrammar dropped, string jobId) =>
        dropped.Checked ? dropped
            : DroppedGrammar.NotChecked((dropped.NotCheckedReason ?? "No reason was recorded.").TrimEnd('.') +
                ", in Trial job " + jobId + " (read `motif jobs show " + jobId + " --project <fwdata>`)");

    /// <summary>
    /// The Assessment ids that working-set Trials of this Proposal recorded: they measured only a chosen word list,
    /// so none of them can stand as the Proposal's evidence for Apply.
    /// </summary>
    internal static IReadOnlySet<string> WorkingSetAssessmentIds(MotifDatabase database, ProjectLocator project,
        CanonicalId proposalId) =>
        WorkingSetAssessmentIds(ReadJobs(database, ProjectWorkspaceKey.Compute(project), proposalId.Value));

    internal static IReadOnlySet<string> WorkingSetAssessmentIds(IEnumerable<JobRecord> jobs)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            try
            {
                if (!TrialSampleKind.IsWorkingSet(TrialJobInput.Parse(job.InputJson).Sample)) continue;
                ids.UnionWith(ReadCompletion(job.ResultJson)?.AssessmentIds ?? []);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException) { }
        }
        return ids;
    }

    /// <summary>What Apply and every comparison say of a Trial whose content cannot be read.</summary>
    internal static Refusal ContentUnreadableRefusal(string projectPath, string proposalId) =>
        new(RefusalCodes.TrialContentUnreadable, FailureReason.Refused, Queries.TrialAdvice.Missing(
            "This Proposal's Trial content can't be read, so it can't be compared or applied. Run a new Trial.",
            projectPath, proposalId));

    /// <summary>The working-set refusal for a read Trial, or null when it is an ordinary Trial.</summary>
    internal static Refusal? WorkingSetRefusal(TrialRecord trial, string use) =>
        TrialSampleKind.IsWorkingSet(trial.Sample) ? WorkingSetNotAGate(use) : null;

    private static Refusal WorkingSetNotAGate(string use) =>
        new(RefusalCodes.TrialWorkingSetNotAGate, FailureReason.Refused,
            "That Trial measured only a chosen word list (a working-set Trial), so it cannot be used to " + use +
            ". Run a Trial (`motif trial <id>`).");

    /// <summary>The working-set refusal for a Trial job, or null when it is an ordinary Trial.</summary>
    internal static Refusal? WorkingSetRefusal(JobRecord job, string use) =>
        TrialSampleKind.IsWorkingSet(TrialJobInput.Parse(job.InputJson).Sample) ? WorkingSetNotAGate(use) : null;

    /// <summary>Every Trial job that names this Proposal, running or not, so deleting the Proposal removes them.</summary>
    internal static IReadOnlyList<JobRecord> JobsFor(MotifDatabase database, ProjectLocator project,
        CanonicalId proposalId) =>
        IdentifyJobs(OrderedListings(database, ProjectWorkspaceKey.Compute(project)), proposalId.Value, requireIdentity: false)
            .Select(item => ReadFull(database, item.Listing.JobId)).OfType<JobRecord>().ToArray();

    private static TrialRecord? ReadLatest(MotifDatabase database, ProjectLocator project, string proposalId,
        bool includeWordResults, string? parserPath)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        var id = CanonicalId.Parse(proposalId);
        var context = CreateReadContext(database, project, parserPath);
        var newest = IdentifyJobs(context.Jobs, id.Value, requireIdentity: true).FirstOrDefault();
        return newest is null ? null : ReadSelected(newest, context, includeWordResults)?.Record;
    }

    /// <summary>A Trial record with the Dry Run it was built from, parsed once, for a caller that needs both.</summary>
    internal sealed record TrialRead(TrialRecord Record, SIL.Motif.Model.DryRun.DryRun? DryRun,
        IReadOnlyList<string>? BaselineAssessmentIds = null);

    /// <summary>
    /// <see cref="GateTrialFor"/> with the Trial's Dry Run, which the record builder already parsed, so Review and Apply
    /// do not parse the stored Dry Run (hundreds of megabytes for a large Proposal) a second time.
    /// </summary>
    internal static TrialRead? GateTrialReadFor(MotifDatabase database, ProjectLocator project, string proposalId,
        string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        var id = CanonicalId.Parse(proposalId);
        var context = CreateReadContext(database, project, parserPath);
        if (ReadStratified(context, id) is { } stratified) return stratified;
        var newest = IdentifyJobs(context.Jobs, id.Value, requireIdentity: true).FirstOrDefault();
        return newest is null ? null : ReadSelected(newest, context, includeWordResults: false);
    }

    private static JobRecord? ReadFull(MotifDatabase database, string jobId, bool includeDryRun = true) =>
        includeDryRun ? new JobRepository(database).Get(jobId) : new JobRepository(database).GetWithoutDryRun(jobId);

    private static TrialRead? ReadSelected(IdentifiedTrial selected, TrialReadContext context, bool includeWordResults,
        bool includeDryRun = true)
    {
        var job = ReadFull(context.Database, selected.Listing.JobId, includeDryRun);
        var read = job is null ? null : ReadRecord(job, context, includeWordResults, selected.Listing);
        if (read is null)
            System.Diagnostics.Trace.TraceWarning("The newest Trial '{0}' of a Proposal could not be read; it reads as not tried.",
                selected.Listing.JobId);
        return read;
    }

    private static TrialReadContext CreateReadContext(MotifDatabase database, ProjectLocator project, string? parserPath = null,
        SharedAssessmentReads? shared = null, bool standingOnly = false,
        IReadOnlyDictionary<string, (string? IntentDigest, string? Label)>? known = null)
    {
        OperationRegistryBootstrap.Initialize();
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var proposals = new ProposalRepository(database);
        return new TrialReadContext(database,
            () => new BaselineRepository(database).GetCurrentEvidence(workspaceKey), proposals,
            new AssessmentRepository(database), OrderedListings(database, workspaceKey), parserPath, shared,
            standingOnly, known);
    }

    // The listing selects no payload column.
    private static IReadOnlyList<TrialJobListing> OrderedListings(MotifDatabase database, string projectKey) =>
        NewestFirst(new JobRepository(database).ListTrialListings(projectKey));

    private static IReadOnlyList<TrialJobListing> NewestFirst(IEnumerable<TrialJobListing> listings) =>
        listings.OrderByDescending(item => DateTimeOffset.Parse(item.Header.CreatedUtc, CultureInfo.InvariantCulture))
            .ThenByDescending(item => item.JobId, StringComparer.Ordinal).ToArray();

    /// <summary>Newest first by creation time; equal times order by job id, the greater id being newer.</summary>
    internal static IReadOnlyList<JobRecord> NewestFirst(IEnumerable<JobRecord> jobs) =>
        jobs.OrderByDescending(job => DateTimeOffset.Parse(job.CreatedUtc, CultureInfo.InvariantCulture))
            .ThenByDescending(job => job.JobId, StringComparer.Ordinal).ToArray();

    internal static string ProposalOf(JobRecord job) => ReadIdentity(job.InputJson).Value;

    /// <summary>The project's Trial job listings ordered newest first, read once for reuse.</summary>
    internal static IReadOnlyList<TrialJobListing> OrderedListingsFor(MotifDatabase database, string projectKey) =>
        OrderedListings(database, projectKey);

    /// <summary>Reads one Proposal's Trial jobs without Dry Run payloads from preloaded listings.</summary>
    internal static IReadOnlyList<JobRecord> ReadJobsFor(MotifDatabase database,
        IReadOnlyList<TrialJobListing> listings, string proposalId)
    {
        var jobs = new JobRepository(database);
        var result = new List<JobRecord>();
        foreach (var item in IdentifyJobs(listings, proposalId))
            if (jobs.GetWithoutDryRun(item.Listing.JobId) is { } job)
                result.Add(job);
        return result;
    }

    /// <summary>The Trial job a read names, or the Proposal's newest when no id is given, as a payload-free listing.</summary>
    internal static TrialJobListing? SelectJob(MotifDatabase database, string projectKey, string proposalId, string? jobId = null) =>
        SelectJob(OrderedListings(database, projectKey), proposalId, jobId);

    internal static TrialJobListing? SelectJob(IReadOnlyList<TrialJobListing> listings, string proposalId, string? jobId = null) =>
        IdentifyJobs(listings.Where(job => jobId is null || job.JobId == jobId),
            proposalId, requireIdentity: true).FirstOrDefault()?.Listing;

    /// <summary>
    /// The Proposal's newest gating Trial: the newest one that is not a working-set Trial. A word-list Trial measures
    /// only a chosen list, so it never displaces the Trial that gates or authorizes Apply, and another Proposal's
    /// Trial is never of this Proposal at all.
    /// </summary>
    internal static TrialJobListing? SelectGateJob(MotifDatabase database, string projectKey, string proposalId) =>
        SelectGateJob(OrderedListings(database, projectKey), proposalId);

    internal static TrialJobListing? SelectGateJob(IReadOnlyList<TrialJobListing> listings, string proposalId) =>
        IdentifyJobs(listings, proposalId, requireIdentity: true)
            .Select(trial => trial.Listing)
            .FirstOrDefault(job => !TrialSampleKind.IsWorkingSet(job.Sample));

    /// <summary>The Proposal's completed Trials that are not working-set Trials, newest first.</summary>
    internal static IEnumerable<TrialJobListing> CompletedGateJobs(MotifDatabase database, string projectKey, string proposalId) =>
        CompletedGateJobs(OrderedListings(database, projectKey), proposalId);

    internal static IEnumerable<TrialJobListing> CompletedGateJobs(IReadOnlyList<TrialJobListing> listings, string proposalId) =>
        IdentifyJobs(listings, proposalId, requireIdentity: true)
            .Select(trial => trial.Listing)
            .Where(job => job.Status == JobStatus.Completed && !TrialSampleKind.IsWorkingSet(job.Sample));

    /// <summary>The gating Trial a gate judges: the newest full-sample Trial, or the newest of any kind when only word-list Trials exist.</summary>
    public static TrialRecord? GateTrialFor(MotifDatabase database, ProjectLocator project, string proposalId,
        string? parserPath = null) =>
        GateTrialReadFor(database, project, proposalId, parserPath)?.Record;

    /// <summary>The newest word-list Trial of the Proposal that is newer than <paramref name="jobId"/>, or null.</summary>
    internal static TrialJobListing? NewerWorkingSetJob(MotifDatabase database, string projectKey, string proposalId, string jobId) =>
        NewerWorkingSetJob(OrderedListings(database, projectKey), proposalId, jobId);

    internal static TrialJobListing? NewerWorkingSetJob(IReadOnlyList<TrialJobListing> listings, string proposalId, string jobId)
    {
        foreach (var trial in IdentifyJobs(listings, proposalId, requireIdentity: true))
        {
            if (trial.Listing.JobId == jobId) return null;
            if (TrialSampleKind.IsWorkingSet(trial.Listing.Sample)) return trial.Listing;
        }
        return null;
    }

    private static IEnumerable<IdentifiedTrial> IdentifyJobs(IEnumerable<TrialJobListing> listings, string? proposalId,
        bool requireIdentity = false)
    {
        foreach (var listing in listings)
        {
            if (listing.ProposalId is null || !CanonicalId.TryParse(listing.ProposalId, out var id))
            {
                if (requireIdentity) throw new InvalidDataException("The stored Trial has no readable Proposal identity.");
                continue;
            }
            if (proposalId is null || id.Value == proposalId) yield return new IdentifiedTrial(listing, id);
        }
    }

    // The Proposal a stored Trial input names, read from the one input in hand.
    private static CanonicalId ReadIdentity(string inputJson) =>
        CanonicalId.TryParse(ProposalRevisionReference.ProposalIdOf(inputJson), out var id)
            ? id : throw new InvalidDataException("The stored Trial has no readable Proposal identity.");

    // One Proposal's Trial jobs, read one at a time with input and result but no Dry Run and no content.
    private static IEnumerable<JobRecord> ReadJobs(MotifDatabase database, string projectKey, string proposalId)
    {
        var jobs = new JobRepository(database);
        foreach (var item in IdentifyJobs(OrderedListings(database, projectKey), proposalId))
            if (jobs.GetWithoutDryRun(item.Listing.JobId) is { } job)
                yield return job;
    }

    // The job's full record, or what its row alone knows when the Proposal content it names cannot be read.
    private static TrialRead? ReadRecord(JobRecord job, TrialReadContext context, bool includeWordResults,
        TrialJobListing newest)
    {
        TrialCandidate candidate;
        try
        {
            var input = TrialJobInput.Parse(job.InputJson);
            candidate = new TrialCandidate(job, input, input.Load(context.Database).Proposal.Validate());
        }
        catch (ProposalContentUnavailableException)
        {
            return ReadFromRow(job, context);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException
            or ContractParseException)
        {
            return null;
        }
        // Outside the catch above: a damaged stored Draft must not read as a Proposal never tried.
        return TryBuildRecord(candidate, context, includeWordResults, newest);
    }

    private static TrialRead? ReadFromRow(JobRecord job, TrialReadContext context)
    {
        TrialJobInput input;
        TrialCompletion? completion;
        CanonicalId proposalId;
        try
        {
            input = TrialJobInput.Parse(job.InputJson);
            completion = ReadCompletion(job.ResultJson);
            proposalId = ReadIdentity(job.InputJson);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException) { return null; }
        if ((completion?.BaselineToken ?? context.Current?.Baseline.Token) is not { } baseline) return null;

        var assessments = new List<AssessmentRecord>();
        foreach (var id in completion?.AssessmentIds ?? [])
        {
            try { assessments.Add(context.GetSharedAssessmentHeader(id)); }
            catch (KeyNotFoundException) { }
        }
        var completed = job.Status == JobStatus.Completed && completion is not null;
        var intentDigest = input.Proposal?.IntentDigest
            ?? assessments.Select(record => record.ProposalIntentDigest).FirstOrDefault() ?? "";
        var assessmentIds = assessments.GroupBy(record => record.Kind, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().AssessmentId, StringComparer.Ordinal);
        DateTimeOffset? completedUtc = JobStateMachine.IsTerminal(job.Status)
            ? DateTimeOffset.Parse(job.UpdatedUtc, CultureInfo.InvariantCulture) : null;
        var record = new TrialRecord(job.JobId, proposalId.Value, intentDigest, baseline, null, assessmentIds, [],
            completion?.AllWords ?? input.AllWords, input.Limits, job.Status, completedUtc,
            completed ? TrialFreshness.ContentUnreadable : TrialFreshness.Incomplete)
        {
            Label = context.GetLabel(proposalId),
            FreshnessReasons = completed ? ["content-unreadable"] : null,
            Sample = TrialSampleKind.IsWorkingSet(input.Sample) ? TrialSampleKind.WorkingSet
                : input.Affected is not null ? TrialSampleKind.Affected : TrialSampleKind.Stratified,
            Affected = completion?.AffectedAudit is { } completedAudit && input.Affected is not null
                ? input.Affected with { Audit = completedAudit }
                : input.Affected,
            Build = completion?.Build,
            DroppedGrammar = completion?.DroppedGrammar,
        };
        return new TrialRead(record, null);
    }

    private static TrialRead? TryBuildRecord(TrialCandidate candidate, TrialReadContext context,
        bool includeWordResults, TrialJobListing newest)
    {
        // Outside the catch below: a damaged stored Draft must not read as a Proposal never tried.
        var currentIntentDigest = context.CurrentIntentDigest(candidate.Proposal.ProposalId);
        try
        {
            return BuildRecord(candidate.Job, candidate.Input, candidate.Proposal, context,
                currentIntentDigest, includeWordResults, newest);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static TrialRead? BuildRecord(JobRecord job, TrialJobInput input, Contract.Model.Proposal proposal,
        TrialReadContext context, string? currentIntentDigest, bool includeWordResults, TrialJobListing newest)
    {
        var current = context.Current;
        var database = context.Database;
        var assessments = context.Assessments;
        var completion = ReadCompletion(job.ResultJson);
        var sourceBaseline = completion?.BaselineToken ?? current?.Baseline.Token;
        if (sourceBaseline is null) return null;

        var completed = job.Status == JobStatus.Completed && completion is not null;
        var proposalId = proposal.ProposalId.Value;
        var intentDigest = IntentDigest.Compute(proposal);

        var rows = completion is null
            ? []
            : assessments.ListByProposalAndDigest(proposal.ProposalId, intentDigest)
                .Where(record => completion.AssessmentIds.Contains(record.AssessmentId, StringComparer.Ordinal))
                .ToArray();
        if (completion is not null &&
            !completion.AssessmentIds.Order(StringComparer.Ordinal)
                .SequenceEqual(rows.Select(record => record.AssessmentId).Order(StringComparer.Ordinal),
                    StringComparer.Ordinal))
            throw new InvalidDataException("A Trial result names an Assessment that its Proposal revision does not own.");
        var assessmentIds = rows.GroupBy(record => record.Kind, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.OrderBy(record => record.SavedUtc, StringComparer.Ordinal)
                    .ThenBy(record => record.AssessmentId, StringComparer.Ordinal).Last().AssessmentId,
                StringComparer.Ordinal);
        // A Trial queued before its words were normalized may hold them as typed.
        var words = input.Words?.Select(word => word.Normalize(System.Text.NormalizationForm.FormD))
                .Distinct(StringComparer.Ordinal).ToArray()
            ?? rows.SelectMany(record => record.Selection.Words).Distinct(StringComparer.Ordinal).ToArray();
        SIL.Motif.Model.DryRun.DryRun? dryRunResult = null;
        if (job.DryRunJson is not null)
        {
            RepositoryReadCounters.DryRunParsed();
            dryRunResult = SIL.Motif.Model.DryRun.PublishedDryRunCodec.ReadPublished(job.DryRunJson);
        }
        var dryRun = dryRunResult is null ? null : DryRunProjectionBuilder.Build(proposalId, dryRunResult, proposal, ComposerVerbNames.Of)
            with
            {
                EvidenceCurrent = completion is not null && JobCommands.IsDryRunEvidenceCurrent(database,
                    job.ProjectKey, currentIntentDigest, dryRunResult.IntentDigest, completion.BaselineToken),
            };
        var evidenceFreshness = !completed
            ? null
            : context.Review.EvidenceFreshness(job, proposalId, newest, context.ReadIntentDigest,
                () => current?.Baseline.Token, context.GetSharedAssessmentHeader, (input, proposal, intentDigest));
        var freshness = evidenceFreshness is null ? TrialFreshness.Incomplete : ToTrialFreshness(evidenceFreshness);
        DateTimeOffset? completedUtc = JobStateMachine.IsTerminal(job.Status)
            ? DateTimeOffset.Parse(job.UpdatedUtc, System.Globalization.CultureInfo.InvariantCulture)
            : null;

        var tokenJson = JsonSerializer.Serialize(sourceBaseline, MotifJson.CreateOptions());
        var rootAssessmentId = assessmentIds.GetValueOrDefault(AssessmentKinds.Coverage);
        var needsFull = includeWordResults || (completed && ComposesFeatureRemoval(proposal));
        var trialAssessment = rootAssessmentId is null || context.StandingOnly ? null
            : needsFull ? assessments.GetSelected(rootAssessmentId) : assessments.GetForTrialBefore(rootAssessmentId);
        var baselineAssessment = trialAssessment is null ? null
            : MergeBefore(database, trialAssessment, input.BaselineAssessmentIds,
                id => needsFull ? context.GetBaselineAssessment(id) : context.GetBaselineAssessmentForWork(id));
        // Each word's Baseline-side work rides beside the Proposal's, only when the two Assessments are comparable.
        var baselineWork = includeWordResults && baselineAssessment is not null && trialAssessment is not null &&
            TrialWorkComparison.AreCompatible(baselineAssessment, trialAssessment, sameBaseline: true)
            ? (baselineAssessment.Words ?? []).Where(word => word.ParserWork is not null)
                .GroupBy(word => word.Word, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().ParserWork, StringComparer.Ordinal)
            : null;
        var wordResults = !includeWordResults || trialAssessment is null
            ? []
            : trialAssessment.Words?.Select(AssessmentWordRows.FromRecorded)
                .Select(row => baselineWork is not null && baselineWork.TryGetValue(row.Word, out var before)
                    ? row with { BaselineWorkUnits = before } : row).ToArray() ?? [];
        var work = trialAssessment is not null
            ? TrialWorkComparison.Compare(baselineAssessment, trialAssessment, baselineAssessment is not null) : null;
        var readingIdentity = completed && trialAssessment is not null && ComposesFeatureRemoval(proposal)
            ? ProveFeatureRemoval(baselineAssessment, trialAssessment) : null;
        var grammarCheckId = context.StandingOnly ||
            new GrammarCheckRepository(database).GetLatest(tokenJson, proposalId, intentDigest) is null
            ? null
            : "trial:" + proposalId + ":" + intentDigest;

        var label = context.GetLabel(proposal.ProposalId);

        var allWords = completion?.AllWords ?? input.AllWords;
        var wordScope = allWords ? TrialWordScope.AllWords
            : input.DefaultSelection is not null || (input.Words is null && input.WordList is null) ? TrialWordScope.DefaultSelection
                : TrialWordScope.ChosenWords;
        // Null until the Trial finishes; then the union of its Coverage Selections, partitions included.
        int? measuredWords = WordPopulation.MeasuredUnion(completed,
            rows.Where(record => record.Kind == AssessmentKinds.Coverage).Select(record => record.Selection.Words));
        var trialRecord = new TrialRecord(job.JobId, proposalId, intentDigest, sourceBaseline, dryRun, assessmentIds,
            words, allWords, input.Limits, job.Status, completedUtc, freshness)
        {
            WordScope = wordScope,
            Population = WordPopulation.ForTrial(wordScope, TrialSampleKind.IsWorkingSet(input.Sample), measuredWords,
                TrialDeclaredWords.Of(input.ExpectedLosses, input.ExpectedGoldDoubled, input.ExpectedCapped, input.ExpectedGain, input.ExpectedOpen,
            input.ExpectedLostReadings).Count,
                input.DefaultSelection?.ExcludedTextIds),
            Label = label,
            AnswersDigest = SIL.Motif.Contract.Model.AnswerOperations.Records(proposal).Count > 0 ? SIL.Motif.Contract.Model.AnswerOperations.Digest(proposal) : null,
            FreshnessReasons = evidenceFreshness is { Reasons.Count: > 0 } ? evidenceFreshness.Reasons : null,
            Sample = TrialSampleKind.IsWorkingSet(input.Sample) ? TrialSampleKind.WorkingSet
                : input.Affected is not null ? TrialSampleKind.Affected : TrialSampleKind.Stratified,
            Affected = completion?.AffectedAudit is { } completedAudit && input.Affected is not null
                ? input.Affected with { Audit = completedAudit }
                : input.Affected,
            Canary = input.Canary,
            Build = completion?.Build,
            WritingSystems = completion?.ReviewAfter is not { Count: > 1 } partitions ? null
                : [.. partitions.Select(partition => new TrialWritingSystem(partition.WritingSystemId,
                    rows.Where(row => partition.AssessmentIds.Contains(row.AssessmentId, StringComparer.Ordinal))
                        .GroupBy(row => row.Kind, StringComparer.Ordinal)
                        .ToDictionary(kind => kind.Key, kind => kind.Last().AssessmentId, StringComparer.Ordinal)))],
            SampleWords = input.SampleWords,
            WordListDigest = input.WordListDigest,
            GrammarCheckId = grammarCheckId,
            WordResults = wordResults,
            Work = work,
            ReadingIdentity = readingIdentity,
            GrammarCheckWarning = completion?.GrammarCheckWarning,
            DroppedGrammar = completion?.DroppedGrammar,
            Phases = completion?.Phases,
            TakenOver = completion?.TakenOver,
            ParsimonyWarnings = completion?.Parsimony?.Warnings is { Count: > 0 } warnings ? warnings : null,
            DroppedGrammarNotChecked = completed && completion?.DroppedGrammar is not { Checked: true },
        };
        return new TrialRead(trialRecord, dryRunResult, input.BaselineAssessmentIds);
    }

    private static bool ComposesFeatureRemoval(Contract.Model.Proposal proposal) =>
        proposal.Operations.Any(operation => operation.Rationale == RemoveExceptionFeatureComposer.Rationale);

    // The Trial's words are the affected words: removing a rule exclusion can change any word the rule reads.
    private static ReadingIdentityResult ProveFeatureRemoval(AssessmentRecord? before, AssessmentRecord after) =>
        before is null
            ? new ReadingIdentityResult(ReadingIdentityStatus.Incomplete, after.Selection.Words.Count, 0, 0, 0, 0, [], [],
                ["The Trial has no matching before Assessment to compare readings with."])
            : FeatureRemovalReadingProof.Prove(RecipeVerificationTrialProjection.From(before),
                RecipeVerificationTrialProjection.From(after), after.Selection.Words);

    private static TrialFreshness ToTrialFreshness(Freshness freshness) =>
        freshness.Relation switch
        {
            FreshnessRelation.Current => TrialFreshness.Current,
            FreshnessRelation.Historical when freshness.Reasons.Contains("baseline-changed") => TrialFreshness.BaselineMoved,
            FreshnessRelation.Historical when freshness.Reasons.Contains("proposal-changed") => TrialFreshness.ProposalChanged,
            FreshnessRelation.Historical when freshness.Reasons.Contains("parser-changed") => TrialFreshness.ParserChanged,
            FreshnessRelation.Historical when freshness.Reasons.Contains(ListedStemGuesses.ChangedCode) =>
                TrialFreshness.ListedStemSettingChanged,
            FreshnessRelation.Historical => TrialFreshness.Historical,
            _ => TrialFreshness.Unknown,
        };

    /// <summary>Whether a failure came from stored Proposal or Draft content that cannot be parsed.</summary>
    internal static bool IsUnreadableStoredProposal(Exception exception) =>
        exception is ContractParseException or JsonException or InvalidDataException;

    internal static string? ReadCurrentIntentDigest(ProposalRecord? record)
    {
        if (record is null) return null;
        if (record.ProposalJson is null) return record.DraftName is null ? record.IntentDigest : null;
        return IntentDigest.Compute(ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record)));
    }

    private static TrialCompletion? ReadCompletion(string? resultJson)
    {
        if (resultJson is null) return null;
        using var document = JsonDocument.Parse(resultJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("baselineToken", out _) || !root.TryGetProperty("assessmentIds", out _))
            return null;
        return JsonSerializer.Deserialize<TrialCompletion>(resultJson, MotifJson.CreateOptions())
            ?? throw new InvalidDataException("A completed Trial result is incomplete.");
    }

    private sealed record TrialCompletion(
        [property: JsonPropertyName("baselineToken")] BaselineToken BaselineToken,
        [property: JsonPropertyName("assessmentIds")] IReadOnlyList<string> AssessmentIds,
        [property: JsonPropertyName("allWords")] bool AllWords,
        [property: JsonPropertyName("grammarCheckWarning")] string? GrammarCheckWarning = null,
        [property: JsonPropertyName("droppedGrammar")] DroppedGrammar? DroppedGrammar = null,
        [property: JsonPropertyName("reviewAfter")] IReadOnlyList<ReviewAfterPartition>? ReviewAfter = null,
        [property: JsonPropertyName("phases")] IReadOnlyList<TrialPhase>? Phases = null,
        [property: JsonPropertyName("build")] TrialBuild? Build = null,
        [property: JsonPropertyName("parsimony")] TrialParsimony? Parsimony = null,
        [property: JsonPropertyName("takenOver")] TrialTakenOver? TakenOver = null,
        [property: JsonPropertyName("hermitCrabDrops")] HermitCrabDrops? HermitCrabDrops = null,
        [property: JsonPropertyName("affectedAudit")] TrialAffectedAudit? AffectedAudit = null);

    private sealed record IdentifiedTrial(TrialJobListing Listing, CanonicalId ProposalId);

    private sealed record TrialCandidate(JobRecord Job, TrialJobInput Input, Contract.Model.Proposal Proposal);

    // Each Proposal's current content is digested at most once per read, and only one content is held at a time.
    private sealed class TrialReadContext(MotifDatabase database, Func<CurrentBaselineEvidence?> current,
        ProposalRepository proposals, AssessmentRepository assessments, IReadOnlyList<TrialJobListing> jobs, string? parserPath,
        SharedAssessmentReads? shared, bool standingOnly,
        IReadOnlyDictionary<string, (string? IntentDigest, string? Label)>? known)
    {
        public SharedAssessmentReads Shared { get; } = shared ?? new SharedAssessmentReads(database);
        private (CanonicalId Id, ProposalRecord? Record)? _loaded;
        public bool StandingOnly { get; } = standingOnly;
        private readonly Dictionary<CanonicalId, string?> _digests = [];

        public MotifDatabase Database { get; } = database;
        public TrialReviewCommands Review { get; } = new(database, parserPath);
        // A project with no Trial job never needs the Baseline summary, so it is read on first use.
        private readonly Lazy<CurrentBaselineEvidence?> _current = new(current);

        public CurrentBaselineEvidence? Current => _current.Value;
        public ProposalRepository Proposals { get; } = proposals;
        public AssessmentRepository Assessments { get; } = assessments;
        public IReadOnlyList<TrialJobListing> Jobs { get; } = jobs;

        /// <summary>Reads a Baseline Assessment once per read: every Trial of a project usually shares the same one.</summary>
        public AssessmentRecord GetBaselineAssessment(string assessmentId)
        {
            try { return GetSharedAssessment(assessmentId); }
            catch (KeyNotFoundException) { throw new AssessmentExpiredException(assessmentId); }
        }

        /// <summary>Reads a Baseline Assessment's morphology and scalar work fields once per read.</summary>
        public AssessmentRecord GetBaselineAssessmentForWork(string assessmentId)
        {
            try { return Shared.GetForWork(assessmentId); }
            catch (KeyNotFoundException) { throw new AssessmentExpiredException(assessmentId); }
        }

        /// <exception cref="KeyNotFoundException">No Assessment is recorded under this id.</exception>
        public AssessmentRecord GetSharedAssessment(string assessmentId) => Shared.Get(assessmentId);

        /// <exception cref="KeyNotFoundException">No Assessment is recorded under this id.</exception>
        public AssessmentRecord GetSharedAssessmentHeader(string assessmentId) => Shared.GetHeader(assessmentId);

        public string? GetLabel(CanonicalId proposalId) =>
            known is not null && known.TryGetValue(proposalId.Value, out var read) ? read.Label : Load(proposalId)?.Label;

        /// <summary>Reads one Proposal with its content, keeping only the one read last.</summary>
        public ProposalRecord? Load(CanonicalId proposalId)
        {
            if (_loaded is { } loaded && loaded.Id.Equals(proposalId)) return loaded.Record;
            _loaded = null;
            ProposalRecord? record;
            try { record = Proposals.Get(proposalId); }
            catch (KeyNotFoundException) { record = null; }
            _loaded = (proposalId, record);
            return record;
        }

        public void LoadUnlessKnown(CanonicalId proposalId)
        {
            if (known?.ContainsKey(proposalId.Value) != true) Load(proposalId);
        }

        public string? ReadIntentDigest(string proposalId)
        {
            try { return CurrentIntentDigest(CanonicalId.Parse(proposalId)); }
            catch (Exception exception) when (IsUnreadableStoredProposal(exception) || exception is ArgumentException)
            {
                return null;
            }
        }

        public string? CurrentIntentDigest(CanonicalId proposalId)
        {
            if (known is not null && known.TryGetValue(proposalId.Value, out var read)) return read.IntentDigest;
            if (_digests.TryGetValue(proposalId, out var digest)) return digest;
            return _digests[proposalId] = ReadCurrentIntentDigest(Load(proposalId));
        }
    }
}
