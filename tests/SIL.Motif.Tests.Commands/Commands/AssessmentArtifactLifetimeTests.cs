using Microsoft.Data.Sqlite;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class AssessmentArtifactLifetimeTests(PristineProjectFixture pristine)
{
    [Theory]
    [InlineData("completed")]
    [InlineData("cancelled-after-producer")]
    [InlineData("cancelled-while-finalizing")]
    [InlineData("database-refused")]
    public void OnlyAnAtomicCommitRetainsTheProducedArtifacts(string mode)
    {
        using var cache = pristine.NewScratch();
        SeededProject.SeedText(cache, pristine.Seed);
        new FwDataProjectLoader().SavePrivate(cache);
        var projectPath = cache.ProjectId.Path;
        var root = Directory.CreateTempSubdirectory("motif-artifact-lifetime-").FullName;
        var run = Path.Combine(root, "invocation");
        using var cancellation = new CancellationTokenSource();
        var assessor = new ArtifactAssessor(run,
            mode == "cancelled-after-producer" ? () => cancellation.Cancel() : null);
        var project = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        var invoker = new FakeInvoker();
        Action<AssessmentProgress>? progress = mode is "cancelled-while-finalizing" or "database-refused"
            ? update =>
            {
                if (update.Stage != AssessmentStage.Finalizing) return;
                if (mode == "cancelled-while-finalizing") cancellation.Cancel();
                else
                {
                    using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "CREATE TRIGGER reject_assessment BEFORE INSERT ON Assessments " +
                        "BEGIN SELECT RAISE(ABORT, 'record refused'); END;";
                    command.ExecuteNonQuery();
                }
            }
            : null;
        try
        {
            var failure = Record.Exception(() =>
            {
                var result = AssessCommand.Run(new AssessRequest(projectPath, new SelectionRequest(true, [], [], false, null)),
                    Path.Combine(root, "managed"), assessor, invoker, progress, cancellation.Token);
                Assert.Equal(mode == "completed", result.Succeeded);
            });
            if (mode == "database-refused") Assert.IsType<SqliteException>(failure);
            else Assert.Null(failure);
            Assert.Equal(mode == "completed", Directory.Exists(run));
            if (mode == "cancelled-after-producer") Assert.Empty(invoker.Requests);
            using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
            connection.Open();
            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM Assessments;";
            Assert.Equal(mode == "completed" ? 1L : 0L, count.ExecuteScalar());
            count.CommandText = "SELECT COUNT(*) FROM AssessmentInvocations;";
            Assert.Equal(mode == "completed" ? 1L : 0L, count.ExecuteScalar());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void RetainedLeaseDisposalIsIdempotentAndDoesNotDeleteOtherRuns()
    {
        var root = Directory.CreateTempSubdirectory("motif-artifact-lease-").FullName;
        try
        {
            var retained = Directory.CreateDirectory(Path.Combine(root, "retained")).FullName;
            var abandoned = Directory.CreateDirectory(Path.Combine(root, "abandoned")).FullName;
            var lease = new AssessmentArtifactLease(retained);
            lease.Retain();
            lease.Dispose();
            lease.Dispose();
            new AssessmentArtifactLease(abandoned).Dispose();
            Assert.True(Directory.Exists(retained));
            Assert.False(Directory.Exists(abandoned));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class ArtifactAssessor(string directory, Action? afterProduction) : IAssessor
    {
        public string Name => "artifact-assessor";
        public IReadOnlyList<AssessmentKind> SupportedKinds => [AssessmentKind.Coverage];
        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
            AssessmentScope scope, string exportedCandidate, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(directory);
            var source = Path.Combine(directory, "source.fwdata");
            File.Copy(Directory.GetFiles(exportedCandidate, "*.fwdata", SearchOption.AllDirectories).Single(), source);
            var projectPath = Directory.GetFiles(exportedCandidate, "*.fwdata", SearchOption.AllDirectories).Single();
            var words = ((AssessmentScope.Words)scope).WordForms.Select((word, index) => new WordAnalysis(
                index, word, 1, WordOutcome.NoAnalysis, "none")).ToArray();
            var evidence = new BatchInvocationEvidence("invocation", source, BatchInvocationEvidence.DigestFile(source),
                "sha256:executable", "words", "sha256:words", "tsv", "sha256:tsv", "stderr", "sha256:stderr",
                1000, 200000, 1);
            var lease = new AssessmentArtifactLease(directory);
            afterProduction?.Invoke();
            return Task.FromResult<IReadOnlyList<ProducedAssessment>>([
                new(AssessmentKind.Coverage, evidence.SourceBytesSha256, null, null, null, null, null,
                    new AssessmentRaw.Batch(new BatchAnalysis(words, 1000, projectPath, [])
                    { PerWordParserWorkLimit = ((AssessmentScope.Words)scope).PerWordParserWorkLimit })) { Invocation = evidence, ArtifactLease = lease }
            ]);
        }
    }
}
