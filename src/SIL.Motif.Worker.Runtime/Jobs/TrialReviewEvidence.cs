using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>One attributed observation for a planned Trial case.</summary>
public sealed record TrialReviewObservation(string CaseKey, string Word, string Outcome, ParseWordEvidence? Morphology)
{
    /// <summary>Lowercase observations attributed to this input before an interrupted batch stopped.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ParseWordEvidence>? ExpandedForms { get; init; }

    /// <summary>Independent producer-attributed reasons that this case did not complete.</summary>
    public IReadOnlyList<string> StopReasons =>
        (Morphology?.TimedOut == true || Outcome == "timed-out" ? new[] { "time-limit" } : [])
        .Concat(Outcome == "capped" ? ["work-limit"] : [])
        .Concat(Outcome == "memory-capped" ? ["memory-limit"] : [])
        .Concat(Morphology?.Refusal is not null ? ["parser-refused"] : [])
        .Concat(Morphology?.InvalidShape == true ? ["invalid-evidence"] : []).ToArray();

    /// <summary>Distinguishes incomplete search and unavailable detail from a complete observation.</summary>
    public Completion Completion => StopReasons.Count != 0 || Morphology?.Capped == true ? Completion.Stopped :
        Morphology is null || Outcome == "skipped" && !Morphology.InvalidShape ? Completion.Unavailable :
            Morphology.Unavailable.Count != 0 ? Completion.Unavailable : Completion.Complete;
}

/// <summary>A run-level interruption without a guessed per-word cause.</summary>
public sealed record TrialReviewInterruption(string Side, string Code, IReadOnlyList<string> CompletedCaseKeys,
    IReadOnlyList<string> StoppedCaseKeys, IReadOnlyList<string> PendingCaseKeys);

/// <summary>Retained before and after observations for the exact captured Trial scope.</summary>
public sealed record TrialReviewLedger(string JobId, ReviewInputReference Inputs,
    IReadOnlyList<TrialReviewObservation> Before, IReadOnlyList<TrialReviewObservation> After,
    IReadOnlyList<TrialReviewInterruption> Interruptions)
{
    /// <summary>Baseline diagnostics captured by the same parser invocation policy as the candidate.</summary>
    public IReadOnlyList<GrammarWarning>? BeforeWarnings { get; init; }
    /// <summary>Candidate diagnostics paired with the retained Baseline diagnostics.</summary>
    public IReadOnlyList<GrammarWarning>? AfterWarnings { get; init; }
    /// <summary>The saved candidate file's exact bytes used for diagnostic trace binding.</summary>
    public string? CandidateFileDigest { get; init; }
    /// <summary>PanGloss's shadowed-alternates report for the candidate grammar, null when the check did not run.</summary>
    public SIL.Motif.Contract.Responses.ShadowedAlternatesReport? ShadowedAlternates { get; init; }
    /// <summary>The advisory Guide check of the post-Proposal scratch project, null when it could not run.</summary>
    public SIL.Motif.Contract.Responses.GdrCheckResponse? GdrSync { get; init; }
    /// <summary>The Guide's claims in the post-Proposal scratch project, which the Trial's changed words are tested against; null when none were read.</summary>
    public IReadOnlyList<SIL.Motif.Host.Gdr.GdrClaimScope>? GdrClaimScopes { get; init; }
    /// <summary>Recorded entry/sense merge remappings from the Trial's dry run, in step order.</summary>
    public IReadOnlyList<EntryMergeStep>? EntryMerges { get; init; }
}

/// <summary>Persists a Trial's attributed evidence independently of its terminal status.</summary>
public static class TrialReviewEvidence
{
    /// <summary>Stores partial before rows by content before the Trial job is queued.</summary>
    public static string StoreBefore(MotifDatabase database, IReadOnlyList<TrialReviewObservation> observations)
    {
        var directory = SIL.Motif.Host.MotifDataPaths.ReviewBefore(database.FullPath);
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            string digest;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 65536))
            {
                JsonSerializer.Serialize(stream, observations, MotifJson.CreateOptions());
            }
            using (var readStream = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.None, bufferSize: 65536))
            {
                digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(readStream));
            }
            var path = Path.Combine(directory, digest + ".json");
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
            using var verifyStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 65536);
            if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(verifyStream)) != digest)
                throw new InvalidDataException("Before evidence digest mismatch.");
            return digest;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>Reads content-bound partial before rows.</summary>
    public static IReadOnlyList<TrialReviewObservation> ReadBefore(MotifDatabase database, string digest)
    {
        if (digest.Length != 64 || digest.Any(character => !Uri.IsHexDigit(character)))
            throw new InvalidDataException("Invalid before evidence reference.");
        var bytes = File.ReadAllBytes(Path.Combine(SIL.Motif.Host.MotifDataPaths.ReviewBefore(database.FullPath), digest + ".json"));
        if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != digest)
            throw new InvalidDataException("Before evidence digest mismatch.");
        return JsonSerializer.Deserialize<TrialReviewObservation[]>(bytes, MotifJson.CreateOptions())
            ?? throw new InvalidDataException("Before evidence is empty.");
    }
    /// <summary>Reconstructs a Trial ledger from SQLite and retained before inputs without touching disk sidecars.</summary>
    internal static TrialReviewLedger? BuildFromStore(MotifDatabase database, string jobId)
    {
        var job = new JobRepository(database).Get(jobId) ?? throw new KeyNotFoundException("The Trial job is missing.");
        var input = TrialJobInput.Parse(job.InputJson);
        if (input.ReviewInputs is not { } reference) return null;
        var artifact = ReviewInputArtifacts.Read(database, reference);
        var inputs = artifact.Inputs;
        var ledger = new TrialReviewLedger(jobId, reference, [], [], []);
        if (input.ReviewBeforePartial is { } partial)
            ledger = ledger with
            {
                Before = ReadBefore(database, partial)
                    .GroupBy(item => item.CaseKey, StringComparer.Ordinal)
                    .Select(group => group.Last()).ToArray(),
            };
        var repository = new AssessmentRepository(database);
        foreach (var partition in input.ReviewBaselines ?? [])
        {
            var seenOwners = new HashSet<string>(StringComparer.Ordinal);
            var words = partition.AssessmentIds
                .Where(id => seenOwners.Add(repository.WordSetOwnerOf(id)))
                .SelectMany(id => repository.Get(id).Words ?? []);
            var observed = Observe(inputs,
                ReviewInputPartitions.ResolveCaseKeys(inputs, partition.WritingSystemId, partition.CaseKeys), words);
            ledger = ledger with
            {
                Before = ledger.Before.Count == 0
                    ? observed
                    : ledger.Before.Concat(observed)
                        .GroupBy(item => item.CaseKey, StringComparer.Ordinal)
                        .Select(group => group.Last()).ToArray(),
            };
        }
        if (artifact.BaselineFile is { } baselineFile && File.Exists(baselineFile))
            ledger = ledger with { Before = FreezeObservations(ledger.Before, baselineFile) };
        if (input.ReviewBeforeStopCode is { } stop)
            ledger = Interrupt(ledger, inputs, "before", stop);
        if (!string.IsNullOrWhiteSpace(job.ResultJson) &&
            TrialJobHandler.TryParseCompletionReview(job.ResultJson) is { } completion)
        {
            if (completion.ReviewAfter is not null)
            {
                var after = new List<TrialReviewObservation>();
                foreach (var partition in completion.ReviewAfter)
                {
                    var seenOwners = new HashSet<string>(StringComparer.Ordinal);
                    var words = partition.AssessmentIds
                        .Where(id => seenOwners.Add(repository.WordSetOwnerOf(id)))
                        .SelectMany(id => repository.Get(id).Words ?? []);
                    after.AddRange(Observe(inputs,
                        ReviewInputPartitions.ResolveCaseKeys(inputs, partition.WritingSystemId, partition.CaseKeys), words));
                }
                ledger = ledger with
                {
                    After = after.DistinctBy(item => item.CaseKey, StringComparer.Ordinal).ToArray(),
                };
            }
            ledger = ledger with
            {
                BeforeWarnings = completion.ReviewBeforeWarnings,
                AfterWarnings = completion.ReviewAfterWarnings,
                CandidateFileDigest = completion.ReviewCandidateFileDigest,
                ShadowedAlternates = completion.ReviewShadowedAlternates,
                GdrSync = completion.ReviewGdrSync,
                GdrClaimScopes = completion.ReviewGdrClaimScopes,
            };
        }
        return ledger;
    }

    /// <summary>Maps only producer-attributed word rows to the planned cases of one partition.</summary>
    public static IReadOnlyList<TrialReviewObservation> Observe(FrozenReviewInputs inputs,
        IReadOnlyCollection<string> caseKeys, IEnumerable<AssessedWord> words)
    {
        var selected = caseKeys.ToHashSet(StringComparer.Ordinal);
        var rows = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        foreach (var word in words) rows.TryAdd(word.Word, word);
        var observed = new List<TrialReviewObservation>(Math.Min(selected.Count, rows.Count));
        foreach (var item in inputs.Cases)
        {
            if (selected.Contains(item.CaseKey) && rows.TryGetValue(item.Word, out var row))
                observed.Add(new TrialReviewObservation(item.CaseKey, item.Word, row.Outcome, row.Morphology));
        }
        return observed;
    }

    /// <summary>Builds and enriches an interrupted Trial ledger from SQLite and retained before inputs.</summary>
    internal static TrialReviewLedger? BuildInterruptedLedger(MotifDatabase database, JobRecord job, Side side, string code)
    {
        var input = TrialJobInput.Parse(job.InputJson);
        if (input.ReviewInputs is not { } reference) return null;
        var artifact = ReviewInputArtifacts.Read(database, reference);
        var ledger = BuildFromStore(database, job.JobId)!;
        if (side == Side.After && !ledger.Interruptions.Any(item => item.Side == "after" && item.Code == code))
            ledger = Interrupt(ledger, artifact.Inputs, "after", code);
        return FreezeLedgerReadings(ledger, artifact.Inputs, artifact.BaselineFile, null);
    }

    internal static TrialReviewLedger FreezeLedgerReadings(
        TrialReviewLedger ledger, FrozenReviewInputs inputs, string? baselinePath, string? candidatePath) =>
        ledger with
        {
            Before = FreezeObservations(ledger.Before, baselinePath),
            After = FreezeObservations(ledger.After, candidatePath),
        };

    internal static IReadOnlyList<TrialReviewObservation> FreezeObservations(
        IReadOnlyList<TrialReviewObservation> rows, string? path)
    {
        static bool NeedsCapture(ParseAnalysis analysis) =>
            analysis.Morphs is { Count: > 0 } && analysis.Morphs.All(morph => morph is not null) &&
            analysis.MorphemeAcceptance is null;

        if (!rows.Any(r => r.Morphology?.Analyses?.Any(NeedsCapture) == true ||
            r.ExpandedForms?.Any(e => e.Analyses?.Any(NeedsCapture) == true) == true))
            return rows;
        using var project = path is not null && File.Exists(path) ? SIL.Motif.Host.Baselines.BaselineReadCache.Open(path) : null;
        var reader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(project?.Cache);
        ParseWordEvidence FreezeWord(ParseWordEvidence evidence) => evidence.Analyses.Any(NeedsCapture)
            ? evidence with { Analyses = evidence.Analyses.Select(item => NeedsCapture(item) ? reader.CaptureVerified(item) : item).ToArray() }
            : evidence;
        return rows.Select(row => row with
        {
            Morphology = row.Morphology is null ? null : FreezeWord(row.Morphology),
            ExpandedForms = row.ExpandedForms?.Select(FreezeWord).ToArray(),
        }).ToArray();
    }

    internal static AssessedWord PartialWord(ParseWordEvidence row) =>
        new(row.Word, row.InvalidShape ? "skipped" : row.TimedOut ? "timed-out" : row.Capped ? "stopped" :
            row.Analyses?.Count > 0 || row.Unavailable?.Count > 0 ? "analysed" : "no-analysis", []) { Morphology = row };

    internal static IReadOnlyList<ReadingAcceptance> MorphemeAcceptance(ParseAnalysis reading) =>
        reading.MorphemeAcceptance ?? reading.Morphs.Select(morph => morph.GuessedString is not null
            ? ReadingAcceptance.Guessed : ReadingAcceptance.Unresolved).ToArray();

    /// <summary>The Reading-level verdict: guessed if any morpheme was guessed, lexicon-backed only when all resolve.</summary>
    internal static ReadingAcceptance Acceptance(IReadOnlyList<ReadingAcceptance> morphs) =>
        morphs.Contains(ReadingAcceptance.Guessed) ? ReadingAcceptance.Guessed :
        morphs.Count == 0 || morphs.Contains(ReadingAcceptance.Unresolved) ? ReadingAcceptance.Unresolved :
        ReadingAcceptance.LexiconBacked;

    internal static EntryMergeStep ToEntryMergeStep(JsonElement step)
    {
        Dictionary<string, string> Table(string name) => step.TryGetProperty(name, out var table) &&
            table.ValueKind == JsonValueKind.Object
            ? table.EnumerateObject().ToDictionary(item => item.Name, item => item.Value.GetString()!, StringComparer.Ordinal) : [];
        return new EntryMergeStep(step.GetProperty("entry").GetString()!,
            step.GetProperty("into").GetString()!, Table("msas"), Table("allomorphs"), Table("senses"));
    }

    /// <summary>Records an interruption without assigning it to undispatched or unattributed cases.</summary>
    public static TrialReviewLedger Interrupt(TrialReviewLedger ledger, FrozenReviewInputs inputs, string side, string code)
    {
        var observations = side == "before" ? ledger.Before : ledger.After;
        var completed = observations.Where(item => item.Completion == Completion.Complete)
            .Select(item => item.CaseKey).ToHashSet(StringComparer.Ordinal);
        var stopped = observations.Where(item => item.Completion == Completion.Stopped)
            .Select(item => item.CaseKey).ToHashSet(StringComparer.Ordinal);
        var interruption = new TrialReviewInterruption(side, code, completed.Order(StringComparer.Ordinal).ToArray(),
            stopped.Order(StringComparer.Ordinal).ToArray(), inputs.Cases.Select(item => item.CaseKey)
                .Where(key => !completed.Contains(key) && !stopped.Contains(key)).Order(StringComparer.Ordinal).ToArray());
        return ledger with { Interruptions = [.. ledger.Interruptions, interruption] };
    }
}
