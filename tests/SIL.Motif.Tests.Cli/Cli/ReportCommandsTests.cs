using SIL.Motif.Host;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Assess;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Checks Report handlers over a paired store, including refusal and persisted rendering.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ReportCommandsTests : IDisposable
{
    private const string ProductVersion = "1.0";
    private const string GrammarSha = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private readonly string _root =
        MachineScope.UniqueScratch("motif-report-cmd-");
    private readonly PristineProjectFixture _pristine;
    private string _project;

    public ReportCommandsTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "sample.fwdata");
        File.WriteAllText(_project, "<languageproject/>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ListKinds_ListsCoverageAndApprovedMorphologyCorrectness()
    {
        var result = ReportCommands.ListKinds(new ListReportKindsRequest());

        Assert.True(result.Succeeded);
        Assert.Contains(result.Value!.Kinds, kind => kind.Kind == "coverage");
        Assert.Contains(result.Value.Kinds, kind => kind.Kind == "correctness");
        Assert.Contains("coverage  ", CommandTextRenderer.Render(result, asJson: false).Output,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AskingForAKindOutsideTheRegistry_Refuses()
    {
        var assessmentId = RecordAssessment("Coverage", ("a", true), ("b", false));

        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "nonsense-kind", null, null), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("report.invalid-kind", result.Refusal!.Code);
        Assert.Equal("nonsense-kind", result.Refusal.Facts["kind"]);
    }

    [Fact]
    public void ACorrectnessReportOverACoverageAssessment_RefusesNamingTheReason()
    {
        var assessmentId = RecordAssessment("Coverage", ("a", true), ("b", false));

        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "correctness", null, null), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("report.refused", result.Refusal!.Code);
        Assert.Equal(FailureReason.Refused, result.Refusal.Reason);
        Assert.Contains("requires 'Correctness'", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Coverage", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACorrectnessReportWithoutMaterial_RefusesNamingTheMissingAssessmentCapability()
    {
        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, null, "correctness", null, null), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("report.refused", result.Refusal!.Code);
        Assert.Contains("Assessment", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GenericReportCommandCannotProduceParsimonyWithoutFrozenInputs()
    {
        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, null, "parsimony", null, null), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("report.refused", result.Refusal!.Code);
        Assert.Contains("frozen Baseline evidence bundle", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACoverageReport_IsComputedFromTheAssessmentAndStoresNothing()
    {
        using var culture = new CultureScope(CultureInfo.GetCultureInfo("en-US"));
        var assessmentId = RecordAssessment("Coverage", ("motifa", true), ("motifb", false));

        var jsonResult = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null), TestActors.Person);
        Assert.True(jsonResult.Succeeded);
        var response = jsonResult.Value!;
        Assert.Equal("coverage", response.Kind);
        Assert.Contains("50.0%", response.Text, StringComparison.Ordinal);

        Assert.Null(LatestStoredReport("coverage"));
    }

    [Fact]
    public void AReportOverTheReadBudgetIsRefusedWithoutOutAndWrittenWholeToAFileWithIt()
    {
        // A 3000-word coverage report measured 50228 bytes against the 8192-byte read budget.
        var assessmentId = RecordAssessment("Coverage", Enumerable.Range(0, 3000).Select(i => ($"motif{i}", i % 2 == 0)).ToArray());

        var refused = ReportCommands.Produce(new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null), TestActors.Person);
        Assert.Equal("report.over-budget", refused.Refusal!.Code);
        Assert.Equal("8192", refused.Refusal.Facts["budgetBytes"]);
        Assert.True(int.Parse(refused.Refusal.Facts["bytes"], CultureInfo.InvariantCulture) > 8192);
        Assert.Contains("--out", refused.Refusal.Message, StringComparison.Ordinal);

        var file = Path.Combine(_root, "report.md");
        var written = ReportCommands.Produce(new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null, file), TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        Assert.Equal(("coverage", ""), (written.Value!.Kind, written.Value.Text));
        Assert.Equal(file, written.Value.Out!.Path);
        Assert.Contains("searches completed", File.ReadAllText(file), StringComparison.Ordinal);
        Assert.False(ReportCommands.Produce(new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null, file), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ACorrectnessReportNarrowedWithWordFitsTheReadBudgetAndFiltersSelectionWords()
    {
        var words = Enumerable.Range(0, 500).Select(i => ($"motif{i}", i == 42)).ToArray();
        var assessmentId = RecordAssessment("Correctness", words);

        var whole = ReportCommands.Produce(new ProduceReportRequest(_project, ProductVersion, assessmentId, "correctness", null, null), TestActors.Person);
        Assert.False(whole.Succeeded);
        Assert.Equal("report.over-budget", whole.Refusal!.Code);

        var narrowed = ReportCommands.Produce(new ProduceReportRequest(_project, ProductVersion, assessmentId, "correctness", "motif42", null), TestActors.Person);
        Assert.True(narrowed.Succeeded, narrowed.Refusal?.Message);
        Assert.Equal(["motif42"], narrowed.Value!.SelectionWords);
        Assert.Contains("motif42:", narrowed.Value.Text, StringComparison.Ordinal);
        Assert.Contains("Readings (1):", narrowed.Value.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("motif41:", narrowed.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ACorrectnessReportNarrowedWithWord_MatchesNfcAndWritesOnlyNarrowedRowToOut()
    {
        var words = Enumerable.Range(0, 500)
            .Select(i => (i == 42 ? "caf\u00e9" : $"motif{i}", i == 42))
            .ToArray();
        var assessmentId = RecordAssessment("Correctness", words);

        var narrowed = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "correctness", "cafe\u0301", null),
            TestActors.Person);
        Assert.True(narrowed.Succeeded, narrowed.Refusal?.Message);
        Assert.Equal(["caf\u00e9"], narrowed.Value!.SelectionWords);
        Assert.Equal(1, narrowed.Value.TotalSearches);
        Assert.Equal(1, narrowed.Value.CompletedSearches);
        Assert.Contains("caf\u00e9:", narrowed.Value.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("motif0:", narrowed.Value.Text, StringComparison.Ordinal);

        var file = Path.Combine(_root, "narrowed.md");
        var written = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "correctness", "cafe\u0301", null, file),
            TestActors.Person);
        Assert.True(written.Succeeded, written.Refusal?.Message);
        var content = File.ReadAllText(file);
        Assert.Contains("caf\u00e9:", content, StringComparison.Ordinal);
        Assert.DoesNotContain("motif0:", content, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportCliArgv_CorrectnessWithWordAndText_EmitsNarrowedJsonAndRefusesText()
    {
        var words = Enumerable.Range(0, 500)
            .Select(i => (i == 42 ? "caf\u00e9" : $"motif{i}", i == 42))
            .ToArray();
        var assessmentId = RecordAssessment("Correctness", words);

        var narrowed = CliInProcess.Run(_root, null, false,
            "report", "--project", _project, "--assessment", assessmentId,
            "--kind", "correctness", "--word", "cafe\u0301", "--json");
        Assert.True(narrowed.ExitCode == 0, narrowed.Error);
        using var json = System.Text.Json.JsonDocument.Parse(narrowed.Output);
        Assert.Equal("correctness", json.RootElement.GetProperty("kind").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("totalSearches").GetInt32());
        Assert.Equal(1, json.RootElement.GetProperty("completedSearches").GetInt32());
        Assert.Equal(["caf\u00e9"],
            json.RootElement.GetProperty("selectionWords").EnumerateArray().Select(e => e.GetString()!).ToArray());
        var text = json.RootElement.GetProperty("text").GetString()!;
        Assert.Contains("caf\u00e9:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("motif0:", text, StringComparison.Ordinal);

        var withText = CliInProcess.Run(_root, null, false,
            "report", "--project", _project, "--assessment", assessmentId,
            "--kind", "correctness", "--text", "some-text", "--json");
        Assert.NotEqual(0, withText.ExitCode);
        using var err = System.Text.Json.JsonDocument.Parse(withText.Error);
        Assert.Equal("report.refused", err.RootElement.GetProperty("code").GetString());
        Assert.Contains("--text", err.RootElement.GetProperty("message").GetString(),
            StringComparison.Ordinal);

        var coverageWord = CliInProcess.Run(_root, null, false,
            "report", "--project", _project, "--assessment", assessmentId,
            "--kind", "coverage", "--word", "motif42", "--json");
        Assert.NotEqual(0, coverageWord.ExitCode);
        using var covErr = System.Text.Json.JsonDocument.Parse(coverageWord.Error);
        Assert.Equal("report.refused", covErr.RootElement.GetProperty("code").GetString());
        Assert.Contains("--word", covErr.RootElement.GetProperty("message").GetString(),
            StringComparison.Ordinal);
        Assert.Contains("correctness", covErr.RootElement.GetProperty("message").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ACorrectnessReportNarrowedWithWord_TrimsInputAndSkipsDecodingUnrelatedWords()
    {
        var assessmentId = RecordAssessment("Correctness",
            Enumerable.Range(0, 50).Select(i => ($"motif{i}", i == 17)).ToArray());
        var storePath = ProjectDatabaseCatalog.DatabasePathFor(
            new ProjectLocator(_project, Path.GetFileNameWithoutExtension(_project)));
        using (var connection = new SqliteConnection($"Data Source={storePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE WordResults SET ExtraJson = '{not-json' WHERE Word = 'motif0';";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var narrowed = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "correctness", "  motif17  ", null),
            TestActors.Person);

        Assert.True(narrowed.Succeeded, narrowed.Refusal?.Message);
        Assert.Equal(["motif17"], narrowed.Value!.SelectionWords);
        Assert.Equal(1, narrowed.Value.TotalSearches);
        Assert.Equal(1, narrowed.Value.CompletedSearches);
        Assert.Contains("motif17:", narrowed.Value.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("motif0:", narrowed.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryReadingsFromAssessmentCli_ReturnsSavedReadingsAndRefusesMissingOrVs()
    {
        var words = new[] { "caf\u00e9", "other" };
        var assessmentId = RecordAssessment("Correctness", words,
        [
            SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("caf\u00e9", true),
            SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word("other", true),
        ]);

        var jsonRun = CliInProcess.Run(_root, null, false,
            "query", "readings", "--project", _project, "--in", "assessment:" + assessmentId,
            "--where", "word is cafe\u0301", "--json");
        Assert.True(jsonRun.ExitCode == 0, jsonRun.Error);
        using var doc = System.Text.Json.JsonDocument.Parse(jsonRun.Output);
        Assert.Equal("readings", doc.RootElement.GetProperty("subject").GetString());
        Assert.Equal("assessment:" + assessmentId, doc.RootElement.GetProperty("in").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("counts").GetProperty("words").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("counts").GetProperty("scannedWords").GetInt32());
        var row = doc.RootElement.GetProperty("rows")[0];
        Assert.Equal("caf\u00e9", row.GetProperty("word").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, row.GetProperty("side").ValueKind);
        Assert.Equal(1, row.GetProperty("signature").GetArrayLength());

        var textRun = CliInProcess.Run(_root, null, false,
            "query", "readings", "--project", _project, "--in", "assessment:" + assessmentId,
            "--where", "word is cafe\u0301");
        Assert.True(textRun.ExitCode == 0, textRun.Error);
        Assert.Contains($"# readings at assessment:{assessmentId}: 1 matched", textRun.Output, StringComparison.Ordinal);
        Assert.Contains("caf\u00e9", textRun.Output, StringComparison.Ordinal);

        var withVs = CliInProcess.Run(_root, null, false,
            "query", "readings", "--project", _project, "--in", "assessment:" + assessmentId,
            "--vs", "baseline", "--json");
        Assert.NotEqual(0, withVs.ExitCode);

        var missing = CliInProcess.Run(_root, null, false,
            "query", "readings", "--project", _project, "--in", "assessment:" + CanonicalId.Mint("assessment/").Value, "--json");
        Assert.NotEqual(0, missing.ExitCode);
        using var missErr = System.Text.Json.JsonDocument.Parse(missing.Error);
        Assert.Equal(RefusalCodes.AssessAssessmentNotFound, missErr.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("older")]
    [InlineData("newer")]
    public void ReportingOnAnAssessmentLeavesAMissingOlderOrNewerStoreUnchanged(string state)
    {
        var storePath = ProjectDatabaseCatalog.DatabasePathFor(
            new ProjectLocator(_project, Path.GetFileNameWithoutExtension(_project)));
        if (state != "missing")
        {
            Assert.True(ProjectStoreCommand.Run(_project, ProductVersion,
                (_, _) => CommandOutcome<string>.Success("created")).Succeeded);
            using var connection = new SqliteConnection($"Data Source={storePath};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA user_version = {MotifSchema.CurrentSchema + (state == "older" ? -1 : 1)};";
            command.ExecuteNonQuery();
        }
        string[] StoreFiles() => Directory.GetFiles(_root).Where(path =>
            !path.EndsWith("-wal", StringComparison.Ordinal) && !path.EndsWith("-shm", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        var before = StoreFiles().ToDictionary(path => path, File.ReadAllBytes);

        var result = ReportCommands.Produce(new ProduceReportRequest(
            _project, ProductVersion, CanonicalId.Mint("assessment/").Value, "coverage", null, null), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal(state == "missing" ? "report.assessment-not-found" : "store.other-version", result.Refusal!.Code);
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), StoreFiles());
        foreach (var file in before) Assert.Equal(file.Value, File.ReadAllBytes(file.Key));
        Assert.Equal(state != "missing", File.Exists(storePath));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("unsupported-model-version")]
    public void ACoverageReportThatNeedsTheCasingOfAProjectItCannotOpenRefusesWithNoFigure(string damage)
    {
        _project = _pristine.CopyProjectFile();
        var assessmentId = RecordAssessment("Coverage", ("Motifa", false), ("Motifb", false), ("motifc", true));
        var content = File.ReadAllText(_project);
        File.WriteAllText(_project, damage == "truncated"
            ? content[..(content.Length / 2)]
            : new Regex("version=\"[0-9]{7}\"").Replace(content, "version=\"9999999\"", 1));

        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null), TestActors.Person);

        Assert.False(result.Succeeded, result.Value?.Text);
        Assert.Equal("report.refused", result.Refusal!.Code);
        Assert.Contains("the project could not be opened", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("run this report again", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("click", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("%", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOlderProjectTellsACoverageReportToRunAgainOnce()
    {
        _project = _pristine.CopyProjectFile();
        var assessmentId = RecordAssessment("Coverage", ("Motifa", false), ("Motifb", false), ("motifc", true));
        OlderModelProject.Downgrade(_project);

        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null), TestActors.Person);

        Assert.False(result.Succeeded, result.Value?.Text);
        Assert.Contains("was saved by an older FieldWorks", result.Refusal!.Message, StringComparison.Ordinal);
        Assert.EndsWith("then run this command again.", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACoverageReportCountsAWordThroughTheLowercaseFormByTheProjectsCasing()
    {
        _project = _pristine.CopyProjectFile();
        var assessmentId = RecordAssessment("Coverage", ["Motifa", "MOTIFA"],
        [
            new AssessedWord("Motifa", "no-analysis", []),
            new AssessedWord("MOTIFA", "no-analysis", []),
            new AssessedWord("motifa", "analysed", []) { LowercaseOf = "Motifa" },
        ]);

        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Contains("2 of the listed words parsed only through a lowercase form", result.Value!.Text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ACoverageReportWhoseWordsNeedNoCasingAnswersWithoutOpeningTheProject()
    {
        var assessmentId = RecordAssessment("Coverage", ("Motifa", true), ("motifb", false));

        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Contains("50", result.Value!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ACoverageReportListsOnlyTheWordsItCounts()
    {
        var assessmentId = RecordAssessment("Coverage", ["Motifa"],
        [
            new AssessedWord("Motifa", "no-analysis", []),
            new AssessedWord("motifa", "analysed", []) { LowercaseOf = "Motifa" },
        ]);

        var result = ReportCommands.Produce(
            new ProduceReportRequest(_project, ProductVersion, assessmentId, "coverage", null, null), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(["Motifa"], result.Value!.SelectionWords);
    }

    private string RecordAssessment(string kind, params (string Word, bool Analysed)[] words) =>
        RecordAssessment(kind, words.Select(w => w.Word).ToArray(), words
            .Select(w => kind == "Correctness"
                ? SIL.Motif.Tests.TestFixtures.CorrectnessFixture.Word(w.Word, w.Analysed)
                : new AssessedWord(w.Word, w.Analysed ? "analysed" : "no-analysis", []))
            .ToArray());

    private string RecordAssessment(string kind, string[] selected, AssessedWord[] assessedWords)
    {
        var selection = Selection.Create("test", selected);
        var assessmentId = CanonicalId.Mint("assessment/").Value;

        var result = ProjectStoreCommand.Run<string>(_project, ProductVersion, (database, _) =>
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                AssessmentId: assessmentId,
                ProposalId: null,
                ProposalIntentDigest: null,
                Assessor: "pangloss",
                Kind: kind,
                ScopeJson: """{"words":[],"collect":[],"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                ScopeDigest: "sha256:" + new string('a', 64),
                Subject: new AssessmentSubject.Words(selection, "none", "1"),
                BaselineToken: System.Text.Json.JsonSerializer.Serialize(
                    new BaselineToken("project-1", "sha256:" + new string('a', 64), "1", "2026-09-05T11:02:00Z", "sha256:" + new string('b', 64)),
                    SIL.Motif.Contract.MotifJson.CreateOptions()),
                OutcomeDigest: "sha256:" + new string('b', 64),
                SemanticDigest: "sha256:" + new string('c', 64),
                GrammarSourceSha256: GrammarSha,
                ModelFingerprint: "model",
                Pipeline: "pipeline",
                DiagnosticCount: 0,
                Material: new AssessmentRecordMaterial.Words(assessedWords)));
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(result.Succeeded);
        return assessmentId;
    }

    private ReportRecord? LatestStoredReport(string kind)
    {
        ReportRecord? stored = null;
        var result = ProjectStoreCommand.Run<string>(_project, ProductVersion, (database, _) =>
        {
            stored = new ReportRepository(database).GetLatest(kind);
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(result.Succeeded);
        return stored;
    }
}
