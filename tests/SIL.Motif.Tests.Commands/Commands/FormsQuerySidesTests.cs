using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using Xunit;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins <c>query forms --at</c> and <c>--vs</c> over every state kind, each read through the same resolver and parse index corpus forms uses.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class FormsQuerySidesTests(
    PristineProjectFixture pristine,
    FormsQuerySidesTests.SharedFormsQueryFixture shared)
    : IClassFixture<FormsQuerySidesTests.SharedFormsQueryFixture>, IDisposable
{
    /// <summary>Shares prebuilt baseline and baha-stem project snapshots plus the default parse cache.</summary>
    public sealed class SharedFormsQueryFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-forms-query-sides-");
        private readonly string _baselineDir;
        private readonly string _bahaDir;
        private string? _fwDataName;
        private bool _built;

        public SharedFormsQueryFixture()
        {
            _baselineDir = Path.Combine(_root, "baseline-template");
            _bahaDir = Path.Combine(_root, "baha-template");
            DefaultParseCache = Path.Combine(_root, "default-parse-cache");
        }

        internal string DefaultParseCache { get; }

        internal string BaselineFwDataName => _fwDataName
            ?? throw new InvalidOperationException("Baseline snapshot has not been built.");

        internal void EnsureBuilt(PristineProjectFixture pristine)
        {
            if (_built) return;
            var buildDir = Path.Combine(_root, "baha-build");
            try
            {
                var source = GroupCorpusFixture.Create(pristine);
                var fwDataName = Path.GetFileName(source);
                SnapshotDirectoryAtomic(Path.GetDirectoryName(source)!, _baselineDir);

                if (Directory.Exists(buildDir))
                    Directory.Delete(buildDir, recursive: true);
                CopyDirectory(_baselineDir, buildDir);
                GroupCorpusFixture.AddBahaStem(Path.Combine(buildDir, fwDataName));
                SnapshotDirectoryAtomic(buildDir, _bahaDir);
                Directory.Delete(buildDir, recursive: true);

                _fwDataName = fwDataName;
                _built = true;
            }
            catch
            {
                TryDeleteDirectory(buildDir);
                TryDeleteDirectory(_bahaDir);
                TryDeleteDirectory(_baselineDir);
                _fwDataName = null;
                _built = false;
                throw;
            }
        }

        internal void CopyBaselineTo(PristineProjectFixture pristine, string destDir)
        {
            EnsureBuilt(pristine);
            CopyDirectory(_baselineDir, destDir);
        }

        internal void CopyBahaTo(PristineProjectFixture pristine, string destDir)
        {
            EnsureBuilt(pristine);
            CopyDirectory(_bahaDir, destDir);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            QuiesceAllDatabases(sourceDir);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        internal static void CopyDirectory(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        internal static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
        }

        internal static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }
    }

    private readonly string _root = MachineScope.Scratch("SIL.Motif.FormsQuerySidesTests", Guid.NewGuid().ToString("N"));

    private static QueryRecord Forms(string? asOf, string? sides = null, string? sort = null, params QueryCondition[] where) =>
        new(QuerySources.Forms, where, [], At: asOf, Vs: sides, Sort: sort);

    private FormsQueryResponse Run(TrialsTests.ProjectFixture fixture, QueryRecord query, IRealizesIndexBuilder? builder = null)
    {
        // Only the default NewParse shares a cache; capped/timedOut instances share the same Identity.
        var cacheRoot = builder is null
            ? shared.DefaultParseCache
            : Path.Combine(_root, "parse-cache-" + Guid.NewGuid().ToString("N"));
        var outcome = FormsQueryCommand.RunBuilt(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test", query), TestActors.Person, null, null,
            builder ?? new NewParse(), cacheRoot);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    // Parses each word as one morph; words in capped or timedOut stop at the limit or timeout.
    private sealed class NewParse(string[]? capped = null, string[]? timedOut = null) : IRealizesIndexBuilder
    {
        public string Identity => "new-parse-0000001";

        public List<string> Grammars { get; } = [];

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            Grammars.Add(grammarPath);
            var path = Path.Combine(Directory.CreateTempSubdirectory("new-parse").FullName, "analyses.jsonl");
            File.WriteAllLines(path, words.Select((word, index) =>
                "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":" + index + ",\"word\":\"" + word + "\",\"elapsedMs\":0,\"capped\":" + Flag(capped, word) + ",\"timedOut\":" + Flag(timedOut, word) + ",\"invalidShape\":false," +
                "\"analyses\":[{\"morphs\":[{\"form\":\"573d0f58-2271-409c-ba66-dac1d356373a\",\"msa\":\"568c4482-a8ab-46c5-8434-beadf5fcd625\",\"inflType\":null,\"guessedString\":null}]," +
                "\"morphSpans\":{\"morphemes\":[{\"item\":0,\"reason\":null,\"rule\":null,\"spans\":[{\"offsets\":[0," + word.Length + "],\"segments\":[0," + word.Length + "],\"text\":\"" + word + "\"}]}]," +
                "\"segmentCount\":" + word.Length + ",\"surface\":\"" + word + "\",\"unattributed\":[]}}],\"unavailable\":[]}"));
            return path;
        }

        private static string Flag(string[]? words, string word) => words?.Contains(word) == true ? "true" : "false";
    }

    private void InstallBaseline(TrialsTests.ProjectFixture fixture, bool withBaha = false)
    {
        var record = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        var targetDir = Path.GetDirectoryName(record.FwDataPath)!;
        Directory.CreateDirectory(targetDir);
        if (withBaha) shared.CopyBahaTo(pristine, targetDir);
        else shared.CopyBaselineTo(pristine, targetDir);
        var copied = Path.Combine(targetDir, shared.BaselineFwDataName);
        if (copied != record.FwDataPath) File.Move(copied, record.FwDataPath, true);
    }

    private string InstallTrial(TrialsTests.ProjectFixture fixture, string proposalJson, string proposalId, out string scratch)
    {
        var jobId = "trial/sides-" + Guid.NewGuid().ToString("N");
        fixture.CreateJob(proposalJson, "2026-09-24T11:00:00Z", jobId, ["trial-root"]);
        scratch = TrialScratchPath.ForJob(jobId);
        var baseline = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        shared.CopyBahaTo(pristine, scratch);
        var copied = Path.Combine(scratch, shared.BaselineFwDataName);
        var target = Path.Combine(scratch, Path.GetFileName(baseline.FwDataPath));
        if (copied != target) File.Move(copied, target, true);
        return jobId;
    }

    // Pinned to a parser digest, so a Trial copy's freshness is decidable wherever a parser is installed.
    private static void RecordTrialRoot(TrialsTests.ProjectFixture fixture, TrialsTests.SavedProposal proposal) =>
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.Coverage, invocation: new BatchInvocationEvidence(
            "invocation-trial-root", "source", "source-hash", "sha256:parser", "words", "words-hash", "tsv", "tsv-hash",
            "stderr", "stderr-hash", null, ParserWorkLimit.Default, 1));

    private static QueryCondition Only(string forms) => new("form", "in", forms);

    private static QueryPairedRow Row(FormsQueryResponse response, string form) =>
        response.Sides!.Rows.Single(row => (row.At ?? row.Vs)!.Form.Form == form);

    [Fact]
    public void TheBaselineReadsWithoutAnyTrialAndCarriesTheIndexParseOfEachWord()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var response = Run(fixture, Forms("baseline"));
        var state = Assert.Single(response.Sides!.States);
        Assert.Equal((QuerySideNames.At, QuerySideNames.Ready, "baseline"), (state.Side, state.Status, state.Source));
        Assert.Equal(QuerySideNames.At, response.Sides.Mode);
        var alternate = Row(response, "kaonan").At!;
        Assert.Equal(("alternate", "kaon", ReadingStates.Parsed, 3L), (alternate.Form.Kind, alternate.Form.Base, alternate.Parse.State, alternate.Form.Tokens));
        var morph = Assert.Single(Assert.Single(alternate.Parse.Readings).Morphs);
        Assert.Equal(("573d0f58-2271-409c-ba66-dac1d356373a", "kaonan"), (morph.Form, morph.Text));
        Assert.IsType<MorphPlace.Placed>(morph.Place);
        Assert.NotEmpty(BaselineSet.SignatureText(new WordReadings(alternate.Parse.State, alternate.Parse.Readings)));
        Assert.Null(Row(response, "kaonan").Vs);
        var lexeme = Row(response, "kaon").At!;
        Assert.Equal(("lexeme", RowParse.Absent, (long?)null), (lexeme.Form.Kind, lexeme.Parse.State, lexeme.Form.Tokens));
        Assert.Empty(lexeme.Parse.Readings);
        Assert.Equal("", BaselineSet.SignatureText(new WordReadings(lexeme.Parse.State, lexeme.Parse.Readings)));
        Assert.Equal(response.Sides.Rows.Count, response.Result.Rows.Count);
    }

    [Fact]
    public void ACappedOrTimedOutWordKeepsItsOwnParseStateAsCorpusFormsReportsIt()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var capped = Run(fixture, Forms("baseline", null, null, Only("kaonan")), new NewParse(capped: ["kaonan"]));
        Assert.Equal(ReadingStates.Capped, Row(capped, "kaonan").At!.Parse.State);
        var slow = Run(fixture, Forms("baseline", null, null, Only("kaonan")), new NewParse(timedOut: ["kaonan"]));
        Assert.Equal(ReadingStates.TimedOut, Row(slow, "kaonan").At!.Parse.State);
    }

    [Fact]
    public void AVsWithoutAtAndAGroupedVsAreRefusedWithTheirOwnCodes()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        string Code(QueryRecord query) => FormsQueryCommand.Run(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test", query), TestActors.Person).Refusal!.Code;
        Assert.Equal(RefusalCodes.QueryInvalid, Code(Forms(null, "baseline")));
        Assert.Equal(RefusalCodes.QueryInvalid, Code(Forms(proposal.Id.Value, "baseline") with { Group = ["kind"] }));
    }

    [Fact]
    public void WithoutAtTheQueryStillNeedsATrial()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var outcome = FormsQueryCommand.Run(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test", Forms(null)), TestActors.Person);
        Assert.Equal(RefusalCodes.QueryNoTrialRows, outcome.Refusal!.Code);
    }

    [Fact]
    public void AProposalWithNoTrialTriesAScratchBuildAndNamesWhyItDidNotUseATrialCopy()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var proposal = fixture.SaveProposal();
        var outcome = FormsQueryCommand.Run(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test", Forms(proposal.Id.Value)), TestActors.Person);
        Assert.False(outcome.Succeeded);
        Assert.Contains("No Trial copy was used because no Trial is recorded for it", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AProposalWithATrialReadsItsCopyUnderThePostProposalGrammar()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var proposal = fixture.SaveProposal();
        RecordTrialRoot(fixture, proposal);
        var job = InstallTrial(fixture, proposal.Json, proposal.Id.Value, out var scratch);
        try
        {
            var response = Run(fixture, Forms(proposal.Id.Value));
            var state = Assert.Single(response.Sides!.States);
            Assert.Equal((QuerySideNames.Ready, job), (state.Status, state.TrialId));
            var baha = Row(response, "baha").At!;
            Assert.Equal(("lexeme", "parsed"), (baha.Form.Kind, baha.Parse.State));
            Assert.Single(baha.Parse.Readings);
            Assert.Equal("baha", Assert.Single(Assert.Single(baha.Parse.Readings).Morphs).Text);
            Assert.Contains("this grammar's own parse", state.Note);
            Assert.Null(Row(response, "baha").Vs);
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    [Fact]
    public void BothSidesComeSideBySideAndALabelNamesWhereEachCameFrom()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var proposal = fixture.SaveProposal();
        RecordTrialRoot(fixture, proposal);
        InstallTrial(fixture, proposal.Json, proposal.Id.Value, out var scratch);
        try
        {
            var both = Run(fixture, Forms(proposal.Id.Value, "baseline", "form"));
            Assert.Equal([QuerySideNames.At, QuerySideNames.Vs], both.Sides!.States.Select(state => state.Side));
            Assert.Equal([QuerySideNames.LabelTrialCopy, QuerySideNames.LabelExact], both.Sides.States.Select(state => state.Label));
            var kaonan = Row(both, "kaonan");
            Assert.Equal(kaonan.At!.Form.Id, kaonan.Vs!.Form.Id);
            Assert.Equal(("parsed", "kaonan"), (kaonan.Vs.Parse.State, kaonan.Vs.Parse.Readings[0].Morphs[0].Text));
            Assert.Equal(("parsed", "kaonan"), (kaonan.At.Parse.State, kaonan.At.Parse.Readings[0].Morphs[0].Text));
            var baha = Row(both, "baha");
            Assert.Null(baha.Vs);
            Assert.Equal("parsed", baha.At!.Parse.State);
            var atForms = both.Sides.Rows.Select(row => row.At?.Form.Form).Where(form => form is not null).ToList();
            Assert.Equal(atForms.Order(StringComparer.Ordinal), atForms);
            AssertShape(both);
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    [Fact]
    public void AVsRowCarriesTheExactKeysTheLanesPortAgainst()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var proposal = fixture.SaveProposal();
        RecordTrialRoot(fixture, proposal);
        InstallTrial(fixture, proposal.Json, proposal.Id.Value, out var scratch);
        try
        {
            var both = Run(fixture, Forms(proposal.Id.Value, "baseline", null, Only("kaonan")));
            using var document = JsonDocument.Parse(ProjectionJson.Serialize(both));
            var row = document.RootElement.GetProperty("sides").GetProperty("rows")[0];
            Assert.Equal(["id", "at", "vs"], row.EnumerateObject().Select(property => property.Name));
            foreach (var side in new[] { "at", "vs" })
            {
                Assert.Equal(["form", "parse"], row.GetProperty(side).EnumerateObject().Select(property => property.Name));
                Assert.Equal(["state", "surface", "readings", "complete"], row.GetProperty(side).GetProperty("parse").EnumerateObject().Select(property => property.Name));
            }
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    [Fact]
    public void AtTrialReadsTheTrialCopyWithOrWithoutASort()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var proposal = fixture.SaveProposal();
        RecordTrialRoot(fixture, proposal);
        var job = InstallTrial(fixture, proposal.Json, proposal.Id.Value, out var scratch);
        try
        {
            Assert.StartsWith("trial/", job);
            var plain = Run(fixture, Forms("trial:" + job));
            var sorted = Run(fixture, Forms("trial:" + job, null, "form:desc"));
            Assert.Equal([QuerySideNames.LabelTrialCopy], plain.Sides!.States.Select(state => state.Label));
            Assert.Equal(job, plain.Sides.States[0].TrialId);
            Assert.Equal(plain.Sides.Rows.Select(row => row.Id).Order(StringComparer.Ordinal), sorted.Sides!.Rows.Select(row => row.Id).Order(StringComparer.Ordinal));
            Assert.Equal("parsed", Row(plain, "baha").At!.Parse.State);
            Assert.Equal("parsed", Row(sorted, "baha").At!.Parse.State);
            var versus = Run(fixture, Forms(QuerySideNames.Baseline, "trial:" + job));
            Assert.Equal([QuerySideNames.LabelExact, QuerySideNames.LabelTrialCopy], versus.Sides!.States.Select(state => state.Label));
            Assert.Equal(job, versus.Sides.States[1].TrialId);
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    // Only a grammar the test names gives its words a reading, so each state's own parse shows in the rows.
    private sealed class ParseOnly(string folder) : IRealizesIndexBuilder
    {
        public string Identity => "parse-only-0000001";

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
            new NewParse(capped: grammarPath.StartsWith(folder, StringComparison.Ordinal) ? null : words.ToArray()).Build(grammarPath, words, progress, cancellationToken);
    }

    [Fact]
    public void CorpusFormsAtATrialAndAtAProposalReadThatGrammarsOwnParseAgainstTheBaseline()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var proposal = fixture.SaveProposal();
        RecordTrialRoot(fixture, proposal);
        var job = InstallTrial(fixture, proposal.Json, proposal.Id.Value, out var scratch);
        try
        {
            var corpus = Path.Combine(_root, "words.tsv");
            File.WriteAllText(corpus, "kaonan\t3\nbaha\t2\n");
            foreach (var state in new[] { "trial:" + job, proposal.Id.Value })
            {
                var outcome = CorpusQueryCommand.Forms(new CorpusFormsRequest(corpus, ProjectPath: fixture.Project.FullFwDataPath, At: state, Vs: "baseline"),
                    TestActors.Person, null, default, new ParseOnly(scratch), Path.Combine(_root, "corpus-cache-" + Guid.NewGuid().ToString("N")));
                Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
                Assert.Equal([QuerySideNames.LabelTrialCopy, QuerySideNames.LabelExact], outcome.Value!.States!.Select(note => note.Label));
                var kaonan = outcome.Value.Rows.Single(row => row.Form == "kaonan");
                Assert.Equal((ReadingStates.Parsed, 1), (kaonan.ParseState, kaonan.Readings));
                Assert.NotEmpty(kaonan.Signature!);
                Assert.Equal((ReadingStates.Capped, "unknown"), (kaonan.Vs!.ParseState, kaonan.Vs.ChangeKind));
            }
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    [Fact]
    public void FileAndRetireStatesReadThroughTheSameResolverAndIndex()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var baseline = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        var file = Run(fixture, Forms("file:" + baseline.FwDataPath));
        Assert.Equal((QuerySideNames.LabelExact, "file:" + baseline.FwDataPath), (file.Sides!.States[0].Label, file.Sides.States[0].Source));
        Assert.Equal("parsed", Row(file, "kaonan").At!.Parse.State);
        var retired = Run(fixture, Forms("retire:form:573d0f58-2271-409c-ba66-dac1d356373a"));
        Assert.Equal(QuerySideNames.LabelEstimate, retired.Sides!.States[0].Label);
        var kaonan = Row(retired, "kaonan").At!;
        Assert.Equal((ReadingStates.None, ""), (kaonan.Parse.State, BaselineSet.SignatureText(new WordReadings(kaonan.Parse.State, kaonan.Parse.Readings))));
        Assert.Empty(kaonan.Parse.Readings);
        var draft = FormsQueryCommand.Run(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test", Forms("draft:anything")), TestActors.Person).Refusal!;
        Assert.Equal(RefusalCodes.QueryStateInvalid, draft.Code);
    }

    // A file whose forms differ from the project's Baseline: it has the stem baha the project lacks.
    private string DifferentFile(TrialsTests.ProjectFixture fixture)
    {
        var baseline = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        var folder = Path.Combine(_root, "other-" + Guid.NewGuid().ToString("N"));
        shared.CopyBahaTo(pristine, folder);
        var copied = Path.Combine(folder, shared.BaselineFwDataName);
        var file = Path.Combine(folder, Path.GetFileName(baseline.FwDataPath));
        if (copied != file) File.Move(copied, file, true);
        return file;
    }

    private static bool HasStem(FormsQueryResponse response, string form) =>
        response.Sides!.Rows.Any(row => (row.At ?? row.Vs)!.Form is { Kind: "lexeme" } stem && stem.Form == form);

    [Fact]
    public void AFileStateReadsTheFilesFormsWithoutAProject()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var file = DifferentFile(fixture);
        var baseline = Run(fixture, Forms("baseline"));
        Assert.False(HasStem(baseline, "baha"));
        var withProject = Run(fixture, Forms("file:" + file));
        Assert.True(HasStem(withProject, "baha"));
        // No project at all: the file is read in place, with no store to open.
        var outcome = FormsQueryCommand.RunBuilt(new FormsQueryRequest("", "test", Forms("file:" + file)), TestActors.Person, null, null, new NewParse(),
            Path.Combine(_root, "parse-cache-" + Guid.NewGuid().ToString("N")));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(HasStem(outcome.Value!, "baha"));
        Assert.Equal("file:" + file, outcome.Value!.Sides!.States[0].Source);
    }

    [Fact]
    public void TwoFileStatesCompareWithoutAProjectAndAMixedPairStillNeedsOne()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var file = DifferentFile(fixture);
        var baseline = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        var cache = Path.Combine(_root, "parse-cache-" + Guid.NewGuid().ToString("N"));
        var both = FormsQueryCommand.RunBuilt(new FormsQueryRequest("", "test", Forms("file:" + file, "file:" + baseline.FwDataPath)), TestActors.Person, null, null, new NewParse(), cache);
        Assert.True(both.Succeeded, both.Refusal?.Message);
        var mixed = FormsQueryCommand.RunBuilt(new FormsQueryRequest("", "test", Forms("file:" + file, "baseline")), TestActors.Person, null, null, new NewParse(), cache);
        Assert.False(mixed.Succeeded);
    }

    [Fact]
    public void SortingAndFilteringReadAtUnprefixedAndVsWithThePrefix()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var proposal = fixture.SaveProposal();
        RecordTrialRoot(fixture, proposal);
        InstallTrial(fixture, proposal.Json, proposal.Id.Value, out var scratch);
        try
        {
            var three = Only("kaon,kaonan,baha");
            var descending = Run(fixture, Forms(proposal.Id.Value, "baseline", "form:desc", three));
            Assert.Equal(["kaonan", "kaon", "baha"], descending.Sides!.Rows.Select(row => (row.At ?? row.Vs)!.Form.Form));
            var vsOrder = Run(fixture, Forms(proposal.Id.Value, "baseline", "vs.form:desc", three));
            Assert.Equal(["kaonan", "kaon"], vsOrder.Sides!.Rows.Where(row => row.Vs is not null).Select(row => row.Vs!.Form.Form));
            var parsedOnAt = Run(fixture, Forms(proposal.Id.Value, "baseline", "form", three, new QueryCondition("parse.state", "is", "parsed")));
            Assert.Equal(["baha", "kaonan"], parsedOnAt.Sides!.Rows.Select(row => row.At!.Form.Form));
            var absentOnVs = Run(fixture, Forms(proposal.Id.Value, "baseline", "form", three, new QueryCondition("vs.parse.state", "is", QuerySideNames.Absent)));
            Assert.Equal("kaon", Assert.Single(absentOnVs.Sides!.Rows).Vs!.Form.Form);
            var alternatesOnVs = Run(fixture, Forms(proposal.Id.Value, "baseline", "form", three, new QueryCondition("vs.kind", "is", "alternate")));
            Assert.Equal("kaonan", Assert.Single(alternatesOnVs.Sides!.Rows).Vs!.Form.Form);
            var bySignature = Run(fixture, Forms(proposal.Id.Value, "baseline", "form", three, new QueryCondition("readings", ">", "0")));
            Assert.Equal(["baha", "kaonan"], bySignature.Sides!.Rows.Select(row => row.At!.Form.Form));
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    [Fact]
    public void AGroupedSingleSideRunKeepsTheGroupsAndNoPairedRows()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var response = Run(fixture, new QueryRecord(QuerySources.Forms, [], ["kind"], At: "baseline"));
        Assert.Empty(response.Sides!.Rows);
        Assert.Equal(["alternate", "lexeme"], response.Result.Groups.Select(group => group.Key[0]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RefusalsUseTheirRegisteredCodes()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal().Id.Value;
        string Code(QueryRecord query) =>
            FormsQueryCommand.Run(new FormsQueryRequest(fixture.Project.FullFwDataPath, "test", query), TestActors.Person).Refusal!.Code;
        Assert.Equal(RefusalCodes.QueryStateUnavailable, Code(Forms("baseline")));
        Assert.Equal(RefusalCodes.QueryStateUnavailable, Code(Forms("sha256:abc")));
        Assert.Equal(RefusalCodes.QueryInvalid, Code(Forms(null, "baseline")));
        Assert.Equal(RefusalCodes.QueryStateInvalid, Code(Forms(proposal, "draft:x")));
        Assert.Equal(RefusalCodes.QueryInvalid, Code(Forms(proposal, null, "baseline.form")));
        Assert.Equal(RefusalCodes.QueryInvalid, Code(Forms(proposal, null, "vs.form")));
        Assert.Equal(RefusalCodes.QueryInvalid, Code(new QueryRecord(QuerySources.Stems, [], [], At: proposal)));
        Assert.Equal(RefusalCodes.QueryInvalid, Code(Forms(proposal, null, null, new QueryCondition("vs.kind", "is", "lexeme"))));
    }

    [Fact]
    public void AVariantOfTwoEntriesGivesTwoRowsWithDistinctIds()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture, withBaha: true);
        var baseline = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        GroupCorpusFixture.AddTwoComponentVariant(baseline.FwDataPath);
        var result = Run(fixture, Forms(QuerySideNames.Baseline, null, null, new QueryCondition("form", "in", "kaonvar")));
        var rows = result.Sides!.Rows;
        Assert.Equal(["baha", "kaon"], rows.Select(row => row.At!.Form.Base).Order(StringComparer.Ordinal));
        Assert.Equal(2, rows.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.All(rows, row => Assert.Equal(row.Id, row.At!.Form.Id));
        Assert.Equal(2, result.Result.Rows.Count);
    }

    // The Guide section on spelling variants lists accepted variants with this query.
    [Fact]
    public void VariantEntriesGroupByTheirFieldWorksVariantType()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var baseline = new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!;
        GroupCorpusFixture.AddTypedVariants(baseline.FwDataPath,
        [
            ("kaonn", [LexEntryTypeTags.kguidLexTypSpellingVar]), ("kaoon", [LexEntryTypeTags.kguidLexTypSpellingVar]),
            ("kaonx", [LexEntryTypeTags.kguidLexTypDialectalVar]),
            ("kaonz", [LexEntryTypeTags.kguidLexTypSpellingVar, LexEntryTypeTags.kguidLexTypDialectalVar]),
            ("kaony", []),
        ]);
        Assert.True(QueryRunLine.TryParse("motif query forms --at baseline --where kind=variant --group variant-type --examples 10",
            out var record, out var refusal), refusal?.Message);

        var result = Run(fixture, record!);

        var groups = result.Result.Groups.ToDictionary(group => group.Key[0], group => group.Count);
        Assert.Equal(3, groups["Spelling Variant"]);
        Assert.Equal(2, groups["Dialectal Variant"]);
        Assert.Equal(1, groups["untyped"]);
        Assert.Equal(3, groups.Count);
        var spelling = result.Result.Groups.Single(group => group.Key[0] == "Spelling Variant");
        Assert.Equal(new[] { "kaonn", "kaonz", "kaoon" }.Order(StringComparer.Ordinal), spelling.Examples.Select(example => example.Form).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheStatesStayInTheirClosedSetsAndTheShapeIsVersioned()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        InstallBaseline(fixture);
        var proposal = fixture.SaveProposal();
        RecordTrialRoot(fixture, proposal);
        InstallTrial(fixture, proposal.Json, proposal.Id.Value, out var scratch);
        try
        {
            var both = Run(fixture, Forms(proposal.Id.Value, "baseline"));
            Assert.Equal(4, QuerySidesResult.CurrentVersion);
            Assert.Equal(QuerySidesResult.CurrentVersion, both.Sides!.Version);
            Assert.All(both.Sides.States, state =>
            {
                Assert.Contains(state.Status, QuerySideNames.Statuses);
                Assert.Contains(state.Label, QuerySideNames.Labels);
            });
            Assert.Equal(QuerySideNames.LabelTrialCopy, both.Sides.States[0].Label);
            string[] states = [.. ReadingStates.All, QuerySideNames.Absent];
            Assert.All(both.Sides.Rows.Where(row => row.At is not null), row => Assert.Contains(row.At!.Parse.State, states));
        }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    private static void AssertShape(FormsQueryResponse response)
    {
        using var document = JsonDocument.Parse(ProjectionJson.Serialize(response));
        var sides = document.RootElement.GetProperty("sides");
        var lines = new List<string>();
        Outline(sides.GetProperty("version"), "/sides/version", lines);
        Outline(sides.GetProperty("mode"), "/sides/mode", lines);
        foreach (var state in sides.GetProperty("states").EnumerateArray()) Outline(state, "/sides/states[" + state.GetProperty("side").GetString() + "]", lines);
        var rows = sides.GetProperty("rows").EnumerateArray().ToList();
        foreach (var form in new[] { "kaonan", "baha" })
            Outline(rows.Single(row => row.EnumerateObject().Where(p => p.Name != "id").Any(p => p.Value.GetProperty("form").GetProperty("form").GetString() == form)),
                "/sides/rows[" + form + "]", lines);
        var path = Path.Combine(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..")), "tests",
            "SIL.Motif.Tests.Commands", "Golden", "query-sides.shape.txt");
        var actual = string.Join('\n', lines);
        if (Environment.GetEnvironmentVariable("MOTIF_UPDATE_GOLDEN") == "1") File.WriteAllText(path, actual);
        Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal), actual);
        Assert.Equal(new[] { "bundleId", "grammarHash", "isStale", "notMeasured", "result", "schemaVersion", "sides", "trialId", "unresolvedVariants" },
            document.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    private static void Outline(JsonElement element, string path, List<string> lines)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject()) Outline(property.Value, path + "/" + property.Name, lines);
        else if (element.ValueKind == JsonValueKind.Array)
        {
            lines.Add(path + " array");
            foreach (var item in element.EnumerateArray().Take(1)) Outline(item, path + "[]", lines);
        }
        else lines.Add(path + " " + element.ValueKind);
    }

    public void Dispose()
    {
        SharedFormsQueryFixture.QuiesceAllDatabases(_root);
        SharedFormsQueryFixture.TryDeleteDirectory(_root);
    }
}
