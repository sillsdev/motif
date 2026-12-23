using SIL.Motif.Host;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Every Read-class verb that takes <c>--project</c> leaves both stores unchanged.
/// The MustRun verbs run to exit 0, so a successful run writes nothing.
/// The rest mostly refuse on this fixture, so for them equal digests prove only that a refusal writes nothing.
/// A Read verb that opens a store for writing fails by name (ReadVerbStoreAccess), so a refusal here is not a write.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ReadVerbsLeaveStoresUnchangedTests(
    ReadVerbsLeaveStoresUnchangedTests.Fixture fixture, Xunit.Abstractions.ITestOutputHelper output)
    : IClassFixture<ReadVerbsLeaveStoresUnchangedTests.Fixture>
{
    private static readonly string[] ProjectParameters = ["FwDataPath", "ProjectPath"];

    // Verbs asserted to run to exit 0 on this fixture: a published Baseline and an Assessment.
    private static readonly HashSet<string> MustRun =
    [
        "citations", "config show", "current get", "disposition list", "evidence export",
        "evidence list", "grammar progress", "inventory", "lexicon find", "list hypotheses", "list requests", "log",
        "overview", "parsimony expectations", "parsimony measures", "parsimony record-types", "pending-changes",
        "phonology-examples list", "progress", "project tag", "proposal review", "proposals", "report",
        "selection show", "source list", "texts list", "writing-systems",
        "lexical-entry", "grammar read", "guide list", "disposition show", "query forms",
    ];

    // Arguments beyond --project that let a verb reach its read path on this fixture.
    private IEnumerable<string> ExtraArguments(string verb) => verb switch
    {
        "report" => ["--assessment", fixture.AssessmentId, "--kind", "coverage"],
        "lexical-entry" => [CanonicalId.FromGuid(fixture.Seed.FirstSenseId).Value],
        "grammar read" => ["--kind", "phoneme"],
        "guide list" or "guide check" => ["--autonomous"],
        "disposition show" => [SeededProject.FirstForm],
        "query forms" => ["--at", "baseline"],
        _ => [],
    };

    public sealed class Fixture : IDisposable
    {
        private readonly PristineProjectFixture _pristine = new();
        internal readonly string WorkerRoot = MachineScope.UniqueScratch("motif-read-verbs-worker-");
        internal readonly string Project;
        internal readonly SeededProject Seed;
        internal readonly string AssessmentId = CanonicalId.Mint("assessment/").Value;
        internal readonly string ProjectStore;
        internal readonly string MachineStore;
        internal readonly string BeforeProjectDigest;
        internal readonly string BeforeMachineDigest;

        public Fixture()
        {
            Directory.CreateDirectory(WorkerRoot);
            Project = _pristine.CopyProjectFile();
            Seed = _pristine.Seed;
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(Project), WorkerRoot).Succeeded);
            SeedAssessment(Project, AssessmentId);
            // The project is already Known, so a verb that records it again would show as a changed row.
            Assert.Null(SIL.Motif.Worker.Store.KnownProjectRecorder.TryRecord(
                WorkerRoot, new ProjectLocator(Project, Path.GetFileNameWithoutExtension(Project))));
            ProjectStore = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(Project, Path.GetFileNameWithoutExtension(Project)));
            MachineStore = Path.Combine(WorkerRoot, "motif.db");
            BeforeProjectDigest = Dump(ProjectStore);
            BeforeMachineDigest = Dump(MachineStore);
        }

        public void Dispose()
        {
            try { Directory.Delete(WorkerRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            _pristine.Dispose();
        }
    }

    public static TheoryData<string> ReadVerbsThatTakeAProject()
    {
        var data = new TheoryData<string>();
        foreach (var command in CommandCatalog.All.Where(command => command.Agent == AgentClass.Read &&
            command.RequestType.GetConstructors().SelectMany(c => c.GetParameters())
                .Any(parameter => ProjectParameters.Contains(parameter.Name))))
            data.Add(command.Name);
        return data;
    }

    [Fact]
    public void TheCatalogHasReadVerbsThatTakeAProject() =>
        Assert.True(ReadVerbsThatTakeAProject().Count > 20);

    [Theory]
    [MemberData(nameof(ReadVerbsThatTakeAProject))]
    public void ReadVerbRunsToExit0OrRefusesAndLeavesBothStoresUnchanged(string verb)
    {
        var arguments = verb.Split(' ').Concat(["--project", fixture.Project]).ToList();
        arguments.AddRange(ExtraArguments(verb));

        for (var call = 0; call < 2; call++)
        {
            var run = CliInProcess.Run(fixture.WorkerRoot, null, developerCommands: true, [.. arguments]);
            output.WriteLine($"RAN {verb} exit={run.ExitCode} {(run.ExitCode == 0 ? "" : run.Error.Split('\n')[0])}");
            if (MustRun.Contains(verb)) Assert.True(run.ExitCode == 0, verb + ": " + run.Error + run.Output);
        }

        Assert.Equal(fixture.BeforeProjectDigest, Dump(fixture.ProjectStore));
        Assert.Equal(fixture.BeforeMachineDigest, Dump(fixture.MachineStore));
    }

    [Theory]
    [InlineData("overview")]
    [InlineData("query forms")]
    public async Task SubprocessReadVerbRunsToExit0AndLeavesBothStoresUnchanged(string verb)
    {
        // Real subprocess smoke tests: verify OS process exit code and store integrity across both stores.
        var arguments = verb.Split(' ').Concat(["--project", fixture.Project]).Concat(ExtraArguments(verb)).ToArray();

        var run = await CliProcess.RunWithoutRunnerAsync(fixture.WorkerRoot, null, developerCommands: true, arguments);

        Assert.True(run.ExitCode == 0, verb + ": " + run.Error + run.Output);
        Assert.Equal(fixture.BeforeProjectDigest, Dump(fixture.ProjectStore));
        Assert.Equal(fixture.BeforeMachineDigest, Dump(fixture.MachineStore));
    }

    // The digest of every table's rows and the schema, in a stable order: what sqlite3's .dump would print.
    private static string Dump(string path)
    {
        if (!File.Exists(path)) return "absent";
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        var text = new StringBuilder();
        var tables = new List<(string Name, string Sql)>();
        using (var master = connection.CreateCommand())
        {
            master.CommandText = "SELECT name, sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using var reader = master.ExecuteReader();
            while (reader.Read()) tables.Add((reader.GetString(0), reader.GetString(1)));
        }
        foreach (var (name, sql) in tables)
        {
            text.Append(sql).Append('\n');
            using var rows = connection.CreateCommand();
            rows.CommandText = $"SELECT * FROM \"{name}\";";
            using var reader = rows.ExecuteReader();
            var lines = new List<string>();
            while (reader.Read())
                lines.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i =>
                    reader.IsDBNull(i) ? "NULL" : reader.GetValue(i) is byte[] bytes ? Convert.ToHexString(bytes) : reader.GetValue(i).ToString())));
            lines.Sort(StringComparer.Ordinal);
            foreach (var line in lines) text.Append(name).Append(':').Append(line).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void SeedAssessment(string project, string assessmentId)
    {
        var selection = Selection.Create("test", ["motifa", "motifb"]);
        var words = new[]
        {
            new AssessedWord("motifa", "analysed", [new ParsedAnalysis(null, [], 0, "digest")]),
            new AssessedWord("motifb", "no-analysis", []),
        };
        var result = ProjectStoreCommand.Run<string>(project, "1.0", (database, _) =>
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                AssessmentId: assessmentId, ProposalId: null, ProposalIntentDigest: null, Assessor: "pangloss",
                Kind: "Coverage",
                ScopeJson: """{"words":[],"collect":[],"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                ScopeDigest: "sha256:" + new string('a', 64),
                Subject: new AssessmentSubject.Words(selection, "none", "1"),
                BaselineToken: "{}", OutcomeDigest: "sha256:" + new string('b', 64),
                SemanticDigest: "sha256:" + new string('c', 64),
                GrammarSourceSha256: "sha256:" + new string('a', 64), ModelFingerprint: "model", Pipeline: "pipeline",
                DiagnosticCount: 0, Material: new AssessmentRecordMaterial.Words(words)));
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(result.Succeeded);
    }
}
