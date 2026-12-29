using System.Text;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialReadingDeltaTargetWordsTests
{
    private static string Id(int value) =>
        CanonicalId.FromGuid(new Guid(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8])).Value;

    private static ReadingSignature Sig(int number) => new([new ReadingMorpheme(Id(number), Id(900001), [],
        ReadingSenseStatus.Resolved, Id(number + 100), Id(number + 200), null, true, null,
        [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(7)], [Id(9), Id(8)])])]);

    [Theory]
    [InlineData("retired")]
    [InlineData("added")]
    public void WordsDeclaredInExpectManifestRowsOutsideAnyWordSetAreLookedUpAsTargets(string manifestKind)
    {
        using var fixture = new ReviewAcceptanceFixture();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var jobId = "job/target-words-" + manifestKind;
        var sig = Sig(1);
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var solo = "solo";
        var other = "other";
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord(solo, parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord(other, parsed: true, work: 100, signature: sig),
        };
        var afterRows = new[]
        {
            ProposalCompareExports.SyntheticWord(solo, parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord(other, parsed: true, work: 100, signature: Sig(2)),
        };

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            string[] words = [solo, other];
            var beforeId = "tw-before-" + manifestKind;
            var afterId = "tw-after-" + manifestKind;
            assessments.Record(ProposalCompareExports.NewTestAssessment(beforeId, null, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", words), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment(afterId, beforeId, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", words), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var planned = new[]
            {
                new ReviewPlannedCase("case/solo", "key/solo", solo, "en", null, [], []),
                new ReviewPlannedCase("case/other", "key/other", other, "en", null, [], []),
            };
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = [beforeId],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], [beforeId])],
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { afterId },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], [afterId]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i].Word, baseRows[i].Outcome, baseRows[i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                // Drop solo from the report table so only CollectTargetWords brings it into the delta lookup.
                cmd.CommandText = "DELETE FROM ReviewReportCases WHERE Word = $w;";
                cmd.Parameters.AddWithValue("$w", solo);
                cmd.ExecuteNonQuery();
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var row = ReadingManifestFormat.Row(solo, sig, 1);
        var expectations = manifestKind == "retired"
            ? new TrialExpectations(RetiredRows: [row])
            : new TrialExpectations(AddedRows: [row]);

        var read = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId), expectations, TestActors.Person);

        Assert.True(read.Succeeded, read.Refusal?.Message);
        var held = read.Value!.Expectations!;
        Assert.Equal(0, held.ManifestWordsNotMeasured);
        Assert.DoesNotContain(held.Uncovered, gap => gap.Set is TrialCoverage.RetiredManifestSet or TrialCoverage.AddedManifestSet);
        Assert.Equal(ReadingExpectationStates.Mismatch, held.State);
    }

    private static void DeclareGate(string project, params (string Id, string Role, string[] Words)[] sets)
    {
        var located = new SIL.Motif.Contract.Projects.ProjectLocator(project, Path.GetFileNameWithoutExtension(project));
        var directory = Path.GetDirectoryName(project)!;
        var toml = new StringBuilder("[gate]\nword-sets = [" + string.Join(", ", sets.Select(set => $"\"{set.Id}\"")) + "]\n");
        foreach (var (id, role, words) in sets)
        {
            toml.Append($"[[review-word-set]]\nid = \"{id}\"\nname = \"{id}\"\nrole = \"{role}\"\nmanifest = \"{id}.jsonl\"\n");
            File.WriteAllLines(Path.Combine(directory, id + ".jsonl"), new[] { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" }
                .Concat(words.Select((word, index) => "{\"caseId\":\"" + id + index + "\",\"word\":\"" + word +
                    "\",\"writingSystemId\":\"en\",\"source\":{\"citation\":\"s\"},\"expectationRefs\":[]}")));
        }
        File.WriteAllText(SIL.Motif.Host.Config.ProjectConfigurationReader.PathFor(located), toml.ToString());
    }

    [Fact]
    public void DeclaredGateWordsStoredInNfdOutsideReportCasesAreMeasuredAndWriteReceipt()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var jobId = "job/target-words-nfd-gate";
        var sig = Sig(1);
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var gateWordNfc = "áé";
        var gateWordNfd = gateWordNfc.Normalize(NormalizationForm.FormD);
        var other = "other";
        var baseRows = new[]
        {
            ProposalCompareExports.SyntheticWord(gateWordNfd, parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord(other, parsed: true, work: 100, signature: sig),
        };
        var afterRows = new[]
        {
            ProposalCompareExports.SyntheticWord(gateWordNfd, parsed: true, work: 100, signature: sig),
            ProposalCompareExports.SyntheticWord(other, parsed: true, work: 100, signature: sig),
        };

        DeclareGate(fixture.Project, ("gold", "regression", [gateWordNfc]));

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            string[] words = [gateWordNfd, other];
            var beforeId = "tw-before-nfd-gate";
            var afterId = "tw-after-nfd-gate";
            assessments.Record(ProposalCompareExports.NewTestAssessment(beforeId, null, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", words), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment(afterId, beforeId, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", words), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var planned = new[]
            {
                new ReviewPlannedCase("case/gate", "key/gate", gateWordNfd, "en", null, [], []),
                new ReviewPlannedCase("case/other", "key/other", other, "en", null, [], []),
            };
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = [beforeId],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], [beforeId])],
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { afterId },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], [afterId]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, baseRows[i].Word, baseRows[i].Outcome, baseRows[i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, afterRows[i].Word, afterRows[i].Outcome, afterRows[i].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                // Drop the unchanged NFD gate word so only CollectTargetWords adds it under sparse detail.
                cmd.CommandText = "DELETE FROM ReviewReportCases WHERE Word = $w;";
                cmd.Parameters.AddWithValue("$w", gateWordNfd);
                cmd.ExecuteNonQuery();
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var receiptPath = Path.Combine(fixture.Root, "receipt.json");
        var read = TrialReadingDelta.Check(
            new ReadTrialDeltaRequest(fixture.Project, JobId: jobId),
            new TrialExpectations(MaxDoubledFrac: 0),
            TestActors.Person,
            receiptPath: receiptPath);

        Assert.True(read.Succeeded, read.Refusal?.Message);
        var held = read.Value!.Expectations!;
        Assert.Empty(held.Uncovered);
        Assert.Equal(ReadingExpectationStates.Green, held.State);
        Assert.NotNull(read.Value.Receipt);
        Assert.True(File.Exists(receiptPath));
    }

    [Fact]
    public void ExpectationAndJobDeclarationWordsStoredInNfdOutsideReportCasesAreMeasured()
    {
        using var fixture = new ReviewAcceptanceFixture();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var jobId = "job/target-words-nfd-decls";
        var sig1 = Sig(1);
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);

        var lossNfc = "áloss";
        var goldNfc = "égold";
        var gainNfc = "ígain";
        var expGoldNfc = "óexp";
        var lossNfd = lossNfc.Normalize(NormalizationForm.FormD);
        var goldNfd = goldNfc.Normalize(NormalizationForm.FormD);
        var gainNfd = gainNfc.Normalize(NormalizationForm.FormD);
        var expGoldNfd = expGoldNfc.Normalize(NormalizationForm.FormD);

        var rows = new[]
        {
            ProposalCompareExports.SyntheticWord(lossNfd, parsed: true, work: 100, signature: sig1),
            ProposalCompareExports.SyntheticWord(goldNfd, parsed: true, work: 100, signature: sig1),
            ProposalCompareExports.SyntheticWord(gainNfd, parsed: true, work: 100, signature: sig1),
            ProposalCompareExports.SyntheticWord(expGoldNfd, parsed: true, work: 100, signature: sig1),
        };

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            string[] words = [lossNfd, goldNfd, gainNfd, expGoldNfd];
            var beforeId = "tw-before-nfd-decls";
            var afterId = "tw-after-nfd-decls";
            assessments.Record(ProposalCompareExports.NewTestAssessment(beforeId, null, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", words), invocation, rows));
            assessments.Record(ProposalCompareExports.NewTestAssessment(afterId, beforeId, baselineJson,
                ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                Selection.Create("all", words), invocation with { InvocationId = "inv/a" }, rows,
                proposalId: CanonicalId.Parse(proposalId), intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));

            var planned = new[]
            {
                new ReviewPlannedCase("case/loss", "key/loss", lossNfd, "en", null, [], []),
                new ReviewPlannedCase("case/gold", "key/gold", goldNfd, "en", null, [], []),
                new ReviewPlannedCase("case/gain", "key/gain", gainNfd, "en", null, [], []),
                new ReviewPlannedCase("case/exp", "key/exp", expGoldNfd, "en", null, [], []),
            };
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = [beforeId],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], [beforeId])],
                ExpectedLosses = [lossNfc],
                ExpectedGoldDoubled = [goldNfc + "\tdeclared reason"],
                ExpectedGain = [gainNfc],
            };
            var resultJson = JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { afterId },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], [afterId]) },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                cmd.Parameters.AddWithValue("$p", proposalId);
                cmd.Parameters.AddWithValue("$r", resultJson);
                cmd.Parameters.AddWithValue("$j", jobId);
                cmd.ExecuteNonQuery();
            }
            var beforeObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, rows[i].Word, rows[i].Outcome, rows[i].Morphology)).ToArray();
            var afterObs = planned.Select((c, i) => new TrialReviewObservation(c.CaseKey, rows[i].Word, rows[i].Outcome, rows[i].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, beforeObs, afterObs, [])).GetAwaiter().GetResult();
            using (var conn = database.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                // Drop every case row so only CollectTargetWords adds the NFC-declared NFD words.
                cmd.CommandText = "DELETE FROM ReviewReportCases;";
                cmd.ExecuteNonQuery();
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var expectations = new TrialExpectations(GoldDoubledRows: [expGoldNfc + "\texpect reason"], MaxDoubled: 2);
        var read = TrialReadingDelta.Check(
            new ReadTrialDeltaRequest(fixture.Project, JobId: jobId),
            expectations,
            TestActors.Person);

        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(GainTargets.AlreadyParsed, Assert.Single(read.Value!.GainTargets!).Status);

        var collected = ProjectStoreCommand.ReadExisting<IReadOnlySet<string>>(fixture.Project,
            CommandOutcome<IReadOnlySet<string>>.Refused(new Refusal("missing", FailureReason.Refused, "missing")),
            (database, _) =>
            {
                var report = new ReviewReportRepository(database).ReadLatestForTrial(jobId)!.Value;
                var manifest = new ReviewReportRepository(database).ReadManifest(new ReviewReportId(report.ReportId))!;
                var handle = new TrialReadingDelta.TrialHandle(jobId, report.ReportId, report.ManifestDigest,
                    manifest.Provenance!.ProposalRevision ?? "", manifest.Provenance);
                return CommandOutcome<IReadOnlySet<string>>.Success(
                    TrialReadingDelta.CollectTargetWords(database, handle, expectations, null)!);
            });
        Assert.True(collected.Succeeded, collected.Refusal?.Message);
        foreach (var word in new[] { lossNfc, goldNfc, gainNfc, expGoldNfc })
        {
            Assert.Contains(word.Normalize(NormalizationForm.FormC), collected.Value!);
            Assert.Contains(word.Normalize(NormalizationForm.FormD), collected.Value!);
        }
    }
}
