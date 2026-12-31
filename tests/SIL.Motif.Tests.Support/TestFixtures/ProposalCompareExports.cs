using System.Collections.Immutable;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Builds completed Trial jobs with retained Assessments and ReviewReports, so comparisons run over exact, known readings.</summary>
public static class ProposalCompareExports
{
    /// <summary>One expanded form's observation: the reading numbers before and after, and whether each side finished.</summary>
    public sealed record FormSpec(string Form, int[] Before, int[] After, string? WritingSystemId = "ws",
        bool Dispatched = true, bool Complete = true)
    {
        /// <summary>The reading numbers of the word's lowercase form on each side, when the Trial parsed it too.</summary>
        public (int[] Before, int[] After)? Lowercase { get; init; }

        /// <summary>Real Reading signatures for the before side, replacing the numbered ones when set.</summary>
        public IReadOnlyList<ReadingSignature>? BeforeSignatures { get; init; }

        /// <summary>Real Reading signatures for the after side, replacing the numbered ones when set.</summary>
        public IReadOnlyList<ReadingSignature>? AfterSignatures { get; init; }

        /// <summary>Gives the after side one retained reading whose signature is missing, as damaged evidence would.</summary>
        public bool AfterReadingWithoutSignature { get; init; }

        /// <summary>The phoneme inventory could not segment the word on the before side.</summary>
        public bool BeforeRejected { get; init; }

        /// <summary>The phoneme inventory could not segment the word on the after side.</summary>
        public bool AfterRejected { get; init; }

        /// <summary>The after side hit the parser work limit with no reading; the before side finished.</summary>
        public bool AfterCapped { get; init; }

        /// <summary>Changes the after side's stored evidence, as a parse that stopped would leave it.</summary>
        public Func<ParseWordEvidence, ParseWordEvidence>? AfterAs { get; init; }

        /// <summary>The same for the lowercase form's after side.</summary>
        public Func<ParseWordEvidence, ParseWordEvidence>? LowercaseAfterAs { get; init; }

        /// <summary>The run stopped before storing the lowercase form's after row, so only its partial row is kept.</summary>
        public bool LowercaseAfterInterrupted { get; init; }

        /// <summary>The exact stored rows of both sides, replacing all the above; a null side holds no row for the word.</summary>
        public (AssessedWord? Before, AssessedWord? After)? Rows { get; init; }

        /// <summary>The stored lowercase-form rows that go with <see cref="Rows"/>.</summary>
        public (ParseWordEvidence[] Before, ParseWordEvidence[] After)? LowercaseRows { get; init; }
    }

    /// <summary>Records the project's current Baseline as the one <see cref="AddTrial"/> measures with the same fill.</summary>
    public static void RecordCurrentBaseline(MotifDatabase database, ProjectLocator project, char fill = 'a')
    {
        var digest = BaselineDigest(fill);
        new SIL.Motif.Worker.Baselines.BaselineRepository(database).Record(ProjectWorkspaceKey.Compute(project),
            new SIL.Motif.Worker.Baselines.BaselinePublication(MachineScope.TempRoot, MachineScope.Scratch("baseline.zip"),
                new SIL.Motif.Contract.Baselines.BaselineToken("project", digest, "test", "2026-01-01T00:00:00Z", digest)),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestTextWords.Empty);
    }

    /// <summary>Gives the project's current Baseline the digest <see cref="AddTrial"/> measures with, keeping its real files so the Guide still reads.</summary>
    public static void RelabelCurrentBaseline(MotifDatabase database, ProjectLocator project, char fill = 'a')
    {
        var key = ProjectWorkspaceKey.Compute(project);
        var repository = new SIL.Motif.Worker.Baselines.BaselineRepository(database);
        var current = repository.GetCurrent(key) ?? throw new InvalidOperationException("The project has no Baseline to relabel.");
        var digest = BaselineDigest(fill);
        repository.Record(key, new SIL.Motif.Worker.Baselines.BaselinePublication(current.RootDirectory, current.FwDataPath,
            new SIL.Motif.Contract.Baselines.BaselineToken("project", digest, "test", "2026-01-01T00:00:00Z", digest)),
            DateTimeOffset.UtcNow, current.SourceLastWriteUtc, TestTextWords.Empty);
    }

    public static string BaselineDigest(char fill) => "sha256:" + new string(fill, 64);

    public static string ReadingId(int number) => Signature(number).Id;

    // The contract map names exactly the groups the operation kinds use.
    private static Dictionary<string, string> GroupsUsed(IReadOnlyList<object>? operations) => (operations ?? [])
        .Select(item => JsonSerializer.SerializeToElement(item).GetProperty("kind").GetString()!.Split('/')[0])
        .Distinct().ToDictionary(group => group, _ => "1.0");

    /// <summary>Publishes one completed Trial for a new Proposal and returns the Proposal ID.</summary>
    public static string AddTrial(MotifDatabase database, ProjectLocator project, IEnumerable<FormSpec> forms,
        string? proposalId = null, char baseline = 'a', int minute = 0, bool completed = true,
        string? sample = null, string? wordListDigest = null, int second = 0, string? jobId = null,
        string? parserBefore = null, string? parserAfter = null, IReadOnlyList<object>? operations = null,
        IReadOnlyList<string>? expectedLosses = null,
        IReadOnlyList<string>? expectedGoldDoubled = null, IReadOnlyList<JsonElement>? entryMerges = null,
        IReadOnlyList<string>? expectedGain = null, bool frozenAffected = false,
        IReadOnlyList<string>? expectedCapped = null, Func<FrozenReviewInputs, FrozenReviewInputs>? freeze = null,
        IReadOnlyList<string>? canaryWords = null,
        SIL.Motif.Contract.Responses.TrialAffected? affected = null, IReadOnlyList<string>? expectedOpen = null,
        string? expectedWork = null, IReadOnlyList<string>? expectedLostReadings = null, bool forApply = false)
    {
        proposalId ??= CanonicalId.Mint("proposal/").Value;
        jobId ??= "job/" + Guid.NewGuid().ToString("D");
        var key = ProjectWorkspaceKey.Compute(project);
        var proposalJson = JsonSerializer.Serialize(new
        {
            contractVersions = GroupsUsed(operations),
            proposalId,
            operations = operations ?? (IReadOnlyList<object>)Array.Empty<object>(),
        });
        var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null)
        {
            Build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
            Sample = sample,
            WordListDigest = wordListDigest,
            ExpectedLosses = expectedLosses,
            ExpectedGoldDoubled = expectedGoldDoubled,
            ExpectedGain = expectedGain,
            ExpectedCapped = expectedCapped,
            ExpectedOpen = expectedOpen,
            ExpectedWork = expectedWork,
            ExpectedLostReadings = expectedLostReadings,
            Affected = affected ?? (frozenAffected ? ReviewAcceptanceFixture.SampleAffected : null),
            Canary = frozenAffected ? ReviewAcceptanceFixture.SampleCanary : null,
            CanaryList = canaryWords is null ? null : SIL.Motif.Worker.Jobs.JobWordLists.Store(database, canaryWords),
        };
        var created = new DateTimeOffset(2026, 1, 1, 0, minute, second, TimeSpan.Zero).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ");
        new JobRepository(database).RecordInterrupted(jobId, key, "trial", JsonSerializer.Serialize(input, MotifJson.CreateOptions()),
            "{}", created, JobStatus.Failed);
        if (completed)
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Jobs SET Status='completed', FailureCategory='none' WHERE JobId=$id;";
            command.Parameters.AddWithValue("$id", jobId);
            command.ExecuteNonQuery();
        }
        SaveProposal(database, proposalId, proposalJson);
        PublishExport(database, jobId, proposalId, forms, baseline, parserBefore, parserAfter, entryMerges, freeze, forApply);
        return proposalId;
    }

    /// <summary>Stores <paramref name="dropped"/> in the completed result of the Trial job <paramref name="jobId"/>.</summary>
    public static void RecordDroppedGrammar(MotifDatabase database, string jobId,
        SIL.Motif.Contract.Responses.DroppedGrammar dropped)
    {
        var job = new JobRepository(database).Get(jobId) ?? throw new InvalidOperationException($"Job '{jobId}' not found.");
        var result = System.Text.Json.Nodes.JsonNode.Parse(job.ResultJson ?? "{}")!.AsObject();
        var digest = BaselineDigest('a');
        result["baselineToken"] ??= JsonSerializer.SerializeToNode(
            new BaselineToken("project", digest, "test", "2026-01-01T00:00:00Z", digest), MotifJson.CreateOptions());
        result["assessmentIds"] ??= new System.Text.Json.Nodes.JsonArray();
        result["droppedGrammar"] = JsonSerializer.SerializeToNode(dropped, MotifJson.CreateOptions());
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET Status='completed', FailureCategory='none', ResultJson=$result WHERE JobId=$id;";
        command.Parameters.AddWithValue("$result", result.ToJsonString());
        command.Parameters.AddWithValue("$id", jobId);
        command.ExecuteNonQuery();
    }

    /// <summary>Emptied templates with long names, as many findings as a Trial's stored result keeps.</summary>
    public static SIL.Motif.Contract.Responses.DroppedGrammar ManyEmptiedTemplates()
    {
        var name = string.Concat(Enumerable.Repeat("\u0bb5\u0bbf\u0ba9\u0bc8\u0b9a\u0bcd\u0b9a\u0bca\u0bb2\u0bcd ", 20));
        var findings = Enumerable.Range(0, SIL.Motif.Contract.Responses.DroppedGrammar.MaxFindings).Select(index =>
            new SIL.Motif.Contract.Responses.DroppedGrammarFinding("grammar.template.no-slots",
                [new SIL.Motif.Contract.Responses.DroppedGrammarObject(CanonicalId.Mint().Value, "MoInflAffixTemplate", name + index, null)],
                name + " has no slots.")).ToArray();
        return new(findings, 0);
    }

    /// <summary>
    /// Publishes the retained Assessments and ReviewReport provenance for <paramref name="jobId"/>.
    /// <paramref name="forApply"/> also records what Apply reads of a Trial: each run's Correctness Assessment, the
    /// before run as current, and a dropped-grammar check that found nothing.
    /// </summary>
    public static void PublishExport(MotifDatabase database, string jobId, string proposalId, IEnumerable<FormSpec> forms,
        char baseline = 'a', string? parserBefore = null, string? parserAfter = null, IReadOnlyList<JsonElement>? entryMerges = null,
        Func<FrozenReviewInputs, FrozenReviewInputs>? freeze = null, bool forApply = false)
    {
        var list = forms.ToList();
        var jobRepo = new JobRepository(database);
        var job = jobRepo.Get(jobId) ?? throw new InvalidOperationException($"Job '{jobId}' not found.");
        var existingInput = TrialJobInput.Parse(job.InputJson);
        var digest = BaselineDigest(baseline);
        var baselineToken = new BaselineToken("project", digest, "test", "2026-01-01T00:00:00Z", digest);

        var cases = list.Select((spec, index) =>
            new ReviewPlannedCase("case/" + index, "key/" + spec.Form, spec.Form, spec.WritingSystemId, null, [], [])).ToArray();
        var inputs = new FrozenReviewInputs(job.ProjectKey, proposalId, "scope-" + jobId, "manifest-" + jobId, null, [], [], cases);
        inputs = freeze?.Invoke(inputs) ?? inputs;
        var inputRef = ReviewInputArtifacts.Store(database,
            new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baselineToken });

        var assessmentRepo = new AssessmentRepository(database);
        var beforePartitions = new List<ReviewBaselinePartition>();
        var afterPartitions = new List<ReviewAfterPartition>();
        var beforeObs = new List<TrialReviewObservation>();
        var afterObs = new List<TrialReviewObservation>();
        var beforeAssessmentIds = new List<string>();
        var afterAssessmentIds = new List<string>();
        var measuredCount = 0;
        var parsedBeforeCount = 0;
        var allComplete = true;
        var runTag = Guid.NewGuid().ToString("N")[..12];

        var byWs = list.Select((spec, index) => (spec, index))
            .GroupBy(item => item.spec.WritingSystemId ?? "", StringComparer.Ordinal)
            .ToArray();

        foreach (var group in byWs)
        {
            var ws = group.Key.Length == 0 ? null : group.Key;
            var caseKeys = group.Select(item => "case/" + item.index).ToArray();
            var wordStrings = group.Select(item => item.spec.Form).Distinct(StringComparer.Ordinal).ToArray();
            var selection = Selection.Create("export-" + runTag, wordStrings);
            var beforeWords = new List<AssessedWord>();
            var afterWords = new List<AssessedWord>();

            foreach (var (spec, index) in group)
            {
                var caseKey = "case/" + index;
                if (spec.Rows is var (before, after))
                {
                    if (before is not null) beforeWords.Add(before);
                    if (after is not null) afterWords.Add(after);
                    beforeObs.Add(new TrialReviewObservation(caseKey, spec.Form, before?.Outcome ?? "not-measured", before?.Morphology)
                        { ExpandedForms = spec.LowercaseRows?.Before });
                    afterObs.Add(new TrialReviewObservation(caseKey, spec.Form, after?.Outcome ?? "not-measured", after?.Morphology)
                        { ExpandedForms = spec.LowercaseRows?.After });
                    continue;
                }
                var bEvidence = BuildEvidence(spec, spec.Before, spec.BeforeSignatures, withoutSignature: false);
                var aEvidence = BuildEvidence(spec, spec.After, spec.AfterSignatures, spec.AfterReadingWithoutSignature);

                if (spec.BeforeRejected) bEvidence = bEvidence with { InvalidShape = true, Analyses = [] };
                if (spec.AfterRejected) aEvidence = aEvidence with { InvalidShape = true, Analyses = [] };
                if (spec.AfterCapped) aEvidence = aEvidence with { Capped = true, Analyses = [] };
                if (spec.AfterAs is { } stop) aEvidence = stop(aEvidence);

                if (spec.Dispatched)
                {
                    var bOutcome = !spec.Complete ? "capped" : bEvidence.Analyses.Count > 0 ? "analysed" : "no-analysis";
                    var aOutcome = !spec.Complete ? "capped" : spec.AfterCapped || aEvidence.Capped ? "capped" : aEvidence.TimedOut ? "timed-out" : aEvidence.Analyses.Count > 0 ? "analysed" : "no-analysis";
                    beforeWords.Add(new AssessedWord(spec.Form, bOutcome, []) { Morphology = bEvidence });
                    afterWords.Add(new AssessedWord(spec.Form, aOutcome, []) { Morphology = aEvidence });
                    ParseWordEvidence[]? Lower(int[]? numbers) => numbers is null ? null :
                        [BuildEvidence(spec with { Form = spec.Form.ToLowerInvariant() }, numbers, null, withoutSignature: false)];
                    beforeObs.Add(new TrialReviewObservation(caseKey, spec.Form, bOutcome, bEvidence)
                        { ExpandedForms = Lower(spec.Lowercase?.Before) });
                    var lowerAfter = Lower(spec.Lowercase?.After);
                    if (spec.LowercaseAfterAs is { } lowerStop && lowerAfter is not null)
                    {
                        lowerAfter = lowerAfter.Select(lowerStop).ToArray();
                        // A finished run keeps the after form only as its own row, which says why it stopped.
                        foreach (var row in spec.LowercaseAfterInterrupted ? [] : lowerAfter)
                            afterWords.Add(new AssessedWord(row.Word, row.Capped ? "capped" : row.TimedOut ? "timed-out" : "analysed",
                                []) { Morphology = row, LowercaseOf = spec.Form });
                    }
                    afterObs.Add(new TrialReviewObservation(caseKey, spec.Form, aOutcome, aEvidence)
                        { ExpandedForms = spec.LowercaseAfterAs is null || spec.LowercaseAfterInterrupted ? lowerAfter : null });
                }
                else
                {
                    beforeObs.Add(new TrialReviewObservation(caseKey, spec.Form, "not-measured", null));
                    afterObs.Add(new TrialReviewObservation(caseKey, spec.Form, "not-measured", null));
                }

                if (spec.Dispatched && spec.Complete && !spec.AfterCapped)
                {
                    measuredCount++;
                    if (bEvidence.Analyses.Count > 0) parsedBeforeCount++;
                }
                else
                {
                    allComplete = false;
                }
            }

            var bId = "assessment/before/" + runTag + "/" + (ws ?? "default");
            var aId = "assessment/after/" + runTag + "/" + (ws ?? "default");
            var run = forApply ? "/" + runTag + "/" + ws : "";
            // Apply holds a Trial made by another parser, so a Trial meant for Apply names the parser in use.
            var executable = forApply
                ? BatchInvocationEvidence.DigestFile(PanGlossExecutable.TryLocate()!)
                : new string('2', 64);
            var bInv = new BatchInvocationEvidence(forApply ? "before" + run : "pangloss", parserBefore ?? "test-source", new string('1', 64),
                executable, "words", new string('3', 64), "tsv", new string('4', 64), "err", new string('5', 64),
                700, ParserWorkLimit.Default, 1) { ExecutableVersion = parserBefore };
            var aInv = new BatchInvocationEvidence(forApply ? "after" + run : "pangloss", parserAfter ?? "test-source", new string('1', 64),
                executable, "words", new string('3', 64), "tsv", new string('4', 64), "err", new string('5', 64),
                700, ParserWorkLimit.Default, 1) { ExecutableVersion = parserAfter };

            assessmentRepo.Record(new NewAssessmentRecord(bId, null, null, "pangloss", "Coverage", "{}", "scope",
                new AssessmentSubject.Words(selection, "none", "1"), JsonSerializer.Serialize(baselineToken, MotifJson.CreateOptions()),
                null, null, "grammar-before", parserBefore, null, null,
                new AssessmentRecordMaterial.Words(beforeWords, bInv)));
            // A real Trial names its Proposal on every candidate run; Apply reads an unnamed one as a lost record.
            var intentDigest = forApply
                ? new SIL.Motif.Worker.Store.ProposalRepository(database).Get(CanonicalId.Parse(proposalId)).IntentDigest
                : null;
            assessmentRepo.Record(new NewAssessmentRecord(aId, forApply ? CanonicalId.Parse(proposalId) : null,
                intentDigest, "pangloss", "Coverage", "{}", "scope",
                new AssessmentSubject.Words(selection, "none", "1"), JsonSerializer.Serialize(baselineToken, MotifJson.CreateOptions()),
                null, null, "grammar-after", parserAfter, null, null,
                new AssessmentRecordMaterial.Words(afterWords, aInv)));

            string[] bIds = [bId], aIds = [aId];
            if (forApply)
            {
                string Correctness(string side, IReadOnlyList<AssessedWord> rows, BatchInvocationEvidence invocation,
                    string? proposal, string? intent)
                {
                    var id = "assessment/" + side + "-correctness/" + runTag + "/" + (ws ?? "default");
                    assessmentRepo.Record(new NewAssessmentRecord(id, proposal is null ? null : CanonicalId.Parse(proposal),
                        intent, "pangloss", RegressionChecker.RequiredKind,
                        """{"perWordLimitMs":700,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""", "scope",
                        new AssessmentSubject.Words(selection, "none", "1"),
                        JsonSerializer.Serialize(baselineToken, MotifJson.CreateOptions()), null, null, "grammar-" + side,
                        null, null, null, new AssessmentRecordMaterial.Words(rows, invocation)));
                    return id;
                }
                var beforeId = Correctness("before", beforeWords, bInv, null, null);
                bIds = [bId, beforeId];
                aIds = [aId, Correctness("after", afterWords, aInv, proposalId, intentDigest)];
                if (beforePartitions.Count == 0) assessmentRepo.PromoteToCurrent(beforeId);
            }

            beforeAssessmentIds.AddRange(bIds);
            afterAssessmentIds.AddRange(aIds);
            beforePartitions.Add(new ReviewBaselinePartition(ws, [], bIds));
            afterPartitions.Add(new ReviewAfterPartition(ws, [], aIds));
        }

        var updatedInput = existingInput with
        {
            ReviewInputs = inputRef,
            ReviewBaselines = beforePartitions,
            BaselineAssessmentIds = beforeAssessmentIds,
        };
        var result = JsonSerializer.SerializeToNode(new
        {
            assessmentIds = afterAssessmentIds,
            reviewAfter = afterPartitions,
            build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
        }, MotifJson.CreateOptions())!.AsObject();
        // Readers tell an absent member from a null one, so only a Trial meant for Apply has these.
        if (forApply)
        {
            result["baselineToken"] = JsonSerializer.SerializeToNode(baselineToken, MotifJson.CreateOptions());
            result["droppedGrammar"] = JsonSerializer.SerializeToNode(
                new SIL.Motif.Contract.Responses.DroppedGrammar([], 0), MotifJson.CreateOptions());
        }
        var resultJson = result.ToJsonString(MotifJson.CreateOptions());
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                UPDATE Jobs SET ResultJson=$result, TrialProposalId=$pid WHERE JobId=$id;
                UPDATE JobPayloads SET InputJson=$input WHERE JobId=$id;
                """;
            command.Parameters.AddWithValue("$input", JsonSerializer.Serialize(updatedInput, MotifJson.CreateOptions()));
            command.Parameters.AddWithValue("$result", resultJson);
            command.Parameters.AddWithValue("$pid", proposalId);
            command.Parameters.AddWithValue("$id", jobId);
            command.ExecuteNonQuery();
        }

        var parsedMerges = entryMerges?
            .Select(element =>
            {
                Dictionary<string, string> Map(string name) =>
                    element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Object
                        ? prop.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
                            .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
                        : new Dictionary<string, string>(StringComparer.Ordinal);
                return new EntryMergeStep(
                    element.GetProperty("entry").GetString()!,
                    element.GetProperty("into").GetString()!,
                    Map("msas"), Map("allomorphs"), Map("senses"));
            })
            .ToArray();
        var parserVersions = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parserBefore is not null) parserVersions["before"] = parserBefore;
        if (parserAfter is not null) parserVersions["after"] = parserAfter;

        var ledger = new TrialReviewLedger(jobId, inputRef, beforeObs, afterObs, [])
        {
            EntryMerges = parsedMerges,
        };

        var reports = new ReviewReportRepository(database);
        var existingReport = reports.ReadLatestForTrial(jobId);
        if (existingReport is { } found)
        {
            var provenance = new ReviewReportProvenance(
                digest,
                parserVersions.Count == 0 ? null : parserVersions,
                parsedMerges,
                beforeAssessmentIds,
                afterAssessmentIds,
                list.Count,
                measuredCount,
                parsedBeforeCount,
                0)
            {
                ExpandedCount = list.Count,
                FinishedCount = measuredCount,
                BeforeDispatchedCount = list.Count(s => s.Dispatched),
                BeforeFinishedCount = measuredCount,
                AfterDispatchedCount = list.Count(s => s.Dispatched),
                AfterFinishedCount = measuredCount,
                ComparisonComplete = allComplete,
                ProposalRevision = "revision-" + proposalId[^Math.Min(6, proposalId.Length)..],
                BaselineBundle = digest,
                MeasuredFormsCount = measuredCount,
                ParsedBeforeFormsCount = parsedBeforeCount,
            };
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE ReviewReports SET ProvenanceJson=$prov WHERE ReportId=$rid;";
            command.Parameters.AddWithValue("$prov", JsonSerializer.Serialize(provenance, ReviewJson.Options));
            command.Parameters.AddWithValue("$rid", found.ReportId);
            command.ExecuteNonQuery();
        }
        else
        {
            ReviewReportId? reportId = null;
            try
            {
                reportId = new TrialReviewPublisher(database)
                    .PublishAsync(new ReviewPublishRequest(jobId), ledger)
                    .GetAwaiter().GetResult();
            }
            catch (TrialGoldDoubledWaiversUnreadableException)
            {
                using var conn = database.OpenConnection();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE JobPayloads SET InputJson=$clean WHERE JobId=$id;";
                    cmd.Parameters.AddWithValue("$clean", JsonSerializer.Serialize(updatedInput with { ExpectedGoldDoubled = null }, MotifJson.CreateOptions()));
                    cmd.Parameters.AddWithValue("$id", jobId);
                    cmd.ExecuteNonQuery();
                }
                reportId = new TrialReviewPublisher(database)
                    .PublishAsync(new ReviewPublishRequest(jobId), ledger)
                    .GetAwaiter().GetResult();
                using var restore = conn.CreateCommand();
                restore.CommandText = "UPDATE JobPayloads SET InputJson=$input WHERE JobId=$id;";
                restore.Parameters.AddWithValue("$input", JsonSerializer.Serialize(updatedInput, MotifJson.CreateOptions()));
                restore.Parameters.AddWithValue("$id", jobId);
                restore.ExecuteNonQuery();
            }
            if (reportId is { } ridVal)
            {
                var stored = reports.ReadManifest(ridVal)!;
                var updatedProvenance = stored.Provenance! with
                {
                    ParserVersions = parserVersions.Count == 0 ? null : parserVersions,
                    EntryMerges = parsedMerges,
                    ProposalRevision = "revision-" + proposalId[^Math.Min(6, proposalId.Length)..],
                };
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE ReviewReports SET ProvenanceJson=$prov WHERE ReportId=$rid;";
                command.Parameters.AddWithValue("$prov", JsonSerializer.Serialize(updatedProvenance, ReviewJson.Options));
                command.Parameters.AddWithValue("$rid", ridVal.Value);
                command.ExecuteNonQuery();
            }
        }
    }

    private static ParseWordEvidence BuildEvidence(FormSpec spec, int[] readings, IReadOnlyList<ReadingSignature>? signatures,
        bool withoutSignature)
    {
        static string? ToGuidString(string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (Guid.TryParse(id, out var g)) return g.ToString("D");
            if (CanonicalId.TryParse(id, out var cid)) return cid.ToGuid().ToString("D");
            return null;
        }
        var analyses = (signatures ?? [.. (readings ?? []).Select(Signature)])
            .Select(signature => new ParseAnalysis(
                ImmutableArray.CreateRange(signature.Morphemes.Select(m =>
                {
                    var fallback = ToGuidString(m.EntryId) ?? Guid.Empty.ToString("D");
                    return new ParseMorph(
                        ToGuidString(m.AllomorphId) ?? fallback,
                        ToGuidString(m.MsaId) ?? fallback,
                        ToGuidString(m.InflectionTypeId),
                        null);
                })))
            {
                Signature = signature,
                MorphemeAcceptance = [.. Enumerable.Repeat(ReadingAcceptance.LexiconBacked, signature.Morphemes.Length)],
            })
            .ToList();
        if (withoutSignature)
        {
            analyses.Add(new ParseAnalysis([new ParseMorph(null, null, null, null) { GuessedString = "broken" }])
            {
                MorphemeAcceptance = [ReadingAcceptance.Unresolved],
            });
        }
        return new ParseWordEvidence("pangloss.parse-analysis", 0, spec.Form, 0, !spec.Complete, false, false,
            [.. analyses], []);
    }

    /// <summary>Stores the Proposal's current revision, so a Trial's revision matches it unless the test changes the content.</summary>
    public static void SaveProposal(MotifDatabase database, string proposalId, string proposalJson, string? supersededBy = null)
    {
        var revision = FrozenProposalRevision.Create(proposalJson);
        var repository = new SIL.Motif.Worker.Store.ProposalRepository(database);
        repository.SaveRevision(new SIL.Motif.Worker.Store.ProposalRevisionRecord(
            CanonicalId.Parse(proposalId), revision.IntentDigest, revision.ProposalJson, "proposed", null, null, null), TestActors.Person.Identity);
        if (supersededBy is null) return;
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Proposals SET Status='superseded', SupersededBy=$by WHERE ProposalId=$id;";
        command.Parameters.AddWithValue("$by", supersededBy);
        command.Parameters.AddWithValue("$id", proposalId);
        command.ExecuteNonQuery();
    }

    /// <summary>A Proposal document whose intent digest differs from the one <see cref="AddTrial"/> stores.</summary>
    public static string OtherProposalJson(string proposalId) => JsonSerializer.Serialize(new
    {
        contractVersions = new Dictionary<string, string> { ["lexical"] = "1.0" }, proposalId,
        operations = new[] { new { operationId = CanonicalId.Mint("operation/").Value, kind = "lexical/lexSense/setGloss",
            target = CanonicalId.FromGuid(Guid.NewGuid()).Value, after = new { ws = "en", text = "changed" } } },
    });

    /// <summary>
    /// The Reading for a number. The entry is <c>number % 1000</c>; <c>number / 1000</c> picks the sense: 0 unresolved,
    /// 1 resolved to the first sense, 2 resolved to the second, 3 ambiguous between both.
    /// </summary>
    public static ReadingSignature Signature(int number)
    {
        static string Id(int value) => CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;
        var sense = number / 1000;
        var first = Id(900001);
        var second = Id(900002);
        var (senseId, candidates, status) = sense switch
        {
            1 => ((string?)first, ImmutableArray<string>.Empty, ReadingSenseStatus.Resolved),
            2 => (second, ImmutableArray<string>.Empty, ReadingSenseStatus.Resolved),
            3 => (null, [first, second], ReadingSenseStatus.Ambiguous),
            _ => (null, ImmutableArray<string>.Empty, ReadingSenseStatus.Unresolved),
        };
        return new([new ReadingMorpheme(Id(number % 1000), senseId, candidates, status, null, null, null, true, null, [])]);
    }

    public static AssessedWord SyntheticWord(
        string form, bool parsed, long work, bool stopped = false, ReadingSignature? signature = null, string? lowercaseOf = null,
        bool screened = false)
    {
        var sig = signature ?? Signature(5);
        var morph = new ParseMorph("11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", null, null);
        ParseAnalysis[] analyses = parsed && !stopped
            ? [new ParseAnalysis([morph]) { Signature = sig, MorphemeAcceptance = [ReadingAcceptance.LexiconBacked] }]
            : [];
        var evidence = new ParseWordEvidence(ParseMorphEvidence.Schema, ParseMorphEvidence.SchemaVersion,
            form, 1, stopped, false, false, analyses, []) { Screened = screened };
        return new AssessedWord(form, stopped ? "capped" : parsed ? "analysed" : "no-analysis", [], 1)
        {
            Morphology = evidence,
            ParserWork = work,
            IsIncomplete = stopped,
            LowercaseOf = lowercaseOf,
        };
    }

    public static NewAssessmentRecord NewTestAssessment(
        string assessmentId, string? baseId, string baselineJson, string scopeJson,
        Selection selection, BatchInvocationEvidence invocation, IReadOnlyList<AssessedWord> words,
        string savedUtc = "2026-01-01T00:00:00Z", string kind = AssessmentKinds.Coverage,
        CanonicalId? proposalId = null, string? intentDigest = null) =>
        new(assessmentId, proposalId, intentDigest, "pangloss", kind, scopeJson, "scope-digest",
            new AssessmentSubject.Words(selection, "whitespace", "1"), baselineJson,
            "sha256:" + assessmentId, "sha256:" + assessmentId, "sha256:grammar", "fingerprint", "pipeline", 0,
            new AssessmentRecordMaterial.Words(words) { Invocation = invocation }, savedUtc)
        {
            BaseAssessmentId = baseId,
        };

    public static long CheckpointDbAndWalBytes(MotifDatabase database)
    {
        using (var conn = database.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        var wal = database.FullPath + "-wal";
        return (File.Exists(database.FullPath) ? new FileInfo(database.FullPath).Length : 0L) +
            (File.Exists(wal) ? new FileInfo(wal).Length : 0L);
    }
}
