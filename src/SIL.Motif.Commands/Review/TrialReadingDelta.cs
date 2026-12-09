using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Reads a Trial's retained evidence export and states which words lost, gained, changed or doubled their Readings.
/// The export already holds both sides' Readings for every measured form, so this measures nothing and changes nothing.
/// </summary>
public static class TrialReadingDelta
{
    /// <summary>The delta of the requested Trial, with a page of rows for each requested class.</summary>
    public static CommandOutcome<ReadingDelta> Read(ReadTrialDeltaRequest request) => Run(request, null);

    /// <summary>Reads the delta with <paramref name="causes"/> naming what a grouping needs, in place of the Baseline.</summary>
    internal static CommandOutcome<ReadingDelta> Read(ReadTrialDeltaRequest request, IReadingCauseSource causes) =>
        Run(request, null, causes: causes);

    /// <summary>
    /// Reads the delta and holds it to <paramref name="expectations"/>, as the lane gate does: the delta's
    /// <see cref="ReadingDelta.Expectations"/> says green, mismatch, doubled-over-cap or unmeasured.
    /// </summary>
    /// <remarks>
    /// With <paramref name="receiptPath"/>, a green state also writes the receipt that <c>apply --receipt</c> honours;
    /// any other state writes none, and a file left by an earlier run is removed so it cannot be mistaken for this one.
    /// With <paramref name="draftDirectory"/>, a state that fails only where a reviewed manifest would mend it writes draft
    /// manifests there, and any other state removes the drafts an earlier run left.
    /// </remarks>
    public static CommandOutcome<ReadingDelta> Check(ReadTrialDeltaRequest request, TrialExpectations expectations,
        ManifestOptions? options = null, string? receiptPath = null, string? draftDirectory = null,
        Func<ReadingDelta, Refusal?>? vet = null)
    {
        ArgumentNullException.ThrowIfNull(expectations);
        if (TrialExpectationCheck.Invalid(expectations) is { } invalid) return Invalid(invalid);
        if (draftDirectory is not null && !expectations.Any)
            return Invalid("Draft manifests are offered against expectations: give --expect-retired, --expect-added, --max-doubled or --max-doubled-frac.");
        if (receiptPath is not null && !expectations.Any)
            return Invalid("A receipt records what the Trial was held to: give --expect-retired, --expect-added, --max-doubled or --max-doubled-frac.");
        return Run(request, null, options ?? new ManifestOptions(), expectations.Any ? expectations : null, receiptPath,
            draftDirectory: draftDirectory, vet: vet);
    }

    /// <summary>Reads the delta and writes the two manifests into <paramref name="manifestDirectory"/>.</summary>
    /// <remarks>A manifest must enumerate the whole delta, so any unmeasured form is a refusal.</remarks>
    public static CommandOutcome<ReadingDelta> ReadAndWrite(ReadTrialDeltaRequest request, string manifestDirectory,
        ManifestOptions? options = null) => Run(request, manifestDirectory, options ?? new ManifestOptions());

    private static CommandOutcome<ReadingDelta> Run(ReadTrialDeltaRequest request, string? manifestDirectory,
        ManifestOptions? options = null, TrialExpectations? expectations = null, string? receiptPath = null,
        IReadingCauseSource? causes = null, string? draftDirectory = null, Func<ReadingDelta, Refusal?>? vet = null)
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
                var receipt = Locate(database, project, request);
                if (receipt is null)
                    return request.JobId is { } missing ? CommandOutcome<ReadingDelta>.Refused(NoExport(database, request.ProjectPath, missing))
                        : Unavailable("No retained evidence export matches this Trial.");
                return Build(database, receipt, request, classes, manifestDirectory, options ?? new ManifestOptions(), expectations, receiptPath, causes, draftDirectory, vet);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or
                UnauthorizedAccessException or JsonException)
            {
                return Unavailable("The retained Trial evidence export could not be read.");
            }
        });
    }

    private static TrialExportReceipt? Locate(MotifDatabase database, SIL.Motif.Contract.Projects.ProjectLocator project,
        ReadTrialDeltaRequest request)
    {
        if (request.JobId is not null) return TrialExportArtifact.Read(database, request.JobId);
        foreach (var job in Trials.NewestFirst(Trials.JobsFor(database, project, CanonicalId.Parse(request.ProposalId!))))
            if (job.Status == JobStatus.Completed && TrialExportArtifact.Read(database, job.JobId) is { } receipt)
                return receipt;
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
            var receipt = Locate(database, project, new ReadTrialDeltaRequest(project.FullFwDataPath, ProposalId: proposalId));
            return receipt is null ? null : Measure(database, receipt, new ManifestOptions(AliasCreated: false)).Forms;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
            UnauthorizedAccessException or JsonException)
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
            var receipt = Locate(database, project, request);
            if (receipt is null) return (null, null);
            var measured = Measure(database, receipt, new ManifestOptions(AliasCreated: false));
            return (measured.Forms, NotCurrent(database, receipt, request, measured.Counts));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
            UnauthorizedAccessException or JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>One Trial's measured forms with what a read needs beside them, open while the store is.</summary>
    internal sealed record TrialMeasure(TrialExportReceipt Receipt, Measured Measured, IReadOnlyDictionary<string, string>? Aliases,
        IReadingCauseSource? Causes, Lazy<AlertRead> Alerts);

    /// <summary>The Alerts of the Trial <paramref name="jobId"/>, raised from the project as it stands now.</summary>
    internal static CommandOutcome<AlertRead> ReadAlerts(string projectPath, string jobId) =>
        ReadMeasured(projectPath, jobId, new ManifestOptions(AliasCreated: false), false, false, measure => CommandOutcome<AlertRead>.Success(measure.Alerts.Value));

    /// <summary>
    /// Measures the Trial <paramref name="jobId"/> from its retained evidence and runs <paramref name="use"/> while the store is open.
    /// With <paramref name="needCauses"/> the Baseline names slots and entries for the read; with <paramref name="beforeIsBaseline"/> the
    /// Trial's before side must still be the current Baseline.
    /// </summary>
    internal static CommandOutcome<T> ReadMeasured<T>(string projectPath, string jobId, ManifestOptions options, bool needCauses,
        bool beforeIsBaseline, Func<TrialMeasure, CommandOutcome<T>> use) where T : class
    {
        var absent = Refused<T>(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, "The project has no Motif store, so no Trial evidence to read.");
        return ProjectStoreCommand.ReadExisting(projectPath, absent, (database, project) =>
        {
            try
            {
                var request = new ReadTrialDeltaRequest(projectPath, JobId: jobId);
                var receipt = Locate(database, project, request);
                if (receipt is null) return CommandOutcome<T>.Refused(NoExport(database, projectPath, jobId));
                if (beforeIsBaseline && MovedBaseline(database, receipt) is { } moved) return CommandOutcome<T>.Refused(moved);
                var measured = Measure(database, receipt, options);
                var (aliases, aliasRefusal) = Aliases(database, receipt, request, options);
                if (aliasRefusal is not null) return CommandOutcome<T>.Refused(aliasRefusal.Refusal!);
                var causes = needCauses ? BaselineCauseSource.Open(database, new JobRepository(database).Get(receipt.JobId)?.ProjectKey ?? "") : null;
                try { return use(new TrialMeasure(receipt, measured, aliases, causes, new Lazy<AlertRead>(() => TrialAlertReader.Read(database, project, measured, receipt.JobId)))); }
                finally { (causes as IDisposable)?.Dispose(); }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or
                UnauthorizedAccessException or JsonException)
            {
                return Refused<T>(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, "The retained Trial evidence export could not be read.");
            }
        });
    }

    /// <summary>Why a Trial has no retained export, and the read that still works.</summary>
    private static Refusal NoExport(MotifDatabase database, string projectPath, string jobId)
    {
        var job = new JobRepository(database).Get(jobId);
        var why = job is null
            ? $"Trial {jobId} has no job in this project's store: it never ran here, its Proposal closed and its evidence was evicted " +
              "(a rejected, withdrawn or superseded Proposal, or an applied one older than the last 3, loses its Trials), or a store upgrade dropped it."
            : job.Kind != JobCommands.TrialKind
                ? $"{jobId} is a {job.Kind} job, not a Trial."
                : job.Status is JobStatus.Completed
                    ? $"Trial {jobId} completed at {job.UpdatedUtc} but its evidence export is no longer retained (evicted or swept)."
                    : $"Trial {jobId} is {job.Status} (last update {job.UpdatedUtc}) and has retained no evidence export.";
        var copy = TrialScratchPath.ProjectFile(TrialScratchPath.ForJob(jobId)) is not null;
        var next = (copy ? $"The Trial's frozen copy is still there: read its words with query words --at trial:{jobId} --project {projectPath}. " : "") +
            $"For a per-Reading read, run the Trial again (motif trial --project {projectPath} <proposalId>) and read the new job.";
        return new Refusal(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, why + " " + next,
            new Dictionary<string, string>(StringComparer.Ordinal)
                { ["jobId"] = jobId, ["jobStatus"] = job?.Status.ToString() ?? "absent", ["frozenCopy"] = copy ? "present" : "absent" });
    }

    private static CommandOutcome<T> Refused<T>(string code, FailureReason reason, string message) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message));

    // The Trial's before side is a Baseline; it is the Baseline only while that one is still current.
    private static Refusal? MovedBaseline(MotifDatabase database, TrialExportReceipt receipt)
    {
        var job = new JobRepository(database).Get(receipt.JobId);
        var trialBaseline = TrialExportArtifact.ReadBaselineSemantic(database, receipt.JobId);
        var current = job is null ? null : new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(job.ProjectKey)?.Token.SemanticSnapshotDigest;
        if (trialBaseline is not null && string.Equals(trialBaseline, current, StringComparison.Ordinal)) return null;
        return new Refusal(RefusalCodes.QueryTrialBaselineMoved, FailureReason.Refused,
            $"The Trial's before side is Baseline {trialBaseline ?? "(unreadable)"} but the current Baseline is {current ?? "(none)"}, so --vs baseline would name another grammar.",
            new Dictionary<string, string>(StringComparer.Ordinal)
                { ["trialBaseline"] = trialBaseline ?? "", ["currentBaseline"] = current ?? "" });
    }

    /// <summary>What the retained evidence says about every measured form, before any class, grouping or manifest is cut from it.</summary>
    internal sealed record Measured(HashSet<string> Unmeasured, Dictionary<string, string> Unsegmentable, SortedSet<string> Limitations,
        HashSet<string> MeasuredWords, IReadOnlyList<ResolvedGateSet> DeclaredSets, string? DeclaredProblem, JobFacts Job,
        IReadOnlyList<ReadingDeltaForm> Forms, ReadingDeltaCounts Counts)
    {
        internal (HashSet<string>, Dictionary<string, string>, SortedSet<string>, HashSet<string>, IReadOnlyList<ResolvedGateSet>, string?, JobFacts,
            IReadOnlyList<ReadingDeltaForm>, ReadingDeltaCounts) Parts() =>
            (Unmeasured, Unsegmentable, Limitations, MeasuredWords, DeclaredSets, DeclaredProblem, Job, Forms, Counts);
    }

    private static Measured Measure(MotifDatabase database, TrialExportReceipt receipt, ManifestOptions options)
    {
        var inputs = new List<ReadingDeltaInput>();
        var unmeasured = new HashSet<string>(StringComparer.Ordinal);
        var unsegmentable = new Dictionary<string, string>(TrialCoverage.Comparer(options.KeepCase));
        var limitations = new SortedSet<string>(StringComparer.Ordinal);
        for (var offset = 0; offset < receipt.Denominators.Submitted; offset += TrialExportPage.Size)
        {
            var words = TrialExportArtifact.Read(database, receipt.JobId, offset: offset)?.Page?.Words
                ?? throw new InvalidDataException("A retained Trial export page is missing.");
            foreach (var word in words) Collect(word, inputs, unmeasured, unsegmentable, limitations);
        }
        var measuredWords = inputs.Select(item => item.Word).ToHashSet(StringComparer.Ordinal);
        unmeasured.ExceptWith(measuredWords);
        // A sampled sibling the parser cannot segment is reported as skipped, so it is not an unmeasured form.
        if (unsegmentable.Count > 0 && SampledSiblingSet(database, receipt, options.KeepCase) is { Count: > 0 } sibling)
            unmeasured.RemoveWhere(word => unsegmentable.ContainsKey(word) && sibling.Contains(word));

        var (declaredSets, declaredProblem) = TrialCoverage.Resolve(database, database.Project);
        var job = JobDeclarations(database, receipt);
        // Only declared gold sets are approved words; sampled siblings are corpus words and stay under the doubled cap.
        var goldWords = declaredSets.Where(set => TrialGateVerdict.KindOf(set.Role) == "gold").SelectMany(set => set.Words).ToArray();
        var merges = EntryMerges(database, receipt, limitations);
        var forms = ReadingDeltaBuilder.MarkCompetingParses(ReadingDeltaBuilder.Compute(inputs, merges), goldWords,
            TrialCoverage.Comparer(options.KeepCase));
        var counts = new ReadingDeltaCounts(forms.Count, forms.Count(form => form.BeforeCount > 0),
            Count(forms, ReadingDeltaClasses.Lost), Count(forms, ReadingDeltaClasses.Gained),
            Count(forms, ReadingDeltaClasses.Changed), Count(forms, ReadingDeltaClasses.Doubled),
            Count(forms, ReadingDeltaClasses.Rejected), forms.Sum(form => form.Retired.Sum(item => item.Count)),
            forms.Sum(form => form.Added.Sum(item => item.Count)), unmeasured.Count, forms.Sum(form => form.SenseChanged))
        { NewCompetingParse = Count(forms, ReadingDeltaClasses.NewCompetingParse), EntryMerged = forms.Sum(form => form.EntryMerged) };
        return new Measured(unmeasured, unsegmentable, limitations, measuredWords, declaredSets, declaredProblem, job, forms, counts);
    }

    private static CommandOutcome<ReadingDelta> Build(MotifDatabase database, TrialExportReceipt receipt,
        ReadTrialDeltaRequest request, IReadOnlyList<string> classes, string? manifestDirectory, ManifestOptions options,
        TrialExpectations? expectations, string? receiptPath, IReadingCauseSource? causes, string? draftDirectory,
        Func<ReadingDelta, Refusal?>? vet)
    {
        var (unmeasured, unsegmentable, limitations, measuredWords, declaredSets, declaredProblem, job, forms, counts) =
            Measure(database, receipt, options).Parts();
        var grouped = request.GroupBy is not null;
        // One alias table names the created ids in every row kind, the manifests and the expectations alike.
        var (aliases, aliasRefusal) = manifestDirectory is not null || expectations is not null
            ? Aliases(database, receipt, request, options)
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
                new JobRepository(database).Get(receipt.JobId)?.ProjectKey ?? "");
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
        var (siblings, siblingsProblem, siblingGap) = SiblingsOf(database, receipt, forms, unsegmentable, options.KeepCase);
        if (siblingsProblem is not null) limitations.Add(siblings is null ? "siblings-unreadable" : "siblings-unmeasured");
        ReadingExpectationResult? held = null;
        IReadOnlyList<ResolvedGateSet> resolved = [], judgedSets = [];
        if (expectations is not null)
        {
            Dictionary<string, Dictionary<string, long>>? retired = null, added = null;
            if (expectations.RetiredRows is not null)
            {
                var parsed = TrialExpectationCheck.Parse(ReadingExpectationKinds.Retired, expectations.RetiredRows, options.KeepCase);
                if (parsed.Error is not null) return Invalid(parsed.Error);
                retired = parsed.Rows;
            }
            if (expectations.AddedRows is not null)
            {
                var parsed = TrialExpectationCheck.Parse(ReadingExpectationKinds.Added, expectations.AddedRows, options.KeepCase);
                if (parsed.Error is not null) return Invalid(parsed.Error);
                added = parsed.Rows;
            }
            var folded = measuredWords.ToHashSet(TrialCoverage.Comparer(options.KeepCase));
            resolved = declaredSets;
            var declaredGaps = TrialCoverage.Gaps(declaredSets, folded, options.KeepCase);
            IReadOnlyList<ReadingCoverageGap> gaps = siblingGap is null ? declaredGaps : [.. declaredGaps, siblingGap];
            var problem = NotCurrent(database, receipt, request, counts) ?? siblingsProblem ?? declaredProblem ?? job.Problem;
            // The sampled siblings are an implicit gold set: a lost one fails the gate unless a declared loss waives it.
            var judgedSiblings = job.Siblings.Where(word => !unsegmentable.ContainsKey(word)).ToArray();
            judgedSets = judgedSiblings.Length == 0 ? declaredSets
                : [.. declaredSets, new ResolvedGateSet(TrialCoverage.SiblingsSet, "reference", judgedSiblings)];
            var gate = new TrialExpectationCheck.GateContext(judgedSets, job.IntendedLosses, job.GoldDoubled);
            var judged = TrialExpectationCheck.Evaluate(forms, counts, expectations, retired, added, aliases, options.KeepCase,
                gaps, gate, problem, job.Sources);
            held = judged.Result;
            if (draftDirectory is not null)
            {
                var drafted = Draft(draftDirectory, forms, aliases, options, expectations, counts, gaps, gate, problem,
                    job.Sources, judged);
                if (drafted.Refusal is not null) return CommandOutcome<ReadingDelta>.Refused(drafted.Refusal);
                if (drafted.Drafts is not null) held = held with { Drafts = drafted.Drafts };
            }
        }
        if (vet is not null)
        {
            // The receipt is not written yet, so the vetted result carries one of the size it will have.
            var placeholder = new string('0', 64);
            var provisional = new ReadingDelta(ReadingDelta.Version, receipt.JobId, receipt.ProposalRevision, counts, shown, manifests,
                [.. limitations], held, receiptPath is null ? null : new TrialReceiptSummary(Path.GetFullPath(receiptPath),
                    "sha256:" + placeholder, "sha256:" + placeholder), siblings, groups, remapped, GainTargetsOf(forms, job.GainTargets));
            if (vet(provisional) is { } tooBig) return CommandOutcome<ReadingDelta>.Refused(tooBig);
        }
        TrialReceiptSummary? written = null;
        if (receiptPath is not null && expectations is not null)
        {
            if (OutFileGuard.Check(receiptPath, true, request.ProjectPath) is { } receiptConfined) return CommandOutcome<ReadingDelta>.Refused(receiptConfined);
            if (File.Exists(receiptPath)) File.Delete(receiptPath);
            if (held?.State == ReadingExpectationStates.Green)
            {
                if (TrialGateVerdict.Vacuous(forms, judgedSets, options.KeepCase))
                    return CommandOutcome<ReadingDelta>.Refused(new Refusal(RefusalCodes.TrialCheckIncomplete, FailureReason.Refused,
                        "No gold word parsed before the Trial, so a receipt would vouch for nothing; declare a reference or regression set that parses."));
                var issued = IssueReceipt(database, receipt, expectations, counts, held, resolved, job.GoldDoubled, forms, aliases, options.KeepCase);
                if (issued.Refusal is not null) return CommandOutcome<ReadingDelta>.Refused(issued.Refusal);
                if (TrialReceiptFile.Write(receiptPath, issued.Receipt!, request.ProjectPath) is { } unwritable) return CommandOutcome<ReadingDelta>.Refused(unwritable);
                written = new TrialReceiptSummary(Path.GetFullPath(receiptPath), issued.Receipt!.ReceiptDigest, issued.Receipt.GateCodeDigest);
            }
        }
        return CommandOutcome<ReadingDelta>.Success(new ReadingDelta(ReadingDelta.Version, receipt.JobId,
            receipt.ProposalRevision, counts, shown, manifests, [.. limitations], held, written, siblings, groups, remapped,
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

    // The receipt of a green Trial, bound to the revision and Baseline just proved current.
    private static (TrialReceipt? Receipt, Refusal? Refusal) IssueReceipt(MotifDatabase database, TrialExportReceipt receipt,
        TrialExpectations expectations, ReadingDeltaCounts counts, ReadingExpectationResult held,
        IReadOnlyList<ResolvedGateSet> resolved, IReadOnlyList<string> queuedGoldDoubled, IReadOnlyList<ReadingDeltaForm> forms,
        IReadOnlyDictionary<string, string>? aliases, bool keepCase)
    {
        try
        {
            var job = new JobRepository(database).Get(receipt.JobId) ?? throw new InvalidDataException("The Trial job is gone.");
            var proposalId = Trials.ProposalOf(job);
            var record = new SIL.Motif.Worker.Store.ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
            var intent = Trials.ReadCurrentIntentDigest(record) ?? throw new InvalidDataException("The Proposal's revision cannot be read.");
            var baseline = TrialExportArtifact.ReadBaselineSemantic(database, receipt.JobId)
                ?? throw new InvalidDataException("The Trial's Baseline cannot be read.");
            return (TrialReceiptFile.Build(proposalId, intent, baseline, receipt.JobId, expectations, counts,
                TrialCoverage.GateDigest(resolved, TrialCoverage.SampledSiblings(database, job)),
                [.. held.Sets.Select(set => new TrialReceiptSet(set.Id, set.Role, set.Words, set.State))],
                held.IntendedLosses?.Waived ?? [], WaivedWithReasons(expectations, queuedGoldDoubled, held),
                (TrialJobInput.Parse(job.InputJson).ExpectedCapped ?? []).Select(line => line.Split('\t', 2)[0].Trim()).Where(word => word.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                FrozenDeclaredSets(database, job), counts.EntryMerged, ManifestWriter.RemappedRows(forms, aliases, keepCase).Digest), null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or KeyNotFoundException or
            ArgumentException or ContractParseException or InvalidOperationException)
        {
            return (null, new Refusal(RefusalCodes.TrialCheckIncomplete, FailureReason.Refused,
                "The receipt could not be bound to the Trial: " + exception.Message));
        }
    }

    private static DeclaredWordSets? FrozenDeclaredSets(MotifDatabase database, SIL.Motif.Contract.Jobs.JobRecord job)
    {
        var (sets, unreadable) = TrialCoverage.FrozenDeclaredSets(database, job);
        return unreadable is null ? sets
            : throw new InvalidDataException("The Trial's frozen declared word sets cannot be read: " + unreadable);
    }

    private static IReadOnlyList<string> WaivedWithReasons(TrialExpectations expectations, IReadOnlyList<string> queued,
        ReadingExpectationResult held)
    {
        var reasons = TrialExpectationCheck.Waivers(expectations, queued).Waivers;
        return [.. (held.GoldDoubled?.Waived ?? []).Select(word => word + "\t" + reasons[word])];
    }

    // The sampled siblings and, when they cannot be held to expectations, why.
    private static (TrialSiblings? Siblings, string? Problem, ReadingCoverageGap? Gap) SiblingsOf(
        MotifDatabase database, TrialExportReceipt receipt, IReadOnlyList<ReadingDeltaForm> forms,
        IReadOnlyDictionary<string, string> unsegmentable, bool keepCase)
    {
        try
        {
            if (new JobRepository(database).Get(receipt.JobId) is not { } job ||
                TrialJobInput.Parse(job.InputJson).Siblings is not { } input)
                return (null, null, null);
            var comparer = TrialCoverage.Comparer(keepCase);
            var listed = JobWordLists.Read(database, input.Words)
                .Select(word => word.Normalize(NormalizationForm.FormC)).ToHashSet(comparer);
            // A word the parser cannot segment has no reading on either side, so it is reported, not judged.
            var skipped = listed.Where(unsegmentable.ContainsKey).Order(StringComparer.Ordinal)
                .Select(word => new TrialSkippedSibling(word, unsegmentable[word])).ToArray();
            var sampled = listed.Where(word => !unsegmentable.ContainsKey(word)).ToHashSet(comparer);
            var mine = forms.Where(form => sampled.Contains(form.Word)).ToArray();
            string[] Words(string name) => [.. mine.Where(form => form.Classes.Contains(name))
                .Select(form => form.Word).Order(StringComparer.Ordinal)];
            var block = new TrialSiblings(input.Pattern, input.Seed, input.Max, input.TouchedForms, input.CorpusTypesSha256,
                input.Candidates, input.ParsedCandidates, sampled.Count, mine.Length,
                Count(mine, ReadingDeltaClasses.Lost), Words(ReadingDeltaClasses.Lost),
                Count(mine, ReadingDeltaClasses.Doubled), Words(ReadingDeltaClasses.Doubled), input.Warning)
            {
                ReferrerForms = input.ReferrerForms,
                Referrers = input.Referrers,
                SkippedReferrerForms = input.SkippedReferrerForms,
                SkippedSiblings = skipped.Length > 0 ? skipped : null,
            };
            return (block, mine.Length < sampled.Count
                ? $"{sampled.Count - mine.Length} of {sampled.Count} sampled siblings were not measured on both sides, so the delta cannot be held to the expectations."
                : null, TrialCoverage.Gap(TrialCoverage.SiblingsSet, sampled,
                    mine.Select(form => form.Word).ToHashSet(TrialCoverage.Comparer(keepCase)), keepCase));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or
            UnauthorizedAccessException)
        {
            return (null, "The Trial sampled siblings but their record could not be read (" + exception.Message +
                "), so the delta cannot be held to the expectations.", null);
        }
    }

    private static IReadOnlySet<string> SampledSiblingSet(MotifDatabase database, TrialExportReceipt receipt, bool keepCase)
    {
        try
        {
            return new JobRepository(database).Get(receipt.JobId) is { } job
                ? TrialCoverage.SampledSiblings(database, job).ToHashSet(TrialCoverage.Comparer(keepCase))
                : new HashSet<string>();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or
            UnauthorizedAccessException)
        {
            return new HashSet<string>();
        }
    }

    internal sealed record JobFacts(IReadOnlyList<string> Sources, IReadOnlyList<string> IntendedLosses,
        IReadOnlyList<string> Siblings, string? Problem,
        IReadOnlyList<string> GoldDoubled, IReadOnlyList<string> GainTargets);

    // Word sources, declared losses and waivers from the job input; an unreadable input is a problem, never empty.
    private static JobFacts JobDeclarations(MotifDatabase database, TrialExportReceipt receipt)
    {
        try
        {
            if (new JobRepository(database).Get(receipt.JobId) is not { } job)
                return new([], [], [], "The Trial job is gone, so what it was asked to measure and to expect cannot be read.", [], []);
            var input = TrialJobInput.Parse(job.InputJson);
            var sources = new List<string>();
            if (input.AllWords) sources.Add("all-words");
            var cases = input.ReviewInputs is { } reference ? ReviewInputArtifacts.Read(database, reference)?.Inputs.Cases : null;
            if (cases is null)
            {
                if (input.DefaultSelection is null && (input.Words is { Count: > 0 } || input.WordList is not null)) sources.Add("explicit-words");
            }
            else
            {
                if (cases.Any(item => item.ExplicitInput is not null)) sources.Add("explicit-words");
                if (cases.Any(item => item.Memberships.Count > 0)) sources.Add("word-sets");
                if (cases.Any(item => item.ExplicitInput is null && item.Memberships.Count == 0)) sources.Add("proposal-touched");
            }
            if (input.Siblings is not null) sources.Add("siblings");
            return new(sources, input.ExpectedLosses ?? [], TrialCoverage.SampledSiblings(database, job), null,
                input.ExpectedGoldDoubled ?? [], [.. (input.ExpectedGain ?? []).Select(GainWord).Where(word => word.Length > 0)]);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or JsonException or
            UnauthorizedAccessException or InvalidDataException or ContractParseException or KeyNotFoundException or FormatException)
        {
            return new([], [], [], "The Trial's job input could not be read (" + exception.Message + "), so the delta cannot be held to the expectations.",
                [], []);
        }
    }

    /// <summary>The prefix of a draft manifest's file name, so a draft never replaces a manifest the caller passed in.</summary>
    internal const string DraftPrefix = "draft-";

    /// <summary>The draft file of <paramref name="name"/> in <paramref name="directory"/>.</summary>
    internal static string DraftPath(string directory, string name) => Path.GetFullPath(Path.Combine(directory, DraftPrefix + name));

    // Draft manifests of the whole measured delta, kept only when passing them back would make this delta green.
    private static (ReadingDraftManifests? Drafts, Refusal? Refusal) Draft(string directory, IReadOnlyList<ReadingDeltaForm> forms,
        IReadOnlyDictionary<string, string>? aliases, ManifestOptions options, TrialExpectations expectations, ReadingDeltaCounts counts,
        IReadOnlyList<ReadingCoverageGap> gaps, TrialExpectationCheck.GateContext gate, string? problem, IReadOnlyList<string> sources,
        TrialExpectationCheck.Held judged)
    {
        var retiredPath = DraftPath(directory, ReadingManifestFormat.RetiredFile);
        var addedPath = DraftPath(directory, ReadingManifestFormat.AddedFile);
        try
        {
            // A green rerun may be consuming drafts it was given; any other state replaces what an earlier run left.
            if (judged.Result.State != ReadingExpectationStates.Green)
            {
                if (File.Exists(retiredPath)) File.Delete(retiredPath);
                if (File.Exists(addedPath)) File.Delete(addedPath);
            }
            if (!judged.Draftable) return (null, null);
            var summaries = ManifestWriter.Write(directory, forms, aliases, options.KeepCase, DraftPrefix);
            var retiredLines = File.ReadAllLines(retiredPath);
            var addedLines = File.ReadAllLines(addedPath);
            var retired = TrialExpectationCheck.Parse(ReadingExpectationKinds.Retired, retiredLines, options.KeepCase);
            var added = TrialExpectationCheck.Parse(ReadingExpectationKinds.Added, addedLines, options.KeepCase);
            var again = retired.Error is null && added.Error is null
                ? TrialExpectationCheck.Evaluate(forms, counts, expectations with { RetiredRows = retiredLines, AddedRows = addedLines },
                    retired.Rows, added.Rows, aliases, options.KeepCase, gaps, gate, problem, sources)
                : null;
            if (again?.Result.State != ReadingExpectationStates.Green)
            {
                File.Delete(retiredPath);
                File.Delete(addedPath);
                return (null, null);
            }
            var rejected = forms.Where(form => form.Classes.Contains(ReadingDeltaClasses.Rejected)).Select(form => form.Word)
                .Order(StringComparer.Ordinal).ToArray();
            return (new ReadingDraftManifests("DRAFT, not accepted: review every entry, then pass them back with --expect-retired and --expect-added.",
                summaries[0], summaries[1], rejected), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, new Refusal(RefusalCodes.TrialDeltaManifestUnwritable, FailureReason.InvalidArgument,
                $"The draft manifests could not be written to '{directory}': {exception.Message}"));
        }
    }

    // Why this Trial cannot speak for the Proposal and Baseline as they stand now, or null when it can.
    private static string? NotCurrent(MotifDatabase database, TrialExportReceipt receipt, ReadTrialDeltaRequest request,
        ReadingDeltaCounts counts)
    {
        if (counts.Measured == 0 && counts.Unmeasured == 0) return "The Trial measured no form, so it holds nothing to the expectations.";
        try
        {
            var job = new JobRepository(database).Get(receipt.JobId);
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
            var measured = TrialExportArtifact.ReadBaselineSemantic(database, receipt.JobId);
            var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(job.ProjectKey)?.Token;
            if (baseline is null || measured is null)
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
        MotifDatabase database, TrialExportReceipt receipt, ReadTrialDeltaRequest request, ManifestOptions options)
    {
        if (!options.AliasCreated) return (null, null);
        try
        {
            var proposalId = request.ProposalId ?? Trials.ProposalOf(
                new JobRepository(database).Get(receipt.JobId) ?? throw new InvalidDataException("The Trial job is gone."));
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
    private static EntryMergeMap EntryMerges(MotifDatabase database, TrialExportReceipt receipt, SortedSet<string> limitations)
    {
        try
        {
            if (TrialExportArtifact.ReadEntryMerges(database, receipt.JobId) is { } recorded) return EntryMergeMap.From(recorded);
            var job = new JobRepository(database).Get(receipt.JobId) ?? throw new InvalidDataException("The Trial job is gone.");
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

    private static void Collect(JsonElement word, List<ReadingDeltaInput> inputs, HashSet<string> unmeasured,
        Dictionary<string, string> unsegmentable, SortedSet<string> limitations)
    {
        var caseKey = word.GetProperty("caseKey").GetString()!;
        var negative = word.TryGetProperty("memberships", out var memberships) && memberships.EnumerateArray()
            .Any(item => item.TryGetProperty("role", out var role) && role.GetString() == "negative");
        foreach (var form in word.GetProperty("expandedForms").EnumerateArray())
        {
            var text = form.GetProperty("form").GetString()!.Normalize(NormalizationForm.FormC);
            var before = form.GetProperty("before");
            var after = form.GetProperty("after");
            if (UnsegmentableReason(before, after) is { } reason) unsegmentable.TryAdd(text, reason);
            if (!Finished(before) || !Finished(after)) { unmeasured.Add(text); limitations.Add("form-unfinished"); continue; }
            if (Readings(before) is not { } old || Readings(after) is not { } current)
            {
                unmeasured.Add(text);
                limitations.Add("reading-identity-unavailable");
                continue;
            }
            inputs.Add(new ReadingDeltaInput(text, caseKey, negative, old, current));
        }
    }

    // One side could not be segmented and neither side has a reading, so there is nothing to lose.
    private static string? UnsegmentableReason(JsonElement before, JsonElement after)
    {
        var reason = Unsegmentable(before) ?? Unsegmentable(after);
        return reason is not null && NoReadings(before) && NoReadings(after) ? reason : null;
    }

    private static string? Unsegmentable(JsonElement side) =>
        side.GetProperty("reasonCode").GetString() == TrialSkippedSibling.InventoryRejected ||
        side.GetProperty("parserCauses").EnumerateArray().Any(cause => cause.GetProperty("code").GetString() == TrialSkippedSibling.InvalidShape)
            ? TrialSkippedSibling.InventoryRejected : null;

    private static bool NoReadings(JsonElement side) => side.GetProperty("readings").GetArrayLength() == 0;

    private static bool Finished(JsonElement side) =>
        side.GetProperty("dispatched").GetBoolean() && side.GetProperty("complete").GetBoolean();

    // Guessed Readings never count; a Reading without a complete identity makes the form unmeasured.
    private static List<ReadingCopy>? Readings(JsonElement side)
    {
        var result = new List<ReadingCopy>();
        foreach (var reading in side.GetProperty("readings").EnumerateArray())
        {
            var acceptance = reading.GetProperty("acceptance").GetString();
            if (acceptance == "guessed") continue;
            if (acceptance != "lexicon-backed") return null;
            var signature = JsonSerializer.Deserialize<ReadingSignature>(reading.GetProperty("signature").GetRawText());
            if (signature is null || !ReadingManifestFormat.IsComplete(signature)) return null;
            result.Add(new ReadingCopy(signature.Id, signature));
        }
        return result;
    }

    private static CommandOutcome<ReadingDelta> Invalid(string message) => CommandOutcome<ReadingDelta>.Refused(
        new Refusal(RefusalCodes.TrialCheckInvalid, FailureReason.InvalidArgument, message));

    private static CommandOutcome<ReadingDelta> Unavailable(string message) => CommandOutcome<ReadingDelta>.Refused(
        new Refusal(RefusalCodes.TrialExportUnavailable, FailureReason.Refused, message));
}

/// <summary>How the manifests spell words and ids.</summary>
/// <param name="AliasCreated">Rename ids the Proposal creates to <c>created:N</c>, as the lane gate does.</param>
/// <param name="KeepCase">Keep each word as the Trial measured it; otherwise lower-case it, as the gate keys words.</param>
public sealed record ManifestOptions(bool AliasCreated = true, bool KeepCase = false);
