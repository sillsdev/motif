using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.Commands.Assess;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>What a report refresh states and writes, over a generated Trial.</summary>
public sealed class TrialRefreshTests(PristineProjectFixture pristine)
    : IClassFixture<PristineProjectFixture>, IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-refresh-");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ARefreshStatesItsPhasesAndWritesRowsOnlyWhenAsked()
    {
        const int wordCount = 200;
        var projectPath = Path.Combine(_root, "project", "synthetic.fwdata");
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        var managedRoot = Path.Combine(_root, "managed");
        Directory.CreateDirectory(managedRoot);
        string formGuid;
        string msaGuid;
        using (var cache = pristine.NewScratch())
        {
            formGuid = pristine.Seed.FirstLexemeFormId.ToString("D");
            var entry = (ILexEntry)cache.ServiceLocator.GetInstance<IMoFormRepository>()
                .GetObject(pristine.Seed.FirstLexemeFormId).Owner;
            msaGuid = entry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D");
            File.Copy(cache.ProjectId.Path, projectPath, overwrite: true);
            var wsSource = Path.Combine(Path.GetDirectoryName(cache.ProjectId.Path)!, "WritingSystemStore");
            var wsTarget = Path.Combine(Path.GetDirectoryName(projectPath)!, "WritingSystemStore");
            if (Directory.Exists(wsSource))
            {
                Directory.CreateDirectory(wsTarget);
                foreach (var ldml in Directory.GetFiles(wsSource, "*.ldml"))
                    File.Copy(ldml, Path.Combine(wsTarget, Path.GetFileName(ldml)), overwrite: true);
            }
        }

        var baseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath, NoBackground: true), managedRoot);
        Assert.True(baseline.Succeeded, baseline.Refusal?.Message);
        var fakeParser = FakeParser.Copy(Path.Combine(_root, "fake-pangloss"));
        var words = Enumerable.Range(0, wordCount).Select(i => $"w{i:D5}").ToArray();
        var project = new ProjectLocator(Path.GetFullPath(projectPath), "synthetic");
        var projectKey = ProjectWorkspaceKey.Compute(project);
        var proposalId = CanonicalId.Mint("proposal/");
        var jobId = CanonicalId.Mint("job/").Value;
        var beforeId = CanonicalId.Mint("assessment/").Value;
        var afterId = CanonicalId.Mint("assessment/").Value;

        using (var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
                   MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            var assessments = new AssessmentRepository(database);
            var store = new AssessmentRunStore(WorkspaceOwnership.Bootstrap(managedRoot), database.FullPath);
            var scopeJson = ScopeCodec.Write(new StoredScope.Trial("assess", words,
                [AssessmentKind.Coverage], TimeSpan.FromSeconds(1), ParserWorkLimit.Default));
            var baselineJson = JsonSerializer.Serialize(baseline.Value!.Token, MotifJson.CreateOptions());
            // One word in a hundred loses a reading; the rest parse as they did.
            foreach (var (id, readingsOf) in new (string, Func<int, int>)[]
                     { (beforeId, _ => 2), (afterId, i => i % 100 == 0 ? 1 : 2) })
            {
                var assessor = new PanGlossAssessor(store,
                    new AssessTrialScaleBudgetTests.SyntheticStreamingBatchInvoker(words, formGuid, msaGuid, fakeParser, readingsOf));
                var produced = await assessor.ProduceAsync(new AssessmentScope.Words(words, [AssessmentKind.Coverage],
                        TimeSpan.FromSeconds(1), ParserWorkLimit.Default),
                    Path.GetDirectoryName(baseline.Value.FwDataPath)!, CancellationToken.None);
                assessments.RecordBatch([AssessmentMaterial.ToWordRecord(produced[0], id, null, null, assessor.Name,
                    scopeJson, AssessmentMaterial.Digest(scopeJson), baselineJson,
                    new AssessmentSubject.Words(Selection.Create("scale", words), "none", "1"))]);
            }

            var cases = words.Select((w, i) => new ReviewPlannedCase($"c/{i}", $"k/{i}", w, null, null, [], [])).ToArray();
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId.Value, "scope", "manifest", null, [], [], cases),
                new Dictionary<string, byte[]>())
            { Baseline = baseline.Value.Token, BaselineFile = baseline.Value.FwDataPath });
            var proposalJson = JsonSerializer.Serialize(new
            {
                contractVersions = new { lexical = "1.0" },
                proposalId = proposalId.Value,
                operations = new[]
                {
                    new
                    {
                        operationId = CanonicalId.Mint().Value,
                        kind = "lexical/lexSense/setGloss",
                        target = CanonicalId.FromGuid(Guid.NewGuid()).Value,
                        after = new { ws = "en", text = "scale" },
                    },
                },
            });
            var revision = FrozenProposalRevision.Create(proposalJson);
            new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(
                proposalId, revision.IntentDigest, revision.ProposalJson, "proposed", null, null, null), "test");
            var caseKeys = cases.Select(item => item.CaseKey).ToArray();
            new JobRepository(database).Create(jobId, projectKey, "trial",
                JsonSerializer.Serialize(new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference,
                    ReviewBaselines: [new ReviewBaselinePartition(null, caseKeys, [beforeId])]), MotifJson.CreateOptions()),
                "2026-01-01T00:00:00Z");
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc=UpdatedUtc, ResultJson=$result, TrialProposalId=$proposal WHERE JobId=$id;";
                command.Parameters.AddWithValue("$result", JsonSerializer.Serialize(new
                {
                    assessmentIds = new[] { afterId },
                    reviewAfter = new[] { new ReviewAfterPartition(null, caseKeys, [afterId]) },
                }, MotifJson.CreateOptions()));
                command.Parameters.AddWithValue("$proposal", proposalId.Value);
                command.Parameters.AddWithValue("$id", jobId);
                command.ExecuteNonQuery();
            }

            await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId));
        }

        string[] Refresh(string name, string? select)
        {
            var file = Path.Combine(_root, name);
            var answered = ProposalTrialReads.Run(new ProposalTrialRequest(projectPath, proposalId.Value, JobId: jobId,
                RefreshReport: true, Out: file, Select: select), TestActors.Person);
            Assert.True(answered.Succeeded, answered.Refusal?.Message);
            using var answer = JsonDocument.Parse(answered.Value!.Json);
            var phases = answer.RootElement.GetProperty("phases").EnumerateArray()
                .Select(phase => phase.GetProperty("name").GetString()).ToArray();
            Assert.All(TrialPhaseNames.Refresh, phase => Assert.Contains(phase, phases));
            return File.ReadAllLines(file);
        }

        Assert.Single(Refresh("report.jsonl", null));
        Assert.True(Refresh("rows.jsonl", "report,rows").Length > 1, "Named rows are written.");
    }
}
