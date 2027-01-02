using System.Collections.Immutable;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed class TrialNeverFiredAllomorphTests
{
    private static readonly AlertRead NoAlerts = new(new ReadingAlertTable.Result(
        new ReadingAlerts(new ReadingAlertSummary(0, 0, new Dictionary<string, long>(), 0, 0, 0, 0.01), []),
        new Dictionary<string, string>()), null);

    private static ParseAnalysis ReadingFor(CanonicalId allomorphId)
    {
        var entryId = CanonicalId.Mint();
        var senseId = CanonicalId.Mint();
        var msaId = CanonicalId.Mint();
        var morpheme = new ReadingMorpheme(entryId.Value, senseId.Value, [], ReadingSenseStatus.Resolved,
            msaId.Value, allomorphId.Value, null, true, null, ImmutableArray<ReadingFeatureValue>.Empty);
        return new ParseAnalysis([new ParseMorph(allomorphId.ToGuid().ToString("D"), msaId.ToGuid().ToString("D"), null, null)])
        {
            Signature = new ReadingSignature([morpheme]),
            MorphemeAcceptance = [ReadingAcceptance.LexiconBacked],
        };
    }

    private static TrialReviewObservation Observe(int index, ParseAnalysis[] readings) =>
        new($"c/{index}", $"word{index}", readings.Length == 0 ? "no-analysis" : "analysed",
            new ParseWordEvidence(ParseMorphEvidence.Schema, 0, $"word{index}", 0, false, false, false, readings, [])
            { SchemaVersion = ParseMorphEvidence.SchemaVersion });

    private static (MotifDatabase Database, string ProposalId, ReviewInputReference Reference, ReviewReportRepository Reports) SetupStore(
        string root, int words, object[] operations, string? baselineFile = null)
    {
        Directory.CreateDirectory(root);
        var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.db"),
            new ProjectLocator(Path.Combine(root, "project.fwdata"), "project"), MotifSchema.CurrentSchema, new Version(1, 0));
        var proposalId = CanonicalId.Mint("proposal/").Value;
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
            command.Parameters.AddWithValue("$id", proposalId);
            command.ExecuteNonQuery();
        }
        var planned = Enumerable.Range(0, words)
            .Select(i => new ReviewPlannedCase($"c/{i}", $"k/{i}", $"word{i}", "ws", null, [], [])).ToList();
        var inputs = new FrozenReviewInputs("project", proposalId, "scope", "manifest", null, [], [], planned);
        var digest = "sha256:" + new string('a', 64);
        var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
        var reference = ReviewInputArtifacts.Store(database,
            new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline, BaselineFile = baselineFile });
        var contractVersions = operations
            .Select(op => JsonSerializer.SerializeToElement(op).GetProperty("kind").GetString()!.Split('/')[0])
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(group => group, _ => "1.0", StringComparer.Ordinal);
        var proposalJson = JsonSerializer.Serialize(new
        { contractVersions, proposalId, operations });
        var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference);
        new JobRepository(database).RecordInterrupted("job/nf", "project", "trial",
            JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "{\"assessmentIds\":[\"assessment/after\"]}",
            "2026-01-01T00:00:00Z", JobStatus.Failed);
        return (database, proposalId, reference, new ReviewReportRepository(database));
    }

    private static string[] PageLines(ReportView report)
    {
        var page = TrialPage.Of(MachineScope.UniqueScratch("motif-no-proj-") + ".fwdata",
            new AvailableTrialResult(report with { Freshness = new Freshness(FreshnessRelation.Current, []) }),
            NoAlerts, new ApplyVerdict.Answer(null), TestActors.Person)!;
        return [.. TrialPage.Lines(page)];
    }

    private static void Cleanup(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; Windows handles may still be releasing.
        }
    }

    [Fact]
    public async Task SameCompleteNonEmptyCountsFiredAndUntouchedAndFastRefreshPreservesSummary()
    {
        var root = MachineScope.UniqueScratch("motif-trial-nf-");
        try
        {
            var firedAllo = CanonicalId.Mint();
            var unusedAllo = CanonicalId.Mint();
            var ops = new object[]
            {
                new { operationId = CanonicalId.Mint().Value, kind = MoFormFormOperationKinds.SetForm, target = firedAllo.Value },
                new { operationId = CanonicalId.Mint().Value, kind = LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms, entityId = unusedAllo.Value },
            };
            var (database, _, reference, reports) = SetupStore(root, 1, ops);
            using var _ = database;
            var reading = ReadingFor(firedAllo);
            var obs = Observe(0, [reading]);
            var ledger = new TrialReviewLedger("job/nf", reference, [obs], [obs], []);

            var reportId = await new TrialReviewPublisher(database)
                .PublishAsync(new ReviewPublishRequest("job/nf"), ledger, CancellationToken.None);
            var report = reports.ReadManifest(reportId)!.Summary;

            var summary = report.ChangeFacts?.NeverFiredAllomorphs;
            Assert.NotNull(summary);
            Assert.Equal(2, summary!.TrackedCount);
            Assert.Equal(1, summary.NeverFiredCount);
            Assert.Equal(1, summary.ParsedWords);
            Assert.Equal(unusedAllo.Value, Assert.Single(summary.NeverFired).AllomorphId);

            var lines = PageLines(report);
            Assert.Contains(lines, line => line.StartsWith("- Never-fired allomorphs (info): 1 of 2", StringComparison.Ordinal));

            var refreshedId = await new TrialReviewPublisher(database)
                .PublishAsync(new ReviewPublishRequest("job/nf"), ledger: null, CancellationToken.None);
            var refreshed = reports.ReadManifest(refreshedId)!.Summary.ChangeFacts?.NeverFiredAllomorphs;
            Assert.NotNull(refreshed);
            Assert.Equal(2, refreshed!.TrackedCount);
            Assert.Equal(1, refreshed.NeverFiredCount);
            Assert.Equal(unusedAllo.Value, Assert.Single(refreshed.NeverFired).AllomorphId);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task BaselineFallbackRetainsNewFormAndSkipsDeletedBaselineForms()
    {
        var root = MachineScope.UniqueScratch("motif-trial-nf-base-");
        try
        {
            string baselineFile;
            CanonicalId envId;
            CanonicalId entryId;
            CanonicalId retiredAltId;
            CanonicalId deletedLexEntryId;
            using (var cache = NewLangProjFixture.CreateCache(root))
            {
                var ws = cache.DefaultVernWs;
                Guid envGuid = Guid.Empty, entryGuid = Guid.Empty, retiredAltGuid = Guid.Empty, deletedLexEntryGuid = Guid.Empty;
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var env = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
                    cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(env);
                    env.StringRepresentation = TsStringUtils.MakeString("/ w _ po #", ws);
                    envGuid = env.Guid;

                    var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                    entryGuid = entry.Guid;
                    var lex = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.LexemeFormOA = lex;
                    lex.Form.set_String(ws, TsStringUtils.MakeString("ka", ws));
                    var retired = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.AlternateFormsOS.Add(retired);
                    retired.Form.set_String(ws, TsStringUtils.MakeString("ra", ws));
                    retired.PhoneEnvRC.Add(env);
                    retiredAltGuid = retired.Guid;

                    var delEntry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
                    deletedLexEntryGuid = delEntry.Guid;
                    var delLex = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                    delEntry.LexemeFormOA = delLex;
                    delLex.Form.set_String(ws, TsStringUtils.MakeString("da", ws));
                    delLex.PhoneEnvRC.Add(env);
                });
                new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);
                baselineFile = NewLangProjFixture.FwDataPath(root);
                envId = CanonicalId.FromGuid(envGuid);
                entryId = CanonicalId.FromGuid(entryGuid);
                retiredAltId = CanonicalId.FromGuid(retiredAltGuid);
                deletedLexEntryId = CanonicalId.FromGuid(deletedLexEntryGuid);
            }

            var newAlloId = CanonicalId.Mint();
            var ops = new object[]
            {
                new { operationId = CanonicalId.Mint().Value, kind = PhEnvironmentStringRepresentationOperationKinds.Set, target = envId.Value },
                new { operationId = CanonicalId.Mint().Value, kind = LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms, entityId = newAlloId.Value, target = entryId.Value },
                new { operationId = CanonicalId.Mint().Value, kind = AlternateFormRetirementOperationKinds.DeleteAlternateForm, target = entryId.Value, after = new { forms = new[] { retiredAltId.Value } } },
                new { operationId = CanonicalId.Mint().Value, kind = LexEntryLexemeFormOperationKinds.DeleteLexemeForm, target = deletedLexEntryId.Value, after = new { } },
            };
            var (database, _, reference, reports) = SetupStore(root, 1, ops, baselineFile: baselineFile);
            using var _ = database;
            var otherAllo = CanonicalId.Mint();
            var obs = Observe(0, [ReadingFor(otherAllo)]);
            var ledger = new TrialReviewLedger("job/nf", reference, [obs], [obs], []);

            var reportId = await new TrialReviewPublisher(database)
                .PublishAsync(new ReviewPublishRequest("job/nf"), ledger, CancellationToken.None);
            var summary = reports.ReadManifest(reportId)!.Summary.ChangeFacts?.NeverFiredAllomorphs;
            Assert.NotNull(summary);
            Assert.Equal(1, summary!.TrackedCount);
            Assert.Equal(1, summary.NeverFiredCount);
            Assert.Equal(newAlloId.Value, Assert.Single(summary.NeverFired).AllomorphId);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task EmptySampleOmitsNoisyTrialPageLine()
    {
        var root = MachineScope.UniqueScratch("motif-trial-nf-empty-");
        try
        {
            var unusedAllo = CanonicalId.Mint();
            var ops = new object[]
            {
                new { operationId = CanonicalId.Mint().Value, kind = LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms, entityId = unusedAllo.Value },
            };
            var (database, _, reference, reports) = SetupStore(root, 0, ops);
            using var _ = database;
            var ledger = new TrialReviewLedger("job/nf", reference, [], [], []);

            var reportId = await new TrialReviewPublisher(database)
                .PublishAsync(new ReviewPublishRequest("job/nf"), ledger, CancellationToken.None);
            var report = reports.ReadManifest(reportId)!.Summary;

            var summary = report.ChangeFacts?.NeverFiredAllomorphs;
            Assert.NotNull(summary);
            Assert.Equal(1, summary!.TrackedCount);
            Assert.Equal(1, summary.NeverFiredCount);
            Assert.Equal(0, summary.ParsedWords);
            Assert.DoesNotContain(PageLines(report), line => line.Contains("Never-fired allomorphs", StringComparison.Ordinal));
        }
        finally
        {
            Cleanup(root);
        }
    }
}
