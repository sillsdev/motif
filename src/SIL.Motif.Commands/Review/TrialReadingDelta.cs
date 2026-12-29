using SIL.Motif.Host;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Reads a Trial's retained Assessments delta and review provenance and states which words lost, gained, changed or doubled their Readings.
/// Only delta words and requested declared-set words are read, so this measures nothing and scans no unchanged corpus.
/// </summary>
public static class TrialReadingDelta
{
    /// <summary>The delta of the requested Trial, with a page of rows for each requested class.</summary>
    public static CommandOutcome<ReadingDelta> Read(ReadTrialDeltaRequest request) => Run(request, null);

    /// <summary>Reads the delta with <paramref name="causes"/> naming what a grouping needs, in place of the Baseline.</summary>
    internal static CommandOutcome<ReadingDelta> Read(ReadTrialDeltaRequest request, IReadingCauseSource causes) =>
        Run(request, null, causes: causes);

    /// <summary>Reads the delta and writes the two manifests into <paramref name="manifestDirectory"/>.</summary>
    /// <remarks>A manifest must enumerate the whole delta, so any unmeasured form is a refusal.</remarks>
    public static CommandOutcome<ReadingDelta> ReadAndWrite(ReadTrialDeltaRequest request, string manifestDirectory,
        ManifestOptions? options = null) => Run(request, manifestDirectory, options ?? new ManifestOptions());

    private static CommandOutcome<ReadingDelta> Run(ReadTrialDeltaRequest request, string? manifestDirectory,
        ManifestOptions? options = null, IReadingCauseSource? causes = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.GroupBy == ReadingDeltaGroupings.Rule)
            return CommandOutcome<ReadingDelta>.Refused(new Refusal(RefusalCodes.TrialDeltaGroupUnsupported, FailureReason.Refused,
                "A Reading's identity names entries, analyses, allomorphs and features but no phonological or compound rule, " +
                "so --group-by rule would have to guess. Use --group-by entry or --group-by slot."));
        if (request.GroupBy is not null && !ReadingDeltaGroupings.Supported.Contains(request.GroupBy))
            return Invalid("--group-by is one of " + string.Join(", ", ReadingDeltaGroupings.Supported) + ".");
        var classes = request.Classes is { Count: > 0 } ? request.Classes : ReadingDeltaClasses.Default;
        if ((request.JobId is null) == (request.ProposalId is null))
            return Invalid("Name one Trial job or one Proposal.");
        if (classes.Any(name => !ReadingDeltaClasses.All.Contains(name)))
            return Invalid("A class is one of " + string.Join(", ", ReadingDeltaClasses.All) + ".");
        if (request.CursorOffset() < 0 || request.Limit is < 1 or > ResultPaging.MaxLimit)
            return CommandOutcome<ReadingDelta>.Refused(new Refusal(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument,
                $"The cursor must be the nextCursor a previous page returned and the limit from 1 to {ResultPaging.MaxLimit}."));
        if (request.ProposalId is not null && !CanonicalId.TryParse(request.ProposalId, out _))
            return Invalid("Name the Proposal by its Proposal ID.");

        var absent = Unavailable("The project has no Motif store, so no Trial evidence to read.");
        return ProjectStoreCommand.ReadExisting(request.ProjectPath, absent, (database, project) =>
        {
            try
            {
                var handle = Locate(database, project, request);
                if (handle is null)
                    return request.JobId is { } missing ? CommandOutcome<ReadingDelta>.Refused(NoExport(database, request.ProjectPath, missing))
                        : Unavailable("No retained evidence matches this Trial.");
                return Build(database, handle, request, classes, manifestDirectory, options ?? new ManifestOptions(), causes);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or
                UnauthorizedAccessException or JsonException or AssessmentExpiredException)
            {
                return Unavailable("The retained Trial evidence could not be read.");
            }
        });
    }

    internal sealed record TrialHandle(
        string JobId,
        string ReportId,
        string? ReportDigest,
        string ProposalRevision,
        ReviewReportProvenance Provenance);

    private static TrialHandle? Locate(MotifDatabase database, SIL.Motif.Contract.Projects.ProjectLocator project,
        ReadTrialDeltaRequest request)
    {
        var jobs = new JobRepository(database);
        var reports = new ReviewReportRepository(database);
        var assessments = new AssessmentRepository(database);

        TrialHandle? OpenHandle(JobRecord? job)
        {
            if (job is null || job.Kind != JobCommands.TrialKind) return null;
            if (reports.ReadLatestForTrial(job.JobId) is not { } latest) return null;
            StoredReviewReport? manifest;
            try { manifest = reports.ReadManifest(new ReviewReportId(latest.ReportId)); }
            catch (InvalidDataException) { return null; }
            if (manifest?.Provenance is not { } provenance) return null;
            var jobInput = TrialJobInput.Parse(job.InputJson);
            if (provenance.BeforeAssessmentIds.Count == 0 && provenance.AfterAssessmentIds.Count == 0 &&
                provenance.TotalSubmitted > 0 && jobInput.ReviewBeforePartial is null)
                return null;
            try
            {
                assessments.VerifyChainsAvailable(provenance.BeforeAssessmentIds.Concat(provenance.AfterAssessmentIds));
            }
            catch (Exception exception) when (exception is AssessmentExpiredException or InvalidDataException or KeyNotFoundException)
            {
                return null;
            }
            var revision = provenance.ProposalRevision ?? manifest.Summary.Pins.Revision ?? manifest.Summary.Pins.IntentDigest;
            return new TrialHandle(job.JobId, latest.ReportId, latest.ManifestDigest, revision, provenance);
        }

        if (request.JobId is not null)
            return OpenHandle(jobs.Get(request.JobId));
        foreach (var job in Trials.NewestFirst(Trials.JobsFor(database, project, CanonicalId.Parse(request.ProposalId!))))
            if (job.Status == JobStatus.Completed && OpenHandle(job) is { } handle)
                return handle;
        return null;
    }

    /// <summary>
    /// The reading changes of the Proposal's newest completed Trial, or null when it has none stored or its evidence cannot be read.
    /// </summary>
    internal static IReadOnlyList<ReadingDeltaForm>? NewestTrialForms(MotifDatabase database,
        SIL.Motif.Contract.Projects.ProjectLocator project, string proposalId)
    {
        try
        {
            var handle = Locate(database, project, new ReadTrialDeltaRequest(project.FullFwDataPath, ProposalId: proposalId));
            return handle is null ? null : Measure(database, handle, new ManifestOptions(AliasCreated: false), patterns: false).Forms;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
            UnauthorizedAccessException or JsonException or AssessmentExpiredException)
        {
            return null;
        }
    }

    /// <summary>The forms of the Proposal's newest completed Trial and why it no longer speaks for the Proposal or Baseline as they stand (null when it does).</summary>
    internal static (IReadOnlyList<ReadingDeltaForm>? Forms, string? Stale) NewestTrialFormsChecked(MotifDatabase database,
        SIL.Motif.Contract.Projects.ProjectLocator project, string proposalId)
    {
        try
        {
            var request = new ReadTrialDeltaRequest(project.FullFwDataPath, ProposalId: proposalId);
            var handle = Locate(database, project, request);
            if (handle is null) return (null, null);
            var measured = Measure(database, handle, new ManifestOptions(AliasCreated: false), patterns: false);
            return (measured.Forms, NotCurrent(database, handle, request, measured.Counts));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
            UnauthorizedAccessException or JsonException or AssessmentExpiredException)
        {
            return (null, null);
        }
    }

    /// <summary>One Trial's measured forms with what a read needs beside them, open while the store is.</summary>
    internal sealed record TrialMeasure(TrialHandle Receipt, Measured Measured, IReadOnlyDictionary<string, string>? Aliases,
        IReadingCauseSource? Causes, Lazy<AlertRead> Alerts);

    /// <summary>The Alerts of the Trial <paramref name="jobId"/>, raised from the project as it stands now.</summary>
    internal static CommandOutcome<AlertRead> ReadAlerts(string projectPath, string jobId)
    {
        using var reads = TrialProjectRead.Begin();
        return ReadMeasured(projectPath, jobId, new ManifestOptions(AliasCreated: false), false, false, patterns: true,
            measure => CommandOutcome<AlertRead>.Success(measure.Alerts.Value));
    }

    /// <summary>Counts the distinct words of the Trial <paramref name="jobId"/> that lost a reading copy and still have others.</summary>
    internal static CommandOutcome<TrialPartialLosses> ReadPartialLosses(string projectPath, string jobId, IEnumerable<string> declaredWords) =>
        ReadMeasured(projectPath, jobId, new ManifestOptions(AliasCreated: false), false, false, patterns: false, measure =>
        {
            var declared = declaredWords.Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(StringComparer.Ordinal);
            var partial = measure.Measured.Forms.Where(form => form.BeforeCount > 0 && form.AfterCount > 0 && form.Retired.Count > 0)
                .Select(form => form.Word.Normalize(NormalizationForm.FormC)).Distinct(StringComparer.Ordinal).ToArray();
            return CommandOutcome<TrialPartialLosses>.Success(new TrialPartialLosses(
                partial.Length, partial.Count(word => !declared.Contains(word))));
        });

    /// <summary>
    /// Measures the Trial <paramref name="jobId"/> from its retained evidence and runs <paramref name="use"/> while the store is open.
    /// With <paramref name="needCauses"/> the Baseline names slots and entries for the read; with <paramref name="beforeIsBaseline"/> the
    /// Trial's before side must still be the current Baseline.
    /// </summary>
    internal static CommandOutcome<T> ReadMeasured<T>(string projectPath, string jobId, ManifestOptions options, bool needCauses,
        bool beforeIsBaseline, bool patterns, Func<TrialMeasure, CommandOutcome<T>> use, bool changedOnly = false) where T : class
    {
        var absent = Refused<T>(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, "The project has no Motif store, so no Trial evidence to read.");
        return ProjectStoreCommand.ReadExisting(projectPath, absent, (database, project) =>
        {
            try
            {
                var request = new ReadTrialDeltaRequest(projectPath, JobId: jobId);
                var handle = Locate(database, project, request);
                if (handle is null) return CommandOutcome<T>.Refused(NoExport(database, projectPath, jobId));
                if (beforeIsBaseline && MovedBaseline(database, handle) is { } moved) return CommandOutcome<T>.Refused(moved);
                var measured = Measure(database, handle, options, patterns, changedOnly: changedOnly);
                var (aliases, aliasRefusal) = Aliases(database, handle, request, options);
                if (aliasRefusal is not null) return CommandOutcome<T>.Refused(aliasRefusal.Refusal!);
                var causes = needCauses ? BaselineCauseSource.Open(database, new JobRepository(database).Get(handle.JobId)?.ProjectKey ?? "") : null;
                try { return use(new TrialMeasure(handle, measured, aliases, causes, new Lazy<AlertRead>(() => TrialAlertReader.Read(database, project, measured, handle.JobId)))); }
                finally { (causes as IDisposable)?.Dispose(); }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or
                UnauthorizedAccessException or JsonException or AssessmentExpiredException)
            {
                return Refused<T>(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, "The retained Trial evidence could not be read.");
            }
        });
    }

    /// <summary>Why a Trial has no retained export, and the read that still works.</summary>
    private static Refusal NoExport(MotifDatabase database, string projectPath, string jobId)
    {
        var job = new JobRepository(database).Get(jobId);
        var why = job is null
            ? $"Trial {jobId} has no job in this project's store: it never ran here, its Proposal closed and its evidence was evicted " +
              "(a rejected, withdrawn, superseded or applied Proposal loses its Trials), or a store upgrade dropped it."
            : job.Kind != JobCommands.TrialKind
                ? $"{jobId} is a {job.Kind} job, not a Trial."
                : job.Status is JobStatus.Completed
                    ? $"Trial {jobId} completed at {job.UpdatedUtc} but its evidence export is no longer retained (evicted or swept)."
                    : $"Trial {jobId} is {job.Status} (last update {job.UpdatedUtc}) and has retained no evidence export.";
        var copy = TrialScratchPath.ProjectFileForJob(jobId,
            ProjectWorkspaceKey.Compute(database.Project)) is not null;
        var next = (copy ? $"The Trial's frozen copy is still there: read its words with query words --at trial:{jobId} --project {projectPath}. " : "") +
            $"For a per-Reading read, run the Trial again (motif trial --project {projectPath} <proposalId>) and read the new job.";
        return new Refusal(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, why + " " + next,
            new Dictionary<string, string>(StringComparer.Ordinal)
                { ["jobId"] = jobId, ["jobStatus"] = job?.Status.ToString() ?? "absent", ["frozenCopy"] = copy ? "present" : "absent" });
    }

    private static CommandOutcome<T> Refused<T>(string code, FailureReason reason, string message) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message));

    // The Trial's before side is a Baseline; it is the Baseline only while that one is still current.
    private static Refusal? MovedBaseline(MotifDatabase database, TrialHandle handle)
    {
        var job = new JobRepository(database).Get(handle.JobId);
        var trialBaseline = handle.Provenance.BaselineSemantic;
        var current = job is null ? null : new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(job.ProjectKey)?.Token.SemanticSnapshotDigest;
        if (!string.IsNullOrWhiteSpace(trialBaseline) && string.Equals(trialBaseline, current, StringComparison.Ordinal)) return null;
        return new Refusal(RefusalCodes.QueryTrialBaselineMoved, FailureReason.Refused,
            $"The Trial's before side is Baseline {(string.IsNullOrWhiteSpace(trialBaseline) ? "(unreadable)" : trialBaseline)} but the current Baseline is {current ?? "(none)"}, so --vs baseline would name another grammar.",
            new Dictionary<string, string>(StringComparer.Ordinal)
                { ["trialBaseline"] = trialBaseline ?? "", ["currentBaseline"] = current ?? "" });
    }

    /// <summary>What the retained evidence says about every measured form, before any class, grouping or manifest is cut from it.</summary>
    internal sealed record Measured(HashSet<string> Unmeasured, SortedSet<string> Limitations,
        HashSet<string> MeasuredWords, IReadOnlyList<ResolvedGateSet> DeclaredSets, JobFacts Job,
        IReadOnlyList<ReadingDeltaForm> Forms, ReadingDeltaCounts Counts)
    {
        internal (HashSet<string>, SortedSet<string>, HashSet<string>, IReadOnlyList<ResolvedGateSet>, JobFacts,
            IReadOnlyList<ReadingDeltaForm>, ReadingDeltaCounts) Parts() =>
            (Unmeasured, Limitations, MeasuredWords, DeclaredSets, Job, Forms, Counts);
    }

    /// <summary>When true, disables the SQL-first unchanged-row fast path so parity tests can compare against full decode.</summary>
    internal static readonly AsyncLocal<bool> ForceFullDecodeForTests = new();

    private static readonly HashSet<string> EmptyClasses = new(StringComparer.Ordinal);

    /// <summary>Result of streaming a Trial's manifest set directly to disk.</summary>
    internal sealed record ManifestWriteResult(TrialHandle Receipt, ReadingDeltaCounts Counts, ReadingManifestSet Set);

    /// <summary>
    /// Streams the Trial <paramref name="jobId"/>'s full delta straight into the four manifest files in
    /// <paramref name="manifestDirectory"/> without retaining the whole delta or whole file contents in memory.
    /// </summary>
    internal static CommandOutcome<ManifestWriteResult> WriteManifests(string projectPath, string jobId,
        string manifestDirectory, ManifestOptions options, bool beforeIsBaseline)
    {
        var absent = Refused<ManifestWriteResult>(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, "The project has no Motif store, so no Trial evidence to read.");
        return ProjectStoreCommand.ReadExisting(projectPath, absent, (database, project) =>
        {
            try
            {
                var request = new ReadTrialDeltaRequest(projectPath, JobId: jobId);
                var handle = Locate(database, project, request);
                if (handle is null) return CommandOutcome<ManifestWriteResult>.Refused(NoExport(database, projectPath, jobId));
                if (beforeIsBaseline && MovedBaseline(database, handle) is { } moved) return CommandOutcome<ManifestWriteResult>.Refused(moved);
                var (aliases, aliasRefusal) = Aliases(database, handle, request, options);
                if (aliasRefusal is not null) return CommandOutcome<ManifestWriteResult>.Refused(aliasRefusal.Refusal!);

                var (targets, evidence) = PrepareTargets(database, handle, extraWords: null, includeJobFacts: false);
                var limitations = new SortedSet<string>(StringComparer.Ordinal);
                var merges = EntryMerges(database, handle, limitations);
                var goldWords = targets.DeclaredSets.Where(set => TrialCoverage.KindOf(set.Role) == "gold")
                    .SelectMany(set => set.Words).ToArray();
                var wordComparer = TrialCoverage.Comparer(options.KeepCase);
                var approvedWords = targets.DeclaredSets.SelectMany(set => set.Words)
                    .Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(wordComparer);
                var useFastPath = evidence.SupportsRawRows && !ForceFullDecodeForTests.Value;

                var unmeasured = new HashSet<string>(StringComparer.Ordinal);
                var unfinishedForms = new HashSet<string>(StringComparer.Ordinal);
                var identityUnavailableForms = new HashSet<string>(StringComparer.Ordinal);
                var measuredApprovedFolded = new HashSet<string>(wordComparer);
                var missingApproved = new HashSet<string>(StringComparer.Ordinal);

                var wsKeys = targets.TargetsByWs.Keys.Order(StringComparer.Ordinal).ToArray();
                IEnumerable<ReadingDeltaForm> StreamAll()
                {
                    if (wsKeys.Length == 0) return [];
                    if (wsKeys.Length == 1)
                    {
                        var key = wsKeys[0];
                        var set = targets.TargetsByWs[key];
                        targets.TargetsByWs.Remove(key);
                        return StreamWritingSystem(key, set, targets, handle, evidence, merges, goldWords,
                            wordComparer, approvedWords, useFastPath, unmeasured, unfinishedForms,
                            identityUnavailableForms, measuredApprovedFolded, missingApproved);
                    }
                    var streams = new List<IEnumerable<ReadingDeltaForm>>(wsKeys.Length);
                    foreach (var key in wsKeys)
                    {
                        var set = targets.TargetsByWs[key];
                        targets.TargetsByWs.Remove(key);
                        streams.Add(StreamWritingSystem(key, set, targets, handle, evidence, merges, goldWords,
                            wordComparer, approvedWords, useFastPath, unmeasured, unfinishedForms,
                            identityUnavailableForms, measuredApprovedFolded, missingApproved));
                    }
                    return MergeSortedForms(streams);
                }

                long measuredTotal = 0, parsedBeforeTotal = 0;
                long lost = 0, gained = 0, changed = 0, doubled = 0, rejected = 0, newCompetingParse = 0;
                long retiredReadings = 0, addedReadings = 0, senseChanged = 0, entryMerged = 0;
                ReadingManifestSet written;
                try
                {
                    using var manifestStream = new ReadingManifestSetStream(manifestDirectory, handle.JobId, aliases, options.KeepCase);
                    foreach (var form in StreamAll())
                    {
                        measuredTotal++;
                        if (form.BeforeCount > 0) parsedBeforeTotal++;
                        if (form.Classes.Contains(ReadingDeltaClasses.Lost)) lost++;
                        if (form.Classes.Contains(ReadingDeltaClasses.Gained)) gained++;
                        if (form.Classes.Contains(ReadingDeltaClasses.Changed)) changed++;
                        if (form.Classes.Contains(ReadingDeltaClasses.Doubled)) doubled++;
                        if (form.Classes.Contains(ReadingDeltaClasses.Rejected)) rejected++;
                        if (form.Classes.Contains(ReadingDeltaClasses.NewCompetingParse)) newCompetingParse++;
                        for (var i = 0; i < form.Retired.Count; i++) retiredReadings += form.Retired[i].Count;
                        for (var i = 0; i < form.Added.Count; i++) addedReadings += form.Added[i].Count;
                        senseChanged += form.SenseChanged;
                        entryMerged += form.EntryMerged;
                        manifestStream.Add(form);
                    }

                    unmeasured.UnionWith(missingApproved.Where(measuredApprovedFolded.Contains));
                    if (unfinishedForms.Overlaps(unmeasured)) limitations.Add("form-unfinished");
                    if (identityUnavailableForms.Overlaps(unmeasured)) limitations.Add("reading-identity-unavailable");
                    if (unmeasured.Count > 0)
                        return CommandOutcome<ManifestWriteResult>.Refused(new Refusal(RefusalCodes.TrialCheckIncomplete, FailureReason.Refused,
                            $"{unmeasured.Count} forms were not measured on both sides or have no complete Reading identity " +
                            "(" + string.Join(", ", limitations) + "), so a manifest would not enumerate the whole delta."));

                    written = manifestStream.Commit();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return CommandOutcome<ManifestWriteResult>.Refused(new Refusal(RefusalCodes.TrialDeltaManifestUnwritable, FailureReason.InvalidArgument,
                        $"The manifests could not be written to '{manifestDirectory}': {exception.Message}"));
                }

                if (targets.AllAfterHaveBase && handle.Provenance.MeasuredFormsCount is { } totalForms &&
                    handle.Provenance.ParsedBeforeFormsCount is { } parsedBeforeForms)
                {
                    var extraMeasured = Math.Max(0, totalForms - measuredTotal);
                    var extraParsedBefore = Math.Clamp(parsedBeforeForms - parsedBeforeTotal, 0, extraMeasured);
                    measuredTotal += extraMeasured;
                    parsedBeforeTotal += extraParsedBefore;
                }

                var counts = new ReadingDeltaCounts(measuredTotal, parsedBeforeTotal, lost, gained, changed, doubled,
                    rejected, retiredReadings, addedReadings, unmeasured.Count, senseChanged)
                { NewCompetingParse = newCompetingParse, EntryMerged = entryMerged };
                return CommandOutcome<ManifestWriteResult>.Success(new ManifestWriteResult(handle, counts, written));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or
                UnauthorizedAccessException or JsonException or AssessmentExpiredException)
            {
                return Refused<ManifestWriteResult>(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, "The retained Trial evidence could not be read.");
            }
        });
    }

    private sealed record MeasureTargets(
        IReadOnlyList<ResolvedGateSet> DeclaredSets,
        JobFacts JobFacts,
        JobRecord? JobRecord,
        bool AllAfterHaveBase,
        List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> BeforePartitions,
        List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> AfterPartitions,
        Dictionary<string, HashSet<string>> TargetsByWs,
        Dictionary<(string? WritingSystem, string Word), string> CaseKeysByWsWord,
        HashSet<(string? WritingSystem, string Word)> NegativeByWsWord,
        IReadOnlySet<string> PartitionsWithDispatch,
        IReadOnlySet<(string? WritingSystem, string Form)> BeforeDispatched,
        IReadOnlyDictionary<string, TrialReviewObservation> BeforePartial,
        Dictionary<string, HashSet<string>> AskedIn);

    private static IEnumerable<ReadingDeltaForm> StreamWritingSystem(
        string wsKey,
        HashSet<string> formsSet,
        MeasureTargets targets,
        TrialHandle handle,
        ITrialEvidenceReader evidence,
        EntryMergeMap merges,
        string[] goldWords,
        StringComparer wordComparer,
        HashSet<string> approvedWords,
        bool useFastPath,
        HashSet<string> unmeasured,
        HashSet<string> unfinishedForms,
        HashSet<string> identityUnavailableForms,
        HashSet<string> measuredApprovedFolded,
        HashSet<string> missingApproved)
    {
        const int wordChunkSize = 512;
        if (formsSet.Count == 0) yield break;
        var ws = wsKey.Length == 0 ? null : wsKey;
        var hasExactDispatch = targets.PartitionsWithDispatch.Contains(wsKey);
        var wsMeasuredApproved = new HashSet<string>(wordComparer);
        var wsMissingApproved = new HashSet<string>(StringComparer.Ordinal);

        var sorted = new (string Normalized, string Raw)[formsSet.Count];
        var fill = 0;
        foreach (var raw in formsSet)
            sorted[fill++] = (raw.Normalize(NormalizationForm.FormC), raw);
        formsSet.Clear();
        Array.Sort(sorted, static (a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Normalized, b.Normalized);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Raw, b.Raw);
        });

        var beforeRaw = new Dictionary<(string? WritingSystem, string Word), WordLayers.RawRow>();
        var afterRaw = new Dictionary<(string? WritingSystem, string Word), WordLayers.RawRow>();
        var beforeWords = new Dictionary<(string? WritingSystem, string Word), AssessedWord>();
        var afterWords = new Dictionary<(string? WritingSystem, string Word), AssessedWord>();
        var chunkSet = new HashSet<string>(StringComparer.Ordinal);
        var toDecode = new List<string>();
        var toDecodeSet = new HashSet<string>(StringComparer.Ordinal);
        var chunkInputs = new List<ReadingDeltaInput>();
        var chunkOutput = new List<ReadingDeltaForm>();

        var cursor = 0;
        while (cursor < sorted.Length)
        {
            // Keep all raw spellings sharing the same NFC normalized spelling inside the same chunk.
            var chunkEnd = cursor;
            while (chunkEnd < sorted.Length && (chunkEnd == cursor || chunkEnd - cursor < wordChunkSize))
            {
                var norm = sorted[chunkEnd].Normalized;
                while (chunkEnd < sorted.Length && string.Equals(sorted[chunkEnd].Normalized, norm, StringComparison.Ordinal))
                    chunkEnd++;
            }

            chunkSet.Clear();
            toDecode.Clear();
            toDecodeSet.Clear();
            chunkInputs.Clear();
            chunkOutput.Clear();
            beforeRaw.Clear();
            afterRaw.Clear();
            beforeWords.Clear();
            afterWords.Clear();

            for (var i = cursor; i < chunkEnd; i++)
                chunkSet.Add(sorted[i].Raw);

            if (useFastPath)
            {
                evidence.LoadRawRows(TrialEvidenceSide.Before,
                    partitionWs => (partitionWs ?? "") == wsKey ? chunkSet : null, beforeRaw);
                evidence.LoadRawRows(TrialEvidenceSide.After,
                    partitionWs => (partitionWs ?? "") == wsKey ? chunkSet : null, afterRaw);
            }

            var groupStart = cursor;
            while (groupStart < chunkEnd)
            {
                var normalized = sorted[groupStart].Normalized;
                var groupEnd = groupStart + 1;
                while (groupEnd < chunkEnd && string.Equals(sorted[groupEnd].Normalized, normalized, StringComparison.Ordinal))
                    groupEnd++;

                var needDecode = !useFastPath;
                if (useFastPath)
                {
                    for (var i = groupStart; i < groupEnd; i++)
                    {
                        var form = sorted[i].Raw;
                        if (targets.AskedIn.TryGetValue(form, out var systems) && !systems.Contains(wsKey)) continue;
                        var hasPartial = targets.CaseKeysByWsWord.TryGetValue((ws, form), out var partialKey) &&
                            targets.BeforePartial.ContainsKey(partialKey);
                        if (hasPartial) { needDecode = true; break; }
                        var hasBefore = beforeRaw.TryGetValue((ws, form), out var bRow);
                        var hasAfter = afterRaw.TryGetValue((ws, form), out var aRow);
                        if ((hasBefore && bRow.HasWhole) || (hasAfter && aRow.HasWhole)) { needDecode = true; break; }
                        var bDispatched = hasExactDispatch
                            ? targets.BeforeDispatched.Contains((ws, form)) || (hasBefore && bRow.HasMorphology && handle.Provenance.BeforeAssessmentIds.Count > 0)
                            : hasBefore;
                        var aDispatched = hasAfter;
                        if (!bDispatched || !hasBefore || !aDispatched || !hasAfter || !bRow.IsComplete || !aRow.IsComplete) continue;
                        var sameReadings = bRow.LayerId == aRow.LayerId ||
                            (bRow.IsInventoryRejected == aRow.IsInventoryRejected &&
                             bRow.Readings.AsSpan().SequenceEqual(aRow.Readings));
                        if (!sameReadings) { needDecode = true; break; }
                    }
                }

                if (needDecode)
                {
                    for (var i = groupStart; i < groupEnd; i++)
                    {
                        var form = sorted[i].Raw;
                        if (targets.AskedIn.TryGetValue(form, out var systems) && !systems.Contains(wsKey)) continue;
                        toDecode.Add(form);
                        toDecodeSet.Add(form);
                    }
                }
                else
                {
                    var anyMeasured = false;
                    var anyUnjudged = false;
                    var anyUnfinished = false;
                    var anyIdentityUnavailable = false;
                    var anyMissing = false;
                    for (var i = groupStart; i < groupEnd; i++)
                    {
                        var form = sorted[i].Raw;
                        if (targets.AskedIn.TryGetValue(form, out var systems) && !systems.Contains(wsKey)) continue;
                        var hasBefore = beforeRaw.TryGetValue((ws, form), out var bRow);
                        var hasAfter = afterRaw.TryGetValue((ws, form), out var aRow);
                        var bDispatched = hasExactDispatch
                            ? targets.BeforeDispatched.Contains((ws, form)) || (hasBefore && bRow.HasMorphology && handle.Provenance.BeforeAssessmentIds.Count > 0)
                            : hasBefore;
                        var aDispatched = hasAfter;
                        if (!bDispatched && !aDispatched)
                        {
                            if (approvedWords.Contains(normalized) && targets.CaseKeysByWsWord.ContainsKey((ws, form)))
                                anyMissing = true;
                            continue;
                        }
                        if (!bDispatched || !hasBefore || !aDispatched || !hasAfter || !bRow.IsComplete || !aRow.IsComplete)
                        {
                            anyUnjudged = true;
                            anyUnfinished = true;
                            continue;
                        }
                        var (counted, hasUnidentified) = WordLayers.InspectReadings(bRow.Readings);
                        if (hasUnidentified)
                        {
                            anyUnjudged = true;
                            anyIdentityUnavailable = true;
                            continue;
                        }
                        if (anyMeasured) continue;
                        anyMeasured = true;
                        var caseKey = targets.CaseKeysByWsWord.TryGetValue((ws, form), out var ck)
                            ? ck
                            : bRow.LowercaseOf is { } orig && targets.CaseKeysByWsWord.TryGetValue((ws, orig), out var origCk)
                                ? origCk
                                : aRow.LowercaseOf is { } aOrig && targets.CaseKeysByWsWord.TryGetValue((ws, aOrig), out var aOrigCk)
                                    ? aOrigCk
                                    : "case:" + wsKey + ":" + form;
                        chunkOutput.Add(new ReadingDeltaForm(normalized, caseKey, counted, counted, [], [], EmptyClasses, []));
                        if (approvedWords.Contains(normalized)) wsMeasuredApproved.Add(normalized);
                    }
                    if (!anyMeasured)
                    {
                        if (anyUnjudged)
                        {
                            unmeasured.Add(normalized);
                            if (anyUnfinished) unfinishedForms.Add(normalized);
                            if (anyIdentityUnavailable) identityUnavailableForms.Add(normalized);
                        }
                        if (anyMissing) wsMissingApproved.Add(normalized);
                    }
                }

                groupStart = groupEnd;
            }

            if (toDecode.Count > 0)
            {
                evidence.LoadWords(TrialEvidenceSide.Before,
                    partitionWs => (partitionWs ?? "") == wsKey ? toDecodeSet : null, beforeWords);
                evidence.LoadWords(TrialEvidenceSide.After,
                    partitionWs => (partitionWs ?? "") == wsKey ? toDecodeSet : null, afterWords);

                var groupIdx = 0;
                while (groupIdx < toDecode.Count)
                {
                    var normalized = toDecode[groupIdx].Normalize(NormalizationForm.FormC);
                    var anyMeasured = false;
                    var anyUnjudged = false;
                    var anyUnfinished = false;
                    var anyIdentityUnavailable = false;
                    var anyMissing = false;
                    while (groupIdx < toDecode.Count &&
                        string.Equals(toDecode[groupIdx].Normalize(NormalizationForm.FormC), normalized, StringComparison.Ordinal))
                    {
                        var form = toDecode[groupIdx++];
                        beforeWords.TryGetValue((ws, form), out var bWord);
                        if (targets.CaseKeysByWsWord.TryGetValue((ws, form), out var partialKey) &&
                            targets.BeforePartial.TryGetValue(partialKey, out var partialObs) &&
                            TrialReviewEvidence.ResolvePartialWord(partialObs, form) is { } partialWord &&
                            TrialReviewEvidence.OutranksWord(partialWord, bWord))
                        {
                            bWord = partialWord;
                        }
                        var bDispatched = hasExactDispatch
                            ? targets.BeforeDispatched.Contains((ws, form)) || (bWord?.Morphology is not null && handle.Provenance.BeforeAssessmentIds.Count > 0)
                            : bWord is not null;
                        afterWords.TryGetValue((ws, form), out var aWord);
                        var aDispatched = aWord is not null;

                        if (!bDispatched && !aDispatched)
                        {
                            if (approvedWords.Contains(normalized) && targets.CaseKeysByWsWord.ContainsKey((ws, form)))
                                anyMissing = true;
                            continue;
                        }
                        if (!bDispatched || !TrialReviewEvidence.IsWordComplete(bWord) || !aDispatched || !TrialReviewEvidence.IsWordComplete(aWord))
                        {
                            anyUnjudged = true;
                            anyUnfinished = true;
                            continue;
                        }
                        if (!TrialReviewEvidence.TryReadLexiconReadings(bWord?.Morphology, out var oldReadings) ||
                            !TrialReviewEvidence.TryReadLexiconReadings(aWord?.Morphology, out var currentReadings))
                        {
                            anyUnjudged = true;
                            anyIdentityUnavailable = true;
                            continue;
                        }
                        if (anyMeasured) continue;
                        anyMeasured = true;
                        var caseKey = targets.CaseKeysByWsWord.TryGetValue((ws, form), out var ck)
                            ? ck
                            : bWord!.LowercaseOf is { } orig && targets.CaseKeysByWsWord.TryGetValue((ws, orig), out var origCk)
                                ? origCk
                                : aWord!.LowercaseOf is { } aOrig && targets.CaseKeysByWsWord.TryGetValue((ws, aOrig), out var aOrigCk)
                                    ? aOrigCk
                                    : "case:" + wsKey + ":" + form;
                        var isNegative = targets.NegativeByWsWord.Contains((ws, form)) ||
                            (bWord!.LowercaseOf is { } bOrig && targets.NegativeByWsWord.Contains((ws, bOrig))) ||
                            (aWord!.LowercaseOf is { } aOrig2 && targets.NegativeByWsWord.Contains((ws, aOrig2)));
                        chunkInputs.Add(new ReadingDeltaInput(normalized, caseKey, isNegative, oldReadings, currentReadings));
                        if (approvedWords.Contains(normalized)) wsMeasuredApproved.Add(normalized);
                    }
                    if (!anyMeasured)
                    {
                        if (anyUnjudged)
                        {
                            unmeasured.Add(normalized);
                            if (anyUnfinished) unfinishedForms.Add(normalized);
                            if (anyIdentityUnavailable) identityUnavailableForms.Add(normalized);
                        }
                        if (anyMissing) wsMissingApproved.Add(normalized);
                    }
                }

                if (chunkInputs.Count > 0)
                {
                    var computed = ReadingDeltaBuilder.MarkCompetingParses(
                        ReadingDeltaBuilder.Compute(chunkInputs, merges), goldWords, wordComparer);
                    for (var i = 0; i < computed.Count; i++)
                    {
                        // Manifests and counts never inspect BeforeReadings/AfterReadings after MarkCompetingParses.
                        var form = computed[i];
                        chunkOutput.Add(form.BeforeReadings.Count == 0 && form.AfterReadings.Count == 0
                            ? form
                            : form with { BeforeReadings = [], AfterReadings = [] });
                    }
                }
            }

            if (chunkOutput.Count > 1)
                chunkOutput.Sort(static (a, b) => string.CompareOrdinal(a.Word, b.Word));
            for (var i = 0; i < chunkOutput.Count; i++)
                yield return chunkOutput[i];

            cursor = chunkEnd;
        }

        // Per-WS coverage matching Measure: a case variant measured here covers this WS.
        missingApproved.UnionWith(wsMissingApproved.Where(word => !wsMeasuredApproved.Contains(word)));
        measuredApprovedFolded.UnionWith(wsMeasuredApproved);
    }

    private static IEnumerable<ReadingDeltaForm> MergeSortedForms(IReadOnlyList<IEnumerable<ReadingDeltaForm>> streams)
    {
        var enumerators = new List<IEnumerator<ReadingDeltaForm>>(streams.Count);
        try
        {
            var queue = new PriorityQueue<int, string>(streams.Count, StringComparer.Ordinal);
            for (var i = 0; i < streams.Count; i++)
            {
                var enumerator = streams[i].GetEnumerator();
                enumerators.Add(enumerator);
                if (enumerator.MoveNext()) queue.Enqueue(i, enumerator.Current.Word);
            }
            var sameWord = new List<ReadingDeltaForm>(streams.Count);
            while (queue.TryDequeue(out var firstIndex, out var word))
            {
                sameWord.Clear();
                sameWord.Add(enumerators[firstIndex].Current);
                if (enumerators[firstIndex].MoveNext()) queue.Enqueue(firstIndex, enumerators[firstIndex].Current.Word);
                while (queue.TryPeek(out _, out var nextWord) && string.Equals(nextWord, word, StringComparison.Ordinal))
                {
                    var idx = queue.Dequeue();
                    sameWord.Add(enumerators[idx].Current);
                    if (enumerators[idx].MoveNext()) queue.Enqueue(idx, enumerators[idx].Current.Word);
                }
                yield return sameWord.Count == 1 ? sameWord[0] : SharedSpelling.JoinOne([.. sameWord]);
            }
        }
        finally
        {
            foreach (var enumerator in enumerators) enumerator.Dispose();
        }
    }

    internal sealed record MeasureInputs(
        IReadOnlyList<ResolvedGateSet> DeclaredSets,
        JobFacts JobFacts,
        TrialJobInput? JobInput,
        JobRecord? JobRecord,
        EntryMergeMap Merges,
        Func<(SIL.Motif.Host.Gdr.GuidePatternMatcher? Patterns, bool Failed)>? OpenPatterns = null,
        Func<IReadOnlyList<ReadingDeltaForm>, SIL.Motif.Host.Gdr.GuidePatternMatcher?, bool, AmbiguityPatternCover.Marked>? MarkPatterns = null,
        SortedSet<string>? InitialLimitations = null);

    private static (MeasureTargets Targets, ITrialEvidenceReader Evidence) PrepareTargets(MotifDatabase database,
        TrialHandle handle, IReadOnlySet<string>? extraWords, bool includeJobFacts = true)
    {
        var (declaredSets, _) = TrialCoverage.Resolve(database, database.Project);
        var jobFacts = includeJobFacts ? JobDeclarations(database, handle) : new JobFacts([], [], []);
        var jobRecord = new JobRepository(database).Get(handle.JobId);
        var input = jobRecord is null ? null : TrialJobInput.Parse(jobRecord.InputJson);
        var completion = jobRecord is null || string.IsNullOrWhiteSpace(jobRecord.ResultJson)
            ? null
            : TrialJobHandler.TryParseCompletionReview(jobRecord.ResultJson);
        var evidence = StoreTrialEvidenceReader.Open(database, handle.ReportId, input, completion, handle.Provenance);
        var targets = PrepareTargets(evidence, handle, input, declaredSets, jobFacts, jobRecord, extraWords);
        return (targets, evidence);
    }

    private static MeasureTargets PrepareTargets(
        ITrialEvidenceReader evidence,
        TrialHandle handle,
        TrialJobInput? input,
        IReadOnlyList<ResolvedGateSet> declaredSets,
        JobFacts jobFacts,
        JobRecord? jobRecord,
        IReadOnlySet<string>? extraWords)
    {
        var beforePartitions = evidence.BeforePartitions as List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>
            ?? [.. evidence.BeforePartitions];
        var afterPartitions = evidence.AfterPartitions as List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>
            ?? [.. evidence.AfterPartitions];

        var targetsByWs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void AddTarget(string? ws, string word)
        {
            var key = ws ?? "";
            if (!targetsByWs.TryGetValue(key, out var set)) targetsByWs[key] = set = new(StringComparer.Ordinal);
            set.Add(word);
        }

        var allAfterHaveBase = afterPartitions.Count > 0;
        var deferredRemoved = new List<(string? WritingSystem, string Word)>();
        foreach (var (ws, ids) in afterPartitions)
        {
            foreach (var id in ids)
            {
                var own = evidence.ReadOwnDeltaWords(id);
                if (own.BaseAssessmentId is null) allAfterHaveBase = false;
                foreach (var w in own.ChangedWords)
                    AddTarget(ws, w);
                foreach (var w in own.RemovedWords)
                    deferredRemoved.Add((ws, w));
            }
        }

        // Only expand after-side lowercase pairs up front; ReadLowercaseMappingsByPartition keeps only in-scope pairs.
        var beforeLowercase = evidence.ReadBeforeLowercase();
        var afterLowercase = evidence.ReadAfterLowercase();
        foreach (var ((ws, orig), lowers) in afterLowercase)
        {
            AddTarget(ws, orig);
            foreach (var l in lowers) AddTarget(ws, l);
        }

        var caseKeysByWsWord = new Dictionary<(string? WritingSystem, string Word), string>();
        var negativeByWsWord = new HashSet<(string? WritingSystem, string Word)>();
        var storedCaseKeys = new HashSet<string>(StringComparer.Ordinal);
        var caseRowsFound = evidence.ReadReportCases(row =>
        {
            storedCaseKeys.Add(row.CaseKey);
            caseKeysByWsWord.TryAdd((row.WritingSystemId, row.Word), row.CaseKey);
            if (row.IsNegative) negativeByWsWord.Add((row.WritingSystemId, row.Word));
            AddTarget(row.WritingSystemId, row.Word);
        });

        // Load ReviewInputArtifact when detail is absent, After lacks a base, or screened lowercase needs origins.
        ReviewInputArtifact? artifact = null;
        // Unchanged cases of words with no writing system are not stored, yet this read still covers each word.
        if (evidence.HoldsSparseDetail && input?.ReviewInputs is { } frozen)
        {
            artifact = evidence.ReadInputArtifact(frozen);
            if (artifact is not null)
            {
                foreach (var item in artifact.Inputs.Cases)
                {
                    if (!string.IsNullOrWhiteSpace(item.WritingSystemId) || storedCaseKeys.Contains(item.CaseKey)) continue;
                    var key = (item.WritingSystemId, item.Word);
                    // One spelling keeps its lowest case key, as it does when every case is read from the report.
                    if (!caseKeysByWsWord.TryGetValue(key, out var held) || string.CompareOrdinal(item.CaseKey, held) < 0)
                        caseKeysByWsWord[key] = item.CaseKey;
                    caseRowsFound = true;
                    AddTarget(item.WritingSystemId, item.Word);
                }
            }
        }
        var loadForScreenedLowercase = caseRowsFound && allAfterHaveBase && input?.Affected is not null && beforeLowercase.Count > 0;
        if ((!caseRowsFound || !allAfterHaveBase || loadForScreenedLowercase || extraWords is { Count: > 0 }) &&
            input?.ReviewInputs is { } reference)
        {
            artifact ??= evidence.ReadInputArtifact(reference);
            if (artifact is not null)
            {
                foreach (var item in artifact.Inputs.Cases)
                {
                    caseKeysByWsWord.TryAdd((item.WritingSystemId, item.Word), item.CaseKey);
                    if (item.Memberships.Any(m => m.Role == "negative"))
                        negativeByWsWord.Add((item.WritingSystemId, item.Word));
                    if (!allAfterHaveBase) AddTarget(item.WritingSystemId, item.Word);
                    if (artifact.BeforeExpansionForms?.TryGetValue(item.CaseKey, out var bExp) == true)
                        AddTarget(item.WritingSystemId, bExp);
                }
            }
        }
        else if (!allAfterHaveBase && !caseRowsFound && targetsByWs.Count == 0)
        {
            // Fallback: unpartitioned incomplete rows without ReviewInputs
            allAfterHaveBase = false;
        }

        if (extraWords is { Count: > 0 })
        {
            var allWsKeys = targetsByWs.Keys
                .Concat(beforePartitions.Select(p => p.WritingSystemId ?? ""))
                .Concat(afterPartitions.Select(p => p.WritingSystemId ?? ""))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (allWsKeys.Length == 0) allWsKeys = [""];
            foreach (var wsKey in allWsKeys)
            {
                var ws = wsKey.Length == 0 ? null : wsKey;
                foreach (var w in extraWords)
                {
                    AddTarget(ws, w);
                    var lower = w.ToLowerInvariant();
                    if (!string.Equals(lower, w, StringComparison.Ordinal)) AddTarget(ws, lower);
                }
            }
        }

        var partitionsWithDispatch = evidence.PartitionsWithBeforeDispatch;
        var beforeDispatched = evidence.BeforeDispatched;
        var beforePartial = evidence.BeforePartial;

        // Include dropped Baseline words only when the Trial was not intentionally screened to a subset.
        if (input?.Affected is null)
            foreach (var (ws, w) in deferredRemoved)
                AddTarget(ws, w);

        // Expand before-side lowercase pairs strictly one-way (orig -> lowers) when orig is in Trial scope.
        var expandedBeforeLowercase = new HashSet<(string? WritingSystem, string Word)>();
        foreach (var ((ws, orig), lowers) in beforeLowercase)
        {
            var wsKey = ws ?? "";
            targetsByWs.TryGetValue(wsKey, out var set);
            var inScope = (set is not null && set.Contains(orig))
                || caseKeysByWsWord.ContainsKey((ws, orig));
            if (!inScope) continue;
            AddTarget(ws, orig);
            expandedBeforeLowercase.Add((ws, orig));
            foreach (var l in lowers)
            {
                AddTarget(ws, l);
                expandedBeforeLowercase.Add((ws, l));
            }
        }

        // When detail is evicted, load any incomplete words from Before assessments inside the Trial scope.
        if (!caseRowsFound && allAfterHaveBase)
        {
            foreach (var (ws, bIds) in beforePartitions)
                foreach (var bId in bIds)
                    foreach (var w in evidence.ReadOwnIncompleteWords(bId))
                        if (input?.Affected is null ||
                            caseKeysByWsWord.ContainsKey((ws, w)) ||
                            expandedBeforeLowercase.Contains((ws, w)))
                            AddTarget(ws, w);
        }

        // A reused Assessment is read whole, so one writing system's side can hold a word only another was asked about.
        var askedIn = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (Math.Max(beforePartitions.Count, afterPartitions.Count) > 1 && input?.ReviewInputs is { } planned)
        {
            artifact ??= evidence.ReadInputArtifact(planned);
            if (artifact is not null)
            {
                void Ask(string? ws, string form)
                {
                    if (!askedIn.TryGetValue(form, out var systems)) askedIn[form] = systems = new(StringComparer.Ordinal);
                    systems.Add(ws ?? "");
                }
                foreach (var item in artifact.Inputs.Cases)
                {
                    Ask(item.WritingSystemId, item.Word);
                    if (artifact.BeforeExpansionForms?.TryGetValue(item.CaseKey, out var expansion) == true)
                        Ask(item.WritingSystemId, expansion);
                }
                foreach (var ((ws, orig), lowers) in beforeLowercase.Concat(afterLowercase))
                    if (askedIn.TryGetValue(orig, out var systems) && systems.Contains(ws ?? ""))
                        foreach (var lower in lowers) Ask(ws, lower);
            }
        }

        return new MeasureTargets(declaredSets, jobFacts, jobRecord, allAfterHaveBase,
            beforePartitions, afterPartitions, targetsByWs, caseKeysByWsWord, negativeByWsWord,
            partitionsWithDispatch, beforeDispatched, beforePartial, askedIn);
    }

    private static Measured Measure(MotifDatabase database, TrialHandle handle, ManifestOptions options, bool patterns = true,
        IReadOnlySet<string>? extraWords = null, bool changedOnly = false)
    {
        var (declaredSets, _) = TrialCoverage.Resolve(database, database.Project);
        var jobFacts = JobDeclarations(database, handle);
        var jobRecord = new JobRepository(database).Get(handle.JobId);
        var input = jobRecord is null ? null : TrialJobInput.Parse(jobRecord.InputJson);
        var completion = jobRecord is null || string.IsNullOrWhiteSpace(jobRecord.ResultJson)
            ? null
            : TrialJobHandler.TryParseCompletionReview(jobRecord.ResultJson);
        var evidence = StoreTrialEvidenceReader.Open(database, handle.ReportId, input, completion, handle.Provenance);
        var limitations = new SortedSet<string>(StringComparer.Ordinal);
        var merges = EntryMerges(database, handle, limitations);
        var projectKey = jobRecord?.ProjectKey ?? "";
        var inputs = new MeasureInputs(declaredSets, jobFacts, input, jobRecord, merges,
            () => AmbiguityPatternCover.TryOpenPatterns(database, projectKey),
            (f, p, failed) => AmbiguityPatternCover.Mark(database, projectKey, f, p, failed),
            limitations);
        return Measure(evidence, handle, inputs, options, patterns, extraWords, changedOnly);
    }

    internal static Measured Measure(ITrialEvidenceReader evidence, TrialHandle handle, MeasureInputs inputs,
        ManifestOptions options, bool patterns = true, IReadOnlySet<string>? extraWords = null, bool changedOnly = false)
    {
        var targets = PrepareTargets(evidence, handle, inputs.JobInput, inputs.DeclaredSets,
            inputs.JobFacts, inputs.JobRecord, extraWords);
        var (declaredSets, jobFacts, _, allAfterHaveBase, _, _,
            targetsByWs, caseKeysByWsWord, negativeByWsWord, partitionsWithDispatch, beforeDispatched, beforePartial, askedIn) = targets;

        const int wordChunkSize = 1024;
        var limitations = inputs.InitialLimitations ?? new SortedSet<string>(StringComparer.Ordinal);
        var goldWords = declaredSets.Where(set => TrialCoverage.KindOf(set.Role) == "gold").SelectMany(set => set.Words).ToArray();
        var merges = inputs.Merges;
        var wordComparer = TrialCoverage.Comparer(options.KeepCase);
        var keepUnchangedForSharedSpelling = targetsByWs.Count > 1;
        var unmeasured = new HashSet<string>(StringComparer.Ordinal);
        var unfinishedForms = new HashSet<string>(StringComparer.Ordinal);
        var identityUnavailableForms = new HashSet<string>(StringComparer.Ordinal);
        var measuredWords = new HashSet<string>(StringComparer.Ordinal);

        var approvedWords = declaredSets.SelectMany(set => set.Words)
            .Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(wordComparer);
        var absent = new HashSet<string>(StringComparer.Ordinal);
        var perWritingSystem = new List<List<ReadingDeltaForm>>(targetsByWs.Count);
        var perWritingSystemKey = new List<string>(targetsByWs.Count);
        var stubLocations = keepUnchangedForSharedSpelling
            ? new Dictionary<(int WsIndex, string Normalized), (string Form, int Index)>()
            : null;
        var changedNormalized = keepUnchangedForSharedSpelling ? new HashSet<string>(StringComparer.Ordinal) : null;
        var computedForms = 0L;
        var computedParsedBefore = 0L;
        var useFastPath = evidence.SupportsRawRows && !ForceFullDecodeForTests.Value;

        var wsIndex = 0;
        foreach (var (wsKey, formsSet) in targetsByWs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var ws = wsKey.Length == 0 ? null : wsKey;
            var hasExactDispatch = partitionsWithDispatch.Contains(wsKey);
            var wsForms = new List<ReadingDeltaForm>();
            var wsMeasured = new HashSet<string>(StringComparer.Ordinal);
            var unjudged = new HashSet<string>(StringComparer.Ordinal);
            var missing = new List<string>();
            var orderedForms = formsSet.Order(StringComparer.Ordinal).ToArray();
            var beforeWords = new Dictionary<(string? WritingSystem, string Word), AssessedWord>();
            var afterWords = new Dictionary<(string? WritingSystem, string Word), AssessedWord>();
            var chunkInputs = new List<ReadingDeltaInput>(Math.Min(wordChunkSize, orderedForms.Length));

            void DecodeChunk(IReadOnlyList<string> formsToDecode)
            {
                for (var offset = 0; offset < formsToDecode.Count; offset += wordChunkSize)
                {
                    var count = Math.Min(wordChunkSize, formsToDecode.Count - offset);
                    var chunkSet = new HashSet<string>(count, StringComparer.Ordinal);
                    for (var i = 0; i < count; i++) chunkSet.Add(formsToDecode[offset + i]);
                    beforeWords.Clear();
                    afterWords.Clear();
                    chunkInputs.Clear();
                    evidence.LoadWords(TrialEvidenceSide.Before,
                        partitionWs => (partitionWs ?? "") == wsKey ? chunkSet : null, beforeWords);
                    evidence.LoadWords(TrialEvidenceSide.After,
                        partitionWs => (partitionWs ?? "") == wsKey ? chunkSet : null, afterWords);

                    for (var i = 0; i < count; i++)
                    {
                        var form = formsToDecode[offset + i];
                        if (askedIn.TryGetValue(form, out var systems) && !systems.Contains(wsKey)) continue;
                        beforeWords.TryGetValue((ws, form), out var bWord);
                        if (caseKeysByWsWord.TryGetValue((ws, form), out var partialKey) &&
                            beforePartial.TryGetValue(partialKey, out var partialObs) &&
                            TrialReviewEvidence.ResolvePartialWord(partialObs, form) is { } partialWord &&
                            TrialReviewEvidence.OutranksWord(partialWord, bWord))
                        {
                            bWord = partialWord;
                        }
                        var bDispatched = hasExactDispatch
                            ? beforeDispatched.Contains((ws, form)) || (bWord?.Morphology is not null && handle.Provenance.BeforeAssessmentIds.Count > 0)
                            : bWord is not null;

                        afterWords.TryGetValue((ws, form), out var aWord);
                        var aDispatched = aWord is not null;

                        var normalized = form.Normalize(NormalizationForm.FormC);
                        if (!bDispatched && !aDispatched)
                        {
                            // Only the report's own case says a writing system should hold the word; declared words are sought in all.
                            if (approvedWords.Contains(normalized) && caseKeysByWsWord.ContainsKey((ws, form))) missing.Add(normalized);
                            continue;
                        }

                        if (!bDispatched || !TrialReviewEvidence.IsWordComplete(bWord) || !aDispatched || !TrialReviewEvidence.IsWordComplete(aWord))
                        {
                            unjudged.Add(normalized);
                            unfinishedForms.Add(normalized);
                            continue;
                        }

                        if (!TrialReviewEvidence.TryReadLexiconReadings(bWord?.Morphology, out var oldReadings) ||
                            !TrialReviewEvidence.TryReadLexiconReadings(aWord?.Morphology, out var currentReadings))
                        {
                            unjudged.Add(normalized);
                            identityUnavailableForms.Add(normalized);
                            continue;
                        }

                        var caseKey = caseKeysByWsWord.TryGetValue((ws, form), out var ck)
                            ? ck
                            : bWord!.LowercaseOf is { } orig && caseKeysByWsWord.TryGetValue((ws, orig), out var origCk)
                                ? origCk
                                : aWord!.LowercaseOf is { } aOrig && caseKeysByWsWord.TryGetValue((ws, aOrig), out var aOrigCk)
                                    ? aOrigCk
                                    : "case:" + wsKey + ":" + form;
                        var isNegative = negativeByWsWord.Contains((ws, form)) ||
                            (bWord!.LowercaseOf is { } bOrig && negativeByWsWord.Contains((ws, bOrig))) ||
                            (aWord!.LowercaseOf is { } aOrig2 && negativeByWsWord.Contains((ws, aOrig2)));
                        chunkInputs.Add(new ReadingDeltaInput(normalized, caseKey, isNegative, oldReadings, currentReadings));
                    }

                    // Drop duplicate normalized spellings already seen in an earlier chunk of this writing system.
                    if (chunkInputs.Count == 0) continue;
                    var freshInputs = chunkInputs.Where(item => wsMeasured.Add(item.Word)).ToList();
                    if (freshInputs.Count == 0) continue;
                    var computed = ReadingDeltaBuilder.MarkCompetingParses(
                        ReadingDeltaBuilder.Compute(freshInputs, merges), goldWords, wordComparer);
                    foreach (var deltaForm in computed)
                    {
                        computedForms++;
                        if (deltaForm.BeforeCount > 0) computedParsedBefore++;
                        if (changedNormalized is not null && HasReadingDelta(deltaForm))
                            changedNormalized.Add(deltaForm.Word);
                        if (!changedOnly || keepUnchangedForSharedSpelling || HasReadingDelta(deltaForm))
                            wsForms.Add(deltaForm);
                    }
                }
            }

            if (useFastPath && orderedForms.Length > 0)
            {
                var beforeRaw = new Dictionary<(string? WritingSystem, string Word), WordLayers.RawRow>();
                var afterRaw = new Dictionary<(string? WritingSystem, string Word), WordLayers.RawRow>();
                evidence.LoadRawRows(TrialEvidenceSide.Before,
                    partitionWs => (partitionWs ?? "") == wsKey ? formsSet : null, beforeRaw);
                evidence.LoadRawRows(TrialEvidenceSide.After,
                    partitionWs => (partitionWs ?? "") == wsKey ? formsSet : null, afterRaw);

                // First identify every spelling that requires full decoding so duplicate NFC/NFD spellings stay in exact order.
                var toDecodeSet = new HashSet<string>(StringComparer.Ordinal);
                var toDecodeNormalized = new HashSet<string>(StringComparer.Ordinal);
                foreach (var form in orderedForms)
                {
                    if (askedIn.TryGetValue(form, out var systems) && !systems.Contains(wsKey)) continue;
                    var hasPartial = caseKeysByWsWord.TryGetValue((ws, form), out var partialKey) && beforePartial.ContainsKey(partialKey);
                    if (hasPartial)
                    {
                        toDecodeSet.Add(form);
                        toDecodeNormalized.Add(form.Normalize(NormalizationForm.FormC));
                        continue;
                    }
                    var hasBefore = beforeRaw.TryGetValue((ws, form), out var bRow);
                    var hasAfter = afterRaw.TryGetValue((ws, form), out var aRow);
                    if ((hasBefore && bRow.HasWhole) || (hasAfter && aRow.HasWhole))
                    {
                        toDecodeSet.Add(form);
                        toDecodeNormalized.Add(form.Normalize(NormalizationForm.FormC));
                        continue;
                    }
                    var bDispatched = hasExactDispatch
                        ? beforeDispatched.Contains((ws, form)) || (hasBefore && bRow.HasMorphology && handle.Provenance.BeforeAssessmentIds.Count > 0)
                        : hasBefore;
                    var aDispatched = hasAfter;
                    if (!bDispatched || !hasBefore || !aDispatched || !hasAfter || !bRow.IsComplete || !aRow.IsComplete) continue;
                    var sameReadings = bRow.LayerId == aRow.LayerId ||
                        (bRow.IsInventoryRejected == aRow.IsInventoryRejected &&
                         bRow.Readings.AsSpan().SequenceEqual(aRow.Readings));
                    if (!sameReadings)
                    {
                        toDecodeSet.Add(form);
                        toDecodeNormalized.Add(form.Normalize(NormalizationForm.FormC));
                    }
                }

                var toDecode = new List<string>(toDecodeSet.Count);
                foreach (var form in orderedForms)
                {
                    if (askedIn.TryGetValue(form, out var systems) && !systems.Contains(wsKey)) continue;
                    var normalized = form.Normalize(NormalizationForm.FormC);
                    if (toDecodeSet.Contains(form) || toDecodeNormalized.Contains(normalized))
                    {
                        toDecode.Add(form);
                        continue;
                    }
                    var hasBefore = beforeRaw.TryGetValue((ws, form), out var bRow);
                    var hasAfter = afterRaw.TryGetValue((ws, form), out var aRow);
                    var bDispatched = hasExactDispatch
                        ? beforeDispatched.Contains((ws, form)) || (hasBefore && bRow.HasMorphology && handle.Provenance.BeforeAssessmentIds.Count > 0)
                        : hasBefore;
                    var aDispatched = hasAfter;
                    if (!bDispatched && !aDispatched)
                    {
                        if (approvedWords.Contains(normalized) && caseKeysByWsWord.ContainsKey((ws, form))) missing.Add(normalized);
                        continue;
                    }
                    if (!bDispatched || !hasBefore || !aDispatched || !hasAfter || !bRow.IsComplete || !aRow.IsComplete)
                    {
                        unjudged.Add(normalized);
                        unfinishedForms.Add(normalized);
                        continue;
                    }
                    var (counted, hasUnidentified) = WordLayers.InspectReadings(bRow.Readings);
                    if (hasUnidentified)
                    {
                        unjudged.Add(normalized);
                        identityUnavailableForms.Add(normalized);
                        continue;
                    }
                    if (!wsMeasured.Add(normalized)) continue;
                    computedForms++;
                    if (counted > 0) computedParsedBefore++;
                    if (!changedOnly || keepUnchangedForSharedSpelling)
                    {
                        var caseKey = caseKeysByWsWord.TryGetValue((ws, form), out var ck)
                            ? ck
                            : bRow.LowercaseOf is { } orig && caseKeysByWsWord.TryGetValue((ws, orig), out var origCk)
                                ? origCk
                                : aRow.LowercaseOf is { } aOrig && caseKeysByWsWord.TryGetValue((ws, aOrig), out var aOrigCk)
                                    ? aOrigCk
                                    : "case:" + wsKey + ":" + form;
                        // Unchanged stubs omit BeforeReadings, AfterReadings, and EntryMerges unless hydrated below.
                        var stub = new ReadingDeltaForm(normalized, caseKey, counted, counted, [], [], EmptyClasses, []);
                        var idx = wsForms.Count;
                        wsForms.Add(stub);
                        if (stubLocations is not null && keepUnchangedForSharedSpelling)
                            stubLocations[(wsIndex, normalized)] = (form, idx);
                    }
                }

                if (toDecode.Count > 0)
                    DecodeChunk(toDecode);
            }
            else
            {
                // Compare in bounded chunks so large Trials never hold both sides' full word tables in memory.
                DecodeChunk(orderedForms);
            }

            // Another spelling of this writing system may cover a word; another writing system never does.
            unjudged.ExceptWith(wsMeasured);
            unmeasured.UnionWith(unjudged);
            var covered = wsMeasured.ToHashSet(wordComparer);
            absent.UnionWith(missing.Where(word => !covered.Contains(word)));
            measuredWords.UnionWith(wsMeasured);
            perWritingSystem.Add(wsForms);
            perWritingSystemKey.Add(wsKey);
            wsIndex++;
        }

        // Decode unchanged stubs only for shared spellings changed elsewhere.
        void HydrateStubs(Dictionary<int, List<(string Form, string Normalized, int Index)>> requests)
        {
            var beforeWords = new Dictionary<(string? WritingSystem, string Word), AssessedWord>();
            var afterWords = new Dictionary<(string? WritingSystem, string Word), AssessedWord>();
            foreach (var (idxWs, items) in requests)
            {
                var wsKey = perWritingSystemKey[idxWs];
                var ws = wsKey.Length == 0 ? null : wsKey;
                var wsForms = perWritingSystem[idxWs];
                var formSet = items.Select(item => item.Form).ToHashSet(StringComparer.Ordinal);
                beforeWords.Clear();
                afterWords.Clear();
                evidence.LoadWords(TrialEvidenceSide.Before,
                    partitionWs => (partitionWs ?? "") == wsKey ? formSet : null, beforeWords);
                evidence.LoadWords(TrialEvidenceSide.After,
                    partitionWs => (partitionWs ?? "") == wsKey ? formSet : null, afterWords);
                foreach (var (form, normalized, formIdx) in items)
                {
                    if (!beforeWords.TryGetValue((ws, form), out var bWord) || !afterWords.TryGetValue((ws, form), out var aWord)) continue;
                    if (!TrialReviewEvidence.TryReadLexiconReadings(bWord.Morphology, out var oldReadings) ||
                        !TrialReviewEvidence.TryReadLexiconReadings(aWord.Morphology, out var currentReadings)) continue;
                    var existing = wsForms[formIdx];
                    var isNegative = negativeByWsWord.Contains((ws, form)) ||
                        (bWord.LowercaseOf is { } bOrig && negativeByWsWord.Contains((ws, bOrig))) ||
                        (aWord.LowercaseOf is { } aOrig2 && negativeByWsWord.Contains((ws, aOrig2)));
                    var computed = ReadingDeltaBuilder.Compute(
                        [new ReadingDeltaInput(normalized, existing.CaseKey, isNegative, oldReadings, currentReadings)], merges);
                    if (computed.Count == 1)
                        wsForms[formIdx] = computed[0];
                }
            }
        }

        var hydrated = new HashSet<(int WsIndex, int Index)>();
        var hydrateRequests = new Dictionary<int, List<(string Form, string Normalized, int Index)>>();
        void QueueHydrate(int wsIdx, string form, string normalized, int formIdx)
        {
            if (!hydrated.Add((wsIdx, formIdx))) return;
            if (!hydrateRequests.TryGetValue(wsIdx, out var list)) hydrateRequests[wsIdx] = list = [];
            list.Add((form, normalized, formIdx));
        }

        if (keepUnchangedForSharedSpelling && changedNormalized is { Count: > 0 } && stubLocations is not null)
        {
            for (var i = 0; i < perWritingSystem.Count; i++)
                foreach (var word in changedNormalized)
                    if (stubLocations.TryGetValue((i, word), out var loc))
                        QueueHydrate(i, loc.Form, word, loc.Index);
        }

        // Fold case as coverage does: another writing system's spelling must not measure this one's word.
        var measuredFolded = measuredWords.ToHashSet(wordComparer);
        unmeasured.UnionWith(absent.Where(measuredFolded.Contains));
        if (unfinishedForms.Overlaps(unmeasured)) limitations.Add("form-unfinished");
        if (identityUnavailableForms.Overlaps(unmeasured)) limitations.Add("reading-identity-unavailable");

        // The Baseline opens for pattern cover once per read, and only when a doubled or competing candidate exists.
        (SIL.Motif.Host.Gdr.GuidePatternMatcher? Patterns, bool Failed) openedPatterns = (null, false);
        var hasPatternCandidates = patterns && perWritingSystem.Any(side => side.Any(form =>
            form.Classes.Contains(ReadingDeltaClasses.Doubled) || form.Classes.Contains(ReadingDeltaClasses.NewCompetingParse)));
        if (hasPatternCandidates && inputs.MarkPatterns is { } markPatterns)
        {
            openedPatterns = inputs.OpenPatterns?.Invoke() ?? (null, false);
        }
        if (hydrateRequests.Count > 0) HydrateStubs(hydrateRequests);

        IReadOnlyList<ReadingDeltaForm> forms = [.. perWritingSystem.SelectMany(side => side)];
        if (hasPatternCandidates && inputs.MarkPatterns is { } mark)
        {
            var marked = mark(forms, openedPatterns.Patterns, openedPatterns.Failed);
            forms = marked.Forms;
            if (marked.Limitation is not null) limitations.Add(marked.Limitation);
        }

        forms = SharedSpelling.Join(forms);

        var retainedWhole = !changedOnly || keepUnchangedForSharedSpelling;
        var measuredTotal = retainedWhole ? forms.Count : computedForms;
        var parsedBeforeTotal = retainedWhole ? forms.Count(form => form.BeforeCount > 0) : computedParsedBefore;
        if (allAfterHaveBase && handle.Provenance.MeasuredFormsCount is { } totalForms &&
            handle.Provenance.ParsedBeforeFormsCount is { } parsedBeforeForms)
        {
            var extraMeasured = Math.Max(0, totalForms - measuredTotal);
            var extraParsedBefore = Math.Clamp(parsedBeforeForms - parsedBeforeTotal, 0, extraMeasured);
            measuredTotal += extraMeasured;
            parsedBeforeTotal += extraParsedBefore;
        }

        var counts = new ReadingDeltaCounts(measuredTotal, parsedBeforeTotal,
            Count(forms, ReadingDeltaClasses.Lost), Count(forms, ReadingDeltaClasses.Gained),
            Count(forms, ReadingDeltaClasses.Changed), Count(forms, ReadingDeltaClasses.Doubled),
            Count(forms, ReadingDeltaClasses.Rejected), forms.Sum(form => form.Retired.Sum(item => item.Count)),
            forms.Sum(form => form.Added.Sum(item => item.Count)), unmeasured.Count, forms.Sum(form => form.SenseChanged))
        { NewCompetingParse = Count(forms, ReadingDeltaClasses.NewCompetingParse), EntryMerged = forms.Sum(form => form.EntryMerged) };
        return new Measured(unmeasured, limitations, measuredWords, declaredSets, jobFacts, forms, counts);
    }

    private static bool HasReadingDelta(ReadingDeltaForm form) =>
        form.Classes.Count > 0 || form.Retired.Count > 0 || form.Added.Count > 0 ||
        form.SenseChanges is { Count: > 0 } || form.EntryMerged > 0;

    internal static bool? ReadComparisonComplete(string projectPath, string reportId)
    {
        var flag = ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<ComparisonFlag>.Success(new ComparisonFlag(null)),
            (database, _) => CommandOutcome<ComparisonFlag>.Success(new ComparisonFlag(
                new ReviewReportRepository(database).ReadManifest(new ReviewReportId(reportId))?.Provenance?.ComparisonComplete)));
        return flag.Succeeded ? flag.Value!.Complete : null;
    }

    private sealed record ComparisonFlag(bool? Complete);

    internal static IReadOnlySet<string>? CollectTargetWords(MotifDatabase database, TrialHandle handle,
        string? manifestDirectory)
    {
        if (manifestDirectory is null) return null;
        var words = new HashSet<string>(StringComparer.Ordinal);
        void AddWord(string word)
        {
            if (string.IsNullOrEmpty(word)) return;
            words.Add(word);
            words.Add(word.Normalize(NormalizationForm.FormC));
            words.Add(word.Normalize(NormalizationForm.FormD));
        }
        var (declaredSets, _) = TrialCoverage.Resolve(database, database.Project);
        foreach (var set in declaredSets)
            foreach (var w in set.Words) AddWord(w);
        var jobFacts = JobDeclarations(database, handle);
        foreach (var w in jobFacts.IntendedLosses) AddWord(w);
        foreach (var w in jobFacts.GoldDoubled) AddWord(w.Split('\t', 2)[0].Trim());
        foreach (var w in jobFacts.GainTargets) AddWord(w);
        return words;
    }

    private static CommandOutcome<ReadingDelta> Build(MotifDatabase database, TrialHandle handle,
        ReadTrialDeltaRequest request, IReadOnlyList<string> classes, string? manifestDirectory, ManifestOptions options,
        IReadingCauseSource? causes)
    {
        var extraWords = CollectTargetWords(database, handle, manifestDirectory);
        var measured = Measure(database, handle, options, patterns: true, extraWords);
        var (unmeasured, limitations, _, _, job, forms, counts) = measured.Parts();
        var grouped = request.GroupBy is not null;
        // One alias table names the created ids in every row kind and in the manifests.
        var (aliases, aliasRefusal) = manifestDirectory is not null
            ? Aliases(database, handle, request, options)
            : (null, null);
        if (aliasRefusal is not null) return aliasRefusal;
        var shown = classes.Distinct(StringComparer.Ordinal).Select(name =>
        {
            var members = forms.Where(form => form.Classes.Contains(name)).ToArray();
            var rows = grouped ? [] : members.Skip(request.CursorOffset()).Take(request.Limit).Select(form => Row(form, aliases)).ToArray();
            return new ReadingDeltaClass(name, members.Length, rows,
                grouped ? null : ResultPaging.NextCursor(request.CursorOffset(), rows.Length, members.Length));
        }).ToArray();
        ReadingDeltaGroups? groups = null;
        if (grouped)
        {
            var source = causes ?? BaselineCauseSource.Open(database,
                new JobRepository(database).Get(handle.JobId)?.ProjectKey ?? "");
            try
            {
                if (request.GroupBy == ReadingDeltaGroupings.Slot && !source.CanNameSlots)
                    return CommandOutcome<ReadingDelta>.Refused(new Refusal(RefusalCodes.TrialDeltaGroupUnsupported, FailureReason.Refused,
                        "Slots are read from the current Baseline's project copy, which could not be opened. Use --group-by entry, or take a new Baseline."));
                if (!source.HasTokens) limitations.Add("tokens-unavailable");
                var chosen = classes.ToHashSet(StringComparer.Ordinal);
                groups = ReadingCauseGrouping.Group(request.GroupBy!, forms.Where(form => form.Classes.Overlaps(chosen)), source,
                    request.CursorOffset(), request.Limit);
            }
            finally { (source as IDisposable)?.Dispose(); }
        }

        IReadOnlyList<ReadingManifestSummary> manifests = [];
        ReadingRemappedManifest? remapped = null;
        if (manifestDirectory is not null)
        {
            if (unmeasured.Count > 0)
                return CommandOutcome<ReadingDelta>.Refused(new Refusal(RefusalCodes.TrialCheckIncomplete, FailureReason.Refused,
                    $"{unmeasured.Count} forms were not measured on both sides or have no complete Reading identity " +
                    "(" + string.Join(", ", limitations) + "), so a manifest would not enumerate the whole delta."));
            try
            {
                manifests = ManifestWriter.Write(manifestDirectory, forms, aliases, options.KeepCase);
                remapped = ManifestWriter.WriteRemapped(manifestDirectory, forms, aliases, options.KeepCase);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException)
            {
                return CommandOutcome<ReadingDelta>.Refused(new Refusal(RefusalCodes.TrialDeltaManifestUnwritable,
                    FailureReason.InvalidArgument, $"The manifests could not be written to '{manifestDirectory}': {exception.Message}"));
            }
        }
        return CommandOutcome<ReadingDelta>.Success(new ReadingDelta(ReadingDelta.Version, handle.JobId,
            handle.ProposalRevision, counts, shown, manifests, [.. limitations], groups, remapped,
            GainTargetsOf(forms, job.GainTargets)));
    }

    private static string GainWord(string line) => line.Split('\t', 2)[0].Trim();

    // Same rule as the gained class; a target the delta did not measure is not gained.
    private static IReadOnlyList<GainTarget>? GainTargetsOf(IReadOnlyList<ReadingDeltaForm> forms, IEnumerable<string> targets)
    {
        var byWord = forms.GroupBy(form => form.Word.Normalize(System.Text.NormalizationForm.FormC), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var rows = targets.Where(word => word.Length > 0).GroupBy(word => word.Normalize(System.Text.NormalizationForm.FormC), StringComparer.Ordinal)
            .OrderBy(group => group.First(), StringComparer.Ordinal).Select(group => new GainTarget(group.First(),
                byWord.TryGetValue(group.Key, out var form)
                    ? GainTargets.StatusOf(form.BeforeCount > 0, form.AfterCount > 0) : GainTargets.NotGained)).ToArray();
        return rows.Length == 0 ? null : rows;
    }

    internal sealed record JobFacts(IReadOnlyList<string> IntendedLosses, IReadOnlyList<string> GoldDoubled,
        IReadOnlyList<string> GainTargets);

    // Declared losses, waivers and gain targets from the job input, whose words a manifest read also looks up.
    private static JobFacts JobDeclarations(MotifDatabase database, TrialHandle handle)
    {
        try
        {
            if (new JobRepository(database).Get(handle.JobId) is not { } job) return new([], [], []);
            var input = TrialJobInput.Parse(job.InputJson);
            return new(input.ExpectedLosses ?? [], input.ExpectedGoldDoubled ?? [],
                [.. (input.ExpectedGain ?? []).Select(GainWord).Where(word => word.Length > 0)]);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or
            UnauthorizedAccessException or InvalidDataException or ContractParseException or KeyNotFoundException or FormatException)
        {
            return new([], [], []);
        }
    }

    // Why this Trial cannot speak for the Proposal and Baseline as they stand now, or null when it can.
    private static string? NotCurrent(MotifDatabase database, TrialHandle handle, ReadTrialDeltaRequest request,
        ReadingDeltaCounts counts)
    {
        if (counts.Measured == 0 && counts.Unmeasured == 0) return "The Trial measured no form.";
        try
        {
            var job = new JobRepository(database).Get(handle.JobId);
            if (job is null) return "The Trial job is gone, so its Proposal revision and Baseline cannot be compared with the current ones.";
            var proposalId = Trials.ProposalOf(job);
            if (request.ProposalId is not null && proposalId != request.ProposalId)
                return $"The Trial belongs to Proposal {proposalId}, not {request.ProposalId}.";
            var used = IntentDigest.Compute(ProposalJsonParser.Parse(TrialJobInput.Parse(job.InputJson).ProposalJson));
            var record = new SIL.Motif.Worker.Store.ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            var current = Trials.ReadCurrentIntentDigest(record);
            if (current is null) return "The Proposal's current revision cannot be read, so the Trial cannot be compared with it.";
            if (!string.Equals(used, current, StringComparison.Ordinal))
                return $"The Trial measured Proposal revision {used} but the Proposal is now {current}; run a new Trial.";
            var measured = handle.Provenance.BaselineSemantic;
            var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(job.ProjectKey)?.Token;
            if (baseline is null || string.IsNullOrWhiteSpace(measured))
                return "The current Baseline or the Trial's Baseline cannot be read, so the two cannot be compared.";
            if (!string.Equals(measured, baseline.SemanticSnapshotDigest, StringComparison.Ordinal))
                return $"The Trial measured Baseline {measured} but the current Baseline is {baseline.SemanticSnapshotDigest}; run a new Trial.";
            return null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or KeyNotFoundException or
            ArgumentException or ContractParseException or InvalidOperationException)
        {
            return "The Trial's Proposal revision or Baseline could not be read: " + exception.Message;
        }
    }

    // The ids the Proposal creates, named created:N as the lane gate names them; null when real ids are asked for.
    private static (IReadOnlyDictionary<string, string>? Aliases, CommandOutcome<ReadingDelta>? Refusal) Aliases(
        MotifDatabase database, TrialHandle handle, ReadTrialDeltaRequest request, ManifestOptions options)
    {
        if (!options.AliasCreated) return (null, null);
        try
        {
            var proposalId = request.ProposalId ?? Trials.ProposalOf(
                new JobRepository(database).Get(handle.JobId) ?? throw new InvalidDataException("The Trial job is gone."));
            return (ReadingManifestFormat.CreatedAliases(TrialTouchedWords.LoadProposal(database, proposalId).Operations), null);
        }
        catch (Exception exception)
        {
            return (null, CommandOutcome<ReadingDelta>.Refused(new Refusal(RefusalCodes.TrialCheckIncomplete, FailureReason.Refused,
                "The Proposal's operations could not be read to alias the ids it creates; " +
                "pass --alias-created false to write real ids. " + exception.Message)));
        }
    }

    // The ids the merge steps recorded while the Trial ran; with no record nothing is dropped.
    private static EntryMergeMap EntryMerges(MotifDatabase database, TrialHandle handle, SortedSet<string> limitations)
    {
        try
        {
            if (handle.Provenance.EntryMerges is { } recorded) return EntryMergeMap.From(recorded);
            var job = new JobRepository(database).Get(handle.JobId) ?? throw new InvalidDataException("The Trial job is gone.");
            var proposal = ProposalJsonParser.Parse(TrialJobInput.Parse(job.InputJson).ProposalJson);
            if (proposal.Operations.Any(operation => operation.Kind is SIL.Motif.Runner.Operations.LexEntryMergeOperationKinds.Merge
                or SIL.Motif.Runner.Operations.LexSenseMergeOperationKinds.Merge))
                limitations.Add("entry-merges-unrecorded");
            return EntryMergeMap.Empty;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException or
            ContractParseException or InvalidOperationException or KeyNotFoundException or IOException or
            UnauthorizedAccessException or FormatException)
        {
            limitations.Add("entry-merges-unreadable");
            return EntryMergeMap.Empty;
        }
    }

    private static long Count(IEnumerable<ReadingDeltaForm> forms, string name) => forms.Count(form => form.Classes.Contains(name));

    private static ReadingDeltaWord Row(ReadingDeltaForm form, IReadOnlyDictionary<string, string>? aliases) =>
        new(form.Word, form.CaseKey, form.BeforeCount, form.AfterCount,
            [.. form.Retired.Select(item => Reading(item, aliases))], [.. form.Added.Select(item => Reading(item, aliases))],
            form.SenseChanged,
            [.. (form.SenseChanges ?? []).Select(item => new ReadingDeltaSenseChange(
                Reading((item.Before, item.Count), aliases), Reading((item.After, item.Count), aliases), item.Count))]);

    private static ReadingDeltaReading Reading((ReadingSignature Signature, long Count) item,
        IReadOnlyDictionary<string, string>? aliases) =>
        new(item.Signature.Id, item.Count, ReadingManifestFormat.ToElement(item.Signature, aliases));

    private static CommandOutcome<ReadingDelta> Invalid(string message) => CommandOutcome<ReadingDelta>.Refused(
        new Refusal(RefusalCodes.TrialCheckInvalid, FailureReason.InvalidArgument, message));

    private static CommandOutcome<ReadingDelta> Unavailable(string message) => CommandOutcome<ReadingDelta>.Refused(
        new Refusal(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, message));
}

/// <summary>How the manifests spell words and ids.</summary>
/// <param name="AliasCreated">Rename ids the Proposal creates to <c>created:N</c>, as the lane gate does.</param>
/// <param name="KeepCase">Keep each word as the Trial measured it; otherwise lower-case it, as the gate keys words.</param>
public sealed record ManifestOptions(bool AliasCreated = true, bool KeepCase = false);
