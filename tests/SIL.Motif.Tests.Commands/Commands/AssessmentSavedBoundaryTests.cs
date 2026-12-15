using SIL.Motif.Commands;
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
public sealed class AssessmentSavedBoundaryTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ABusyStoreAfterAnAssessmentIsSavedStillReportsTheSavedAssessmentAndKeepsItsArtifacts()
    {
        using var cache = pristine.NewScratch();
        SeededProject.SeedText(cache, pristine.Seed);
        new FwDataProjectLoader().Save(cache);
        var projectPath = cache.ProjectId.Path;
        var root = Directory.CreateTempSubdirectory("motif-saved-boundary-").FullName;
        var run = Path.Combine(root, "invocation");
        var project = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        var databasePath = ProjectDatabaseCatalog.DatabasePathFor(project);
        var logPath = ProjectDiagnosticLog.PathFor(projectPath);
        const string variable = "MOTIF_TEST_BUSY_PARSER_REFUSAL_CLEAR_FOR";
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, projectPath);
        try
        {
            var result = AssessCommand.Run(
                new AssessRequest(projectPath, new SelectionRequest(true, [], [], false, null)),
                Path.Combine(root, "managed"), new SavedAssessor(run), new FakeInvoker(), null, CancellationToken.None);
            Assert.True(result.Succeeded);
            Assert.True(Directory.Exists(run));
            Assert.True(File.Exists(Path.Combine(run, "source.fwdata")));
            Assert.True(File.Exists(Path.Combine(run, "stats.sqlite")));
            using var connection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
            connection.Open();
            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM Assessments;";
            Assert.Equal(2L, count.ExecuteScalar());
            count.CommandText = "SELECT COUNT(*) FROM AssessmentInvocations;";
            Assert.Equal(1L, count.ExecuteScalar());
            Assert.Contains("database is locked", File.ReadAllText(logPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            if (File.Exists(logPath)) File.Delete(logPath);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class SavedAssessor(string directory) : IAssessor
    {
        public string Name => "saved-assessor";
        public IReadOnlyList<AssessmentKind> SupportedKinds => [AssessmentKind.Coverage];
        public Task<IReadOnlyList<ProducedAssessment>> ProduceAsync(
            AssessmentScope scope, string exportedCandidate, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(directory);
            var source = Path.Combine(directory, "source.fwdata");
            File.Copy(Directory.GetFiles(exportedCandidate, "*.fwdata", SearchOption.AllDirectories).Single(), source);
            var wordsScope = (AssessmentScope.Words)scope;
            var projectPath = Directory.GetFiles(exportedCandidate, "*.fwdata", SearchOption.AllDirectories).Single();
            var words = wordsScope.WordForms.Select((word, index) => new WordAnalysis(
                index, word, 1, WordOutcome.NoAnalysis, "none")).ToArray();
            var evidence = new BatchInvocationEvidence("invocation", source, BatchInvocationEvidence.DigestFile(source),
                "sha256:executable", "words", "sha256:words", "tsv", "sha256:tsv", "stderr", "sha256:stderr",
                1000, 200000, 1);
            var lease = new AssessmentArtifactLease(directory);
            return Task.FromResult<IReadOnlyList<ProducedAssessment>>([
                new(AssessmentKind.Coverage, evidence.SourceBytesSha256, null, null, null, null, null,
                    new AssessmentRaw.Batch(new BatchAnalysis(words, 1000, projectPath, [])
                    { PerWordParserWorkLimit = wordsScope.PerWordParserWorkLimit })) { Invocation = evidence, ArtifactLease = lease }
            ]);
        }
    }
}
