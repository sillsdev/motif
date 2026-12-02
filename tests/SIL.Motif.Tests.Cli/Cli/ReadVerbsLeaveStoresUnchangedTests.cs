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
public sealed class ReadVerbsLeaveStoresUnchangedTests : IDisposable
{
    private static readonly string[] ProjectParameters = ["FwDataPath", "ProjectPath"];

    // Verbs asserted to run to exit 0 on this fixture: a published Baseline and an Assessment.
    private static readonly HashSet<string> MustRun =
    [
        "analyses", "citations", "config show", "corpora", "current get", "disposition list", "evidence export",
        "evidence list", "grammar progress", "inventory", "lexicon find", "list hypotheses", "list requests", "log",
        "overview", "parsimony expectations", "parsimony measures", "parsimony record-types", "pending-changes",
        "phonology-examples list", "progress", "project tag", "proposal review", "proposals", "report",
        "selection regression show", "selection show", "source list", "texts list", "writing-systems",
        "lexical-entry", "word-context", "grammar read", "guide list", "disposition show", "query forms",
    ];

    // Read verbs known to write the machine store (`project tag` refreshes last-seen).
    private static readonly HashSet<string> WritesMachineStore = ["project tag"];

    // Arguments beyond --project that let a verb reach its read path on this fixture.
    private IEnumerable<string> ExtraArguments(string verb) => verb switch
    {
        "report" => ["--assessment", _assessmentId, "--kind", "coverage"],
        "lexical-entry" => [CanonicalId.FromGuid(_seed.FirstSenseId).Value],
        "word-context" => ["--word", SeededProject.FirstForm],
        "grammar read" => ["--kind", "phoneme"],
        "guide list" or "guide check" => ["--autonomous"],
        "disposition show" => [SeededProject.FirstForm],
        "query forms" => ["--as-of", "baseline"],
        _ => [],
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-read-verbs-" + Guid.NewGuid().ToString("N"));
    private readonly string _workerRoot = Path.Combine(Path.GetTempPath(), "motif-read-verbs-worker-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly SeededProject _seed;
    private readonly string _assessmentId = CanonicalId.Mint("assessment/").Value;

    private readonly Xunit.Abstractions.ITestOutputHelper output;

    public ReadVerbsLeaveStoresUnchangedTests(PristineProjectFixture pristine, Xunit.Abstractions.ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_workerRoot);
        _project = pristine.CopyProjectFile();
        _seed = pristine.Seed;
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_project), _workerRoot).Succeeded);
        SeedAssessment();
        // The project is already Known, so a verb that records it again would show as a changed row.
        Assert.Null(SIL.Motif.Worker.Store.KnownProjectRecorder.TryRecord(
            _workerRoot, new ProjectLocator(_project, Path.GetFileNameWithoutExtension(_project))));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_workerRoot, recursive: true); } catch (IOException) { }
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
    public async Task ReadVerbRunsToExit0OrRefusesAndLeavesBothStoresUnchanged(string verb)
    {
        var arguments = verb.Split(' ').Concat(["--project", _project]).ToList();
        arguments.AddRange(ExtraArguments(verb));

        var projectStore = ProjectDatabaseCatalog.DatabasePathFor(new ProjectLocator(_project, Path.GetFileNameWithoutExtension(_project)));
        var machineStore = Path.Combine(_workerRoot, "motif.db");
        var before = (Dump(projectStore), Dump(machineStore));

        for (var call = 0; call < 2; call++)
        {
            var run = await CliProcess.RunWithoutRunnerAsync(_workerRoot, null, developerCommands: true, [.. arguments]);
            output.WriteLine($"RAN {verb} exit={run.ExitCode} {(run.ExitCode == 0 ? "" : run.Error.Split('\n')[0])}");
            if (MustRun.Contains(verb)) Assert.True(run.ExitCode == 0, verb + ": " + run.Error + run.Output);
        }

        Assert.Equal(before.Item1, Dump(projectStore));
        if (!WritesMachineStore.Contains(verb)) Assert.Equal(before.Item2, Dump(machineStore));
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

    private void SeedAssessment()
    {
        var selection = Selection.Create("test", ["motifa", "motifb"]);
        var words = new[]
        {
            new AssessedWord("motifa", "analysed", [new ParsedAnalysis(null, [], 0, "digest")]),
            new AssessedWord("motifb", "no-analysis", []),
        };
        var result = ProjectStoreCommand.Run<string>(_project, "1.0", (database, _) =>
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                AssessmentId: _assessmentId, ProposalId: null, ProposalIntentDigest: null, Assessor: "pangloss",
                Kind: "ParseTime",
                ScopeJson: """{"words":[],"collect":[],"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                ScopeDigest: "sha256:" + new string('a', 64),
                Subject: new AssessmentSubject.Words(selection, "none", "1"),
                BaselineToken: "{}", OutcomeDigest: "sha256:" + new string('b', 64),
                SemanticDigest: "sha256:" + new string('c', 64),
                GrammarSourceSha256: "sha256:" + new string('a', 64), ModelFingerprint: "model", Pipeline: "pipeline",
                DiagnosticCount: 0, Material: new AssessmentRecordMaterial.Words(words, null, null, [])));
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(result.Succeeded);
    }
}
