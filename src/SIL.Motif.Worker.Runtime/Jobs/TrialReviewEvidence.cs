using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>One attributed observation for a planned Trial case.</summary>
public sealed record TrialReviewObservation(string CaseKey, string Word, string Outcome, ParseWordEvidence? Morphology)
{
    /// <summary>Lowercase observations attributed to this input before an interrupted batch stopped.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ParseWordEvidence>? ExpandedForms { get; init; }

    // The evidence a gate may judge; a killed parser leaves none.
    internal ParseWordEvidence? Judged => Outcome == ReviewCaseClassifier.KilledOutcome ? null : Morphology;

    /// <summary>Independent producer-attributed reasons that this case did not complete.</summary>
    public IReadOnlyList<string> StopReasons => Outcome == ReviewCaseClassifier.KilledOutcome ? [ReviewCaseClassifier.KilledReason] :
        (Morphology?.TimedOut == true || Outcome == "timed-out" ? new[] { "time-limit" } : [])
        // A word that hit both limits is stored as timed out. The time reason keeps it from counting as capped only.
        .Concat(Outcome == "capped" || ParseEnding.Of(Outcome, Morphology) is { HitTimeLimit: true, HitWorkLimit: true }
            ? [Morphology?.DepthCapped == true ? ParseEnding.Depth : "work-limit"] : [])
        .Concat(Outcome == "memory-capped" ? ["memory-limit"] : [])
        .Concat(Morphology?.Refusal is not null ? ["parser-refused"] : [])
        .Concat(Morphology?.InvalidShape == true ? ["invalid-evidence"] : []).ToArray();

    /// <summary>Distinguishes incomplete search and unavailable detail from a complete observation.</summary>
    public Completion Completion => Outcome == ReviewCaseClassifier.KilledOutcome ? Completion.NotMeasured :
        StopReasons.Count != 0 || Morphology?.Capped == true ? Completion.Stopped :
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
        var beforeRows = ReadStoreSide(repository, inputs, ledger.Before,
            (input.ReviewBaselines ?? []).Select(p => (p.WritingSystemId, (IReadOnlyList<string>?)p.CaseKeys, (IReadOnlyList<string>)p.AssessmentIds)));
        ledger = ledger with { Before = beforeRows };
        if (artifact.BaselineFile is { } baselineFile && File.Exists(baselineFile))
            ledger = ledger with { Before = FreezeObservations(ledger.Before, baselineFile) };
        if (input.ReviewBeforeStopCode is { } stop)
            ledger = Interrupt(ledger, inputs, "before", stop);
        if (!string.IsNullOrWhiteSpace(job.ResultJson) &&
            TrialJobHandler.TryParseCompletionReview(job.ResultJson) is { } completion)
        {
            if (completion.ReviewAfter is not null)
            {
                var afterRows = ReadStoreSide(repository, inputs, [],
                    completion.ReviewAfter.Select(p => (p.WritingSystemId, (IReadOnlyList<string>?)p.CaseKeys, (IReadOnlyList<string>)p.AssessmentIds)));
                ledger = ledger with { After = afterRows };
            }
            ledger = ledger with
            {
                BeforeWarnings = completion.ReviewBeforeWarnings,
                AfterWarnings = completion.ReviewAfterWarnings,
                CandidateFileDigest = completion.ReviewCandidateFileDigest,
                ShadowedAlternates = completion.ReviewShadowedAlternates,
                GdrSync = completion.ReviewGdrSync,
                GdrClaimScopes = completion.ReviewGdrClaimScopes,
                EntryMerges = completion.ReviewEntryMerges,
            };
        }
        return ledger;
    }

    private static IReadOnlyList<TrialReviewObservation> ReadStoreSide(
        AssessmentRepository repository,
        FrozenReviewInputs inputs,
        IReadOnlyList<TrialReviewObservation> initial,
        IEnumerable<(string? WritingSystemId, IReadOnlyList<string>? CaseKeys, IReadOnlyList<string> AssessmentIds)> partitions)
    {
        var merged = new Dictionary<string, TrialReviewObservation>(StringComparer.Ordinal);
        foreach (var obs in initial) merged[obs.CaseKey] = obs;
        foreach (var (ws, caseKeys, assessmentIds) in partitions)
        {
            var seenOwners = new HashSet<string>(StringComparer.Ordinal);
            var words = assessmentIds
                .Where(id => seenOwners.Add(repository.WordSetOwnerOf(id)))
                .SelectMany(id => repository.GetForTrialBefore(id).Words ?? []);
            var observed = Observe(inputs, ReviewInputPartitions.ResolveCaseKeys(inputs, ws, caseKeys), words);
            foreach (var obs in observed)
            {
                if (!merged.TryGetValue(obs.CaseKey, out var held) ||
                    (obs.Completion == Completion.Complete) || (held.Completion != Completion.Complete))
                    merged[obs.CaseKey] = obs;
            }
        }
        return merged.Values.ToArray();
    }

    /// <summary>Maps only producer-attributed word rows to the planned cases of one partition.</summary>
    public static IReadOnlyList<TrialReviewObservation> Observe(FrozenReviewInputs inputs,
        IReadOnlyCollection<string> caseKeys, IEnumerable<AssessedWord> words)
    {
        var selected = caseKeys.ToHashSet(StringComparer.Ordinal);
        var rows = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        foreach (var word in words)
            if (!rows.TryGetValue(word.Word, out var held) || OutranksWord(word, held))
                rows[word.Word] = word;
        var observed = new List<TrialReviewObservation>(Math.Min(selected.Count, rows.Count));
        foreach (var item in inputs.Cases)
        {
            if (selected.Contains(item.CaseKey) && rows.TryGetValue(item.Word, out var row))
                observed.Add(new TrialReviewObservation(item.CaseKey, item.Word, row.Outcome, row.Morphology));
        }
        return observed;
    }

    internal static (Dictionary<string, IReadOnlyList<string>> ByWs, List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> List)
        ResolvePartitions<T>(IEnumerable<T>? partitions, Func<T, string?> wsOf, Func<T, IReadOnlyList<string>> idsOf, IReadOnlyList<string>? fallbackIds)
    {
        var byWs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var list = new List<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)>();
        if (partitions is not null)
        {
            foreach (var part in partitions)
            {
                var ws = wsOf(part);
                var ids = idsOf(part);
                byWs[ws ?? ""] = ids;
                list.Add((ws, ids));
            }
        }
        if (list.Count == 0 && fallbackIds is { Count: > 0 })
        {
            byWs[""] = fallbackIds;
            list.Add((null, fallbackIds));
        }
        return (byWs, list);
    }

    internal static bool IsWordComplete(AssessedWord? row)
    {
        if (row?.Morphology is not { } morphology || row.Outcome == ReviewCaseClassifier.KilledOutcome) return false;
        if (ReviewCaseClassifier.InventoryRejected(morphology, row.Word)) return true;
        return ReviewCaseClassifier.Observe(morphology, row.Word).Complete &&
               row.Outcome is not ("timed-out" or "memory-capped" or "capped" or "skipped" or "stopped");
    }

    internal static bool OutranksWord(AssessedWord candidate, AssessedWord? held) =>
        held is null || IsWordComplete(candidate).CompareTo(IsWordComplete(held)) >= 0;

    internal static bool OutranksRawRow(WordLayers.RawRow candidate, WordLayers.RawRow held) =>
        candidate.IsComplete.CompareTo(held.IsComplete) >= 0;

    /// <summary>The better of a form's assessed row and the row a case's observation retained for it.</summary>
    internal static AssessedWord? Best(AssessedWord? assessed, TrialReviewObservation? observation, string form) =>
        ResolvePartialWord(observation, form) is { } retained && OutranksWord(retained, assessed) ? retained : assessed;

    /// <summary>What both sides show of one lowercase form of a case's word.</summary>
    internal readonly record struct LowercaseTwin(string Form, bool Measured, bool RejectedBoth, bool Lost, bool ParsedBefore,
        bool Accepted, bool ParsedAfter = false, bool AfterMeasured = false, bool BeforeMeasured = false, bool AfterRejected = false)
    {
        internal static LowercaseTwin Of(string form, AssessedWord? before, AssessedWord? after)
        {
            var oldRejected = before is not null && ReviewCaseClassifier.InventoryRejected(before.Morphology, before.Word);
            var newRejected = after is not null && ReviewCaseClassifier.InventoryRejected(after.Morphology, after.Word);
            var oldCount = before?.Morphology?.Analyses?.Count ?? 0;
            var newCount = after?.Morphology?.Analyses?.Count ?? 0;
            var beforeComplete = IsWordComplete(before);
            return new LowercaseTwin(form, beforeComplete && IsWordComplete(after) && (!newRejected || oldRejected),
                oldRejected && newRejected, oldCount > 0 && newCount == 0, oldCount > 0,
                beforeComplete && oldCount == 0 && newCount > 0,
                newCount > 0, IsWordComplete(after) || newRejected,
                beforeComplete, newRejected);
        }
    }

    internal enum ReadingIdentity { Ignored, Identified, Unidentified }

    /// <summary>
    /// Whether a stored reading counts when two sides are compared: a guessed one and one without morphs do not, and
    /// one that is not wholly lexicon-backed, or whose signature is incomplete, has no identity.
    /// </summary>
    internal static ReadingIdentity Classify(ParseAnalysis? analysis,
        out SIL.Motif.Contract.HandAnalysis.ReadingSignature? signature)
    {
        signature = null;
        if (analysis?.Morphs is not { Count: > 0 } || !analysis.Morphs.All(morph => morph is not null))
            return ReadingIdentity.Ignored;
        var acceptance = Acceptance(MorphemeAcceptance(analysis));
        if (acceptance == ReadingAcceptance.Guessed) return ReadingIdentity.Ignored;
        if (acceptance != ReadingAcceptance.LexiconBacked) return ReadingIdentity.Unidentified;
        var read = analysis.Signature ?? new SIL.Motif.Host.PanGloss.ReadingSignatureReader(null).Read(analysis);
        if (!ReadingManifestFormat.IsComplete(read)) return ReadingIdentity.Unidentified;
        signature = read;
        return ReadingIdentity.Identified;
    }

    internal static bool TryReadLexiconReadings(ParseWordEvidence? morphology, out List<ReadingCopy> readings)
    {
        readings = [];
        if (morphology?.Analyses is not { Count: > 0 } analyses) return true;
        foreach (var analysis in analyses)
        {
            var identity = Classify(analysis, out var signature);
            if (identity == ReadingIdentity.Unidentified) return false;
            if (signature is not null) readings.Add(new ReadingCopy(signature.Id, signature, Repeats(analysis, signature)));
        }
        return true;
    }

    // A signature names each morph of the analysis once, in order, so a repeat takes its first mention's entry.
    private static IReadOnlyList<string>? Repeats(ParseAnalysis analysis,
        SIL.Motif.Contract.HandAnalysis.ReadingSignature signature)
    {
        if (analysis.Occurrences is not { } lists || SIL.Motif.Contract.Responses.ShownMorphs.Repeated(
                analysis.Morphs.Select(morph => morph.Msa), lists.Select(list => list.Select(morph => morph.Msa))).Count == 0)
            return null;
        var entries = analysis.Morphs.Zip(signature.Morphemes).DistinctBy(pair => Held(pair.First))
            .ToDictionary(pair => Held(pair.First), pair => pair.Second.EntryId ?? "");
        return [.. lists.Select(list => string.Join(" + ", list.Select(morph => entries.GetValueOrDefault(Held(morph), "?"))))];

        static (string?, string?, string?) Held(ParseMorph morph) => (morph.Form, morph.Msa, morph.InflType);
    }

    internal static (HashSet<string> PartitionsWithDispatch, HashSet<(string? WritingSystem, string Form)> Dispatched)
        ReadBeforeDispatches(MotifDatabase database, IReadOnlyList<TrialBeforeDispatch>? batches)
    {
        var partitions = new HashSet<string>(StringComparer.Ordinal);
        var dispatched = new HashSet<(string? WritingSystem, string Form)>();
        foreach (var batch in batches ?? [])
        {
            partitions.Add(batch.WritingSystemId ?? "");
            if (batch.WordList is { } wordList)
                foreach (var form in JobWordLists.Read(database, wordList))
                    dispatched.Add((batch.WritingSystemId, form));
        }
        return (partitions, dispatched);
    }

    internal static Dictionary<string, TrialReviewObservation> ReadBeforePartialMap(
        MotifDatabase database, string? digest, bool ignoreMissing = false)
    {
        var map = new Dictionary<string, TrialReviewObservation>(StringComparer.Ordinal);
        if (digest is null) return map;
        try
        {
            foreach (var obs in ReadBefore(database, digest))
                map[obs.CaseKey] = obs;
        }
        catch (Exception exception) when (ignoreMissing && exception is IOException or InvalidDataException or JsonException) { }
        return map;
    }

    internal static AssessedWord? ResolvePartialWord(TrialReviewObservation? partial, string form, string? lowercaseOf = null)
    {
        if (partial is null) return null;
        if (string.Equals(form, partial.Word, StringComparison.Ordinal) && partial.Morphology is not null)
            return PartialWord(partial.Morphology) with { Outcome = partial.Outcome };
        if (partial.ExpandedForms?.FirstOrDefault(e => string.Equals(e.Word, form, StringComparison.Ordinal)) is { } exp)
            return PartialWord(exp) with { LowercaseOf = lowercaseOf };
        return null;
    }

    internal static bool LoadPartitionRawRows(
        AssessmentRepository repository,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions,
        Func<string?, IReadOnlySet<string>?> formsForWs,
        Dictionary<(string? WritingSystemId, string Word), WordLayers.RawRow> target,
        bool ignoreMissing = false)
    {
        var allLoaded = true;
        foreach (var (ws, ids) in partitions)
        {
            if (formsForWs(ws) is not { Count: > 0 } words) continue;
            foreach (var id in ids)
            {
                try
                {
                    foreach (var (_, row) in repository.ReadRawRows(id, words))
                        if (!target.TryGetValue((ws, row.Word), out var held) || OutranksRawRow(row, held))
                            target[(ws, row.Word)] = row;
                }
                catch (Exception exception) when (ignoreMissing && exception is KeyNotFoundException or AssessmentExpiredException or InvalidDataException)
                {
                    allLoaded = false;
                }
            }
        }
        return allLoaded;
    }

    internal static bool LoadPartitionWords(
        AssessmentRepository repository,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions,
        Func<string?, IReadOnlySet<string>?> formsForWs,
        Dictionary<(string? WritingSystemId, string Word), AssessedWord> target,
        bool ignoreMissing = false)
    {
        var allLoaded = true;
        foreach (var (ws, ids) in partitions)
        {
            if (formsForWs(ws) is not { Count: > 0 } words) continue;
            foreach (var id in ids)
            {
                try
                {
                    foreach (var w in repository.ReadWords(id, words))
                        if (!target.TryGetValue((ws, w.Word), out var held) || OutranksWord(w, held))
                            target[(ws, w.Word)] = w;
                }
                catch (Exception exception) when (ignoreMissing && exception is KeyNotFoundException or AssessmentExpiredException or InvalidDataException)
                {
                    allLoaded = false;
                }
            }
        }
        return allLoaded;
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
            After = FreezeObservations(ledger.After, candidatePath, candidate: true),
        };

    internal static IReadOnlyList<TrialReviewObservation> FreezeObservations(
        IReadOnlyList<TrialReviewObservation> rows, string? path, bool candidate = false)
    {
        static bool NeedsCapture(ParseAnalysis analysis) =>
            analysis.Morphs is { Count: > 0 } && analysis.Morphs.All(morph => morph is not null) &&
            analysis.MorphemeAcceptance is null;

        if (!rows.Any(r => r.Morphology?.Analyses?.Any(NeedsCapture) == true ||
            r.ExpandedForms?.Any(e => e.Analyses?.Any(NeedsCapture) == true) == true))
            return rows;
        using var project = path is null || !File.Exists(path) ? null
            // A saved candidate is not written again; its link is staged beside the job's folder, on its volume.
            : candidate ? BaselineReadCache.OpenFinished(path,
                BaselineScratchFactory.StagingRootFor(Path.GetDirectoryName(Path.GetDirectoryName(path))!))
            : BaselineReadCache.Open(path);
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
        new(row.Word, row.InvalidShape ? "skipped" : row.TimedOut ? "timed-out" :
            row.MemoryCapped ? "memory-capped" : row.Capped ? "capped" :
            row.Analyses?.Count > 0 || row.Unavailable?.Count > 0 ? "analysed" : "no-analysis", []) { Morphology = row };

    internal static IReadOnlyList<ReadingAcceptance> MorphemeAcceptance(ParseAnalysis reading) =>
        reading.MorphemeAcceptance ?? reading.Morphs.Select(morph => morph.GuessedString is not null
            ? ReadingAcceptance.Guessed : ReadingAcceptance.Unresolved).ToArray();

    /// <summary>The Reading-level verdict: guessed if any morpheme was guessed, lexicon-backed only when all resolve.</summary>
    internal static ReadingAcceptance Acceptance(IReadOnlyList<ReadingAcceptance> morphs) =>
        morphs.Contains(ReadingAcceptance.Guessed) ? ReadingAcceptance.Guessed :
        morphs.Count == 0 || morphs.Contains(ReadingAcceptance.Unresolved) ? ReadingAcceptance.Unresolved :
        ReadingAcceptance.LexiconBacked;

    /// <summary>The entry and sense merges a change recorded while it ran.</summary>
    internal static EntryMergeStep[] EntryMergesIn(IEnumerable<SIL.Motif.Model.Effects.ExpectedEffect> effects) => effects
        .Where(effect => effect.Recorded is { } recorded && recorded.ValueKind == JsonValueKind.Object &&
            recorded.TryGetProperty("entry", out _))
        .Select(effect => ToEntryMergeStep(effect.Recorded!.Value))
        .ToArray();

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
