using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Preferences;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>check</c> names the grammar the parser drops because of the Draft.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class CheckDroppedGrammarTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private const string Code = "grammar.allomorph.unsegmentable";
    private static readonly Guid Old = new("11111111-2222-4333-8444-555555555555");
    private static readonly Guid New = new("66666666-7777-4888-8999-aaaaaaaaaaaa");
    private readonly string _root = MachineScope.Scratch("SIL.Motif.CheckDroppedTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void CheckNamesWhatTheDraftMakesTheParserDropAndStoresNothing()
    {
        using var scene = Scene("dropped", captured: true);
        scene.Report = path => Report(path == scene.BaselinePath ? [Old] : [Old, New]);

        var project = CheckCommandTests.Snapshot(System.IO.Path.GetDirectoryName(scene.Path)!);

        var first = scene.Check();

        var finding = Assert.Single(first.DroppedGrammar!.Introduced);
        Assert.Equal(Code, finding.Code);
        Assert.Equal(CanonicalId.FromGuid(New).Value, Assert.Single(finding.Objects).MotifId);
        Assert.Equal(1, first.DroppedGrammar.PreExisting);
        Assert.Equal(TrialGateState.DroppedGrammar, first.Verdict);
        Assert.Contains("1 dropped grammar finding", first.Summary);
        Assert.Equal(2, scene.HealthRuns.Count);

        Assert.Equal(project, CheckCommandTests.Snapshot(System.IO.Path.GetDirectoryName(scene.Path)!));
    }

    [Fact]
    public void ADraftThatDropsNothingStaysGreen()
    {
        using var scene = Scene("clean", captured: true);
        scene.Report = _ => Report([Old]);

        var check = scene.Check();

        Assert.True(check.DroppedGrammar!.IsClean);
        Assert.Equal(TrialGateState.Green, check.Verdict);
    }

    [Fact]
    public void ACopyThatDropsNothingNeedsNoCheckOfTheBaseline()
    {
        using var scene = Scene("nothing-dropped", captured: true);
        scene.Report = _ => Report([]);

        var check = scene.Check();

        Assert.True(check.DroppedGrammar!.IsClean);
        Assert.DoesNotContain(scene.BaselinePath!, scene.HealthRuns);
        Assert.Single(scene.HealthRuns);
    }

    [Fact]
    public void ADraftThatChangesNothingTheParserReadsRunsNoGrammarCheck()
    {
        using var scene = Scene("unchanged", captured: true);
        Assert.True(ProposalCommands.New(new(scene.Path, Version, "empty", "Nothing"), TestActors.Person).Succeeded);

        var check = scene.Check("empty");

        Assert.False(check.DroppedGrammar!.Checked);
        Assert.True(check.DroppedGrammar.CheckNotNeeded);
        Assert.DoesNotContain("dropped grammar", check.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(scene.HealthRuns);
    }

    [Fact]
    public void AGrammarCheckThatFailsIsSaidAndLeavesTheCheckUnmeasured()
    {
        using var scene = Scene("failing", captured: true);
        scene.Report = _ => null;

        var check = scene.Check();

        Assert.False(check.DroppedGrammar!.Checked);
        Assert.Contains("grammar broke", check.DroppedGrammar.NotCheckedReason);
        Assert.Equal(TrialGateState.Unmeasured, check.Verdict);
        Assert.StartsWith("Dropped grammar not checked", check.Summary);
    }

    [Fact]
    public void WithoutABaselineCheckSaysItCouldNotTellAndRunsNoGrammarCheck()
    {
        using var scene = Scene("unpublished", captured: false);

        var check = scene.Check();

        Assert.False(check.DroppedGrammar!.Checked);
        Assert.Contains("Baseline", check.DroppedGrammar.NotCheckedReason);
        Assert.Empty(scene.HealthRuns);
        Assert.Equal(TrialGateState.Green, check.Verdict);
    }

    [Fact]
    public void AStoredCheckOfTheBaselineIsReadInsteadOfRunAgain()
    {
        using var scene = Scene("stored", captured: true);
        scene.Report = _ => Report([Old]);
        var identity = ProjectJobHandlers.BaselineCheckIdentity(scene.Parser,
            FileDefaultProposalChecksStore.ForInstallation().StoredAnalyses).Identity!;
        var ran = GrammarCheckQuery.Query(new GrammarCheckRequest(scene.Path), scene, CancellationToken.None, identity);
        Assert.True(ran.Succeeded, ran.Refusal?.Message);
        scene.HealthRuns.Clear();

        var check = scene.Check();

        Assert.True(check.DroppedGrammar!.IsClean);
        Assert.DoesNotContain(scene.BaselinePath!, scene.HealthRuns);
        Assert.Single(scene.HealthRuns);
    }

    [Fact]
    public void TheGrammarCheckAPersonRanIsNotReplaced()
    {
        using var scene = Scene("kept", captured: true);
        scene.Report = _ => Report([Old]);
        var ran = GrammarCheckQuery.Query(new GrammarCheckRequest(scene.Path), scene, CancellationToken.None,
            "a-person's-stamp");
        Assert.True(ran.Succeeded, ran.Refusal?.Message);

        scene.Check();

        var stored = ProjectStoreCommand.ReadExisting(scene.Path,
            SIL.Motif.Contract.Commands.CommandOutcome<string>.Success("absent"), (database, _) =>
                SIL.Motif.Contract.Commands.CommandOutcome<string>.Success(new GrammarCheckRepository(database)
                    .GetLatestStored(JsonSerializer.Serialize(scene.Token, SIL.Motif.Contract.MotifJson.CreateOptions()))
                    ?.Provenance.ParserStamp ?? "none"));
        Assert.Equal("a-person's-stamp", stored.Value);
    }

    private Fixture Scene(string draft, bool captured)
    {
        var path = pristine.CopyProjectFile();
        var parser = FakeParser.CopyReportingVersion(System.IO.Path.Combine(_root, draft), "0.59.0");
        Contract.Baselines.BaselineToken? token = null;
        string? baselinePath = null;
        if (captured)
        {
            var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _root);
            Assert.True(capture.Succeeded, capture.Refusal?.Message);
            (token, baselinePath) = ProjectStoreCommand.ReadExisting(path,
                SIL.Motif.Contract.Commands.CommandOutcome<Tuple<Contract.Baselines.BaselineToken, string>>.Refused(null!),
                (database, project) =>
                {
                    var record = new Worker.Baselines.BaselineRepository(database)
                        .GetCurrentPublished(Worker.Projects.ProjectWorkspaceKey.Compute(project))!;
                    return SIL.Motif.Contract.Commands.CommandOutcome<Tuple<Contract.Baselines.BaselineToken, string>>
                        .Success(Tuple.Create(record.Token, record.FwDataPath));
                }).Value!;
        }
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Delete form"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(path, Version, draft,
            CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
        return new Fixture(path, draft, parser, token, baselinePath);
    }

    internal static string Report(Guid[] dropped) => JsonSerializer.Serialize(new
    {
        schema = "pangloss.grammar-health", schemaVersion = 6, fst_checked = false, fst_check_error = (string?)null, locale = "en",
        fieldworks_project = new { name = (string?)null, source = (string?)null },
        summary = Array.Empty<object>(),
        diagnostics = dropped.Select(guid => new
        {
            blocks_fst = false, fst_reason = (string?)null, level = "warning", code = Code, group_name = "Unsegmentable", origin = "import",
            description = "No character definition matches; skipped.", guidance = "Fix the spelling.",
            title = "Unsegmentable", explanation = "Skipped.", help_path = (string?)null, help_body = (string?)null,
            fieldworks_places = Array.Empty<object>(), scope = "object",
            subjects = new[]
            {
                new
                {
                    kind = "MoStemAllomorph", status = "object", field = (string?)null, source_class = (string?)null,
                    title = "form", subtitle = (string?)null, guid = guid.ToString(), internal_id = (string?)null,
                    fieldworks = new { status = "unavailable", reason = "missing_project", guid = guid.ToString() },
                },
            },
        }).ToArray(),
    });

    // Batches run on the fake parser; grammar-health answers from the test.
    private sealed class Fixture : IPanGlossInvoker, IDisposable
    {
        private readonly string _parser;
        private readonly MachinePanGlossQueue _queue = new(["MotifCheckDroppedTest-" + Guid.NewGuid().ToString("N")]);
        private readonly PanGlossInvoker _inner;
        private readonly string _draft;

        public Fixture(string path, string draft, string parser, Contract.Baselines.BaselineToken? token,
            string? baselinePath)
        {
            (Path, _draft, _parser, Token, BaselinePath) = (path, draft, parser, token, baselinePath);
            _inner = new PanGlossInvoker(parser, _queue);
        }

        public string Path { get; }
        public string Parser => _parser;
        public Contract.Baselines.BaselineToken? Token { get; }
        public string? BaselinePath { get; }
        public List<string> HealthRuns { get; } = [];
        public Func<string, string?> Report { get; set; } = _ => null;

        public CheckResponse Check(string? draft = null)
        {
            var outcome = CheckCommand.Run(new CheckRequest(Path, draft ?? _draft, ["sag"]), _parser, CancellationToken.None, this);
            Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
            return outcome.Value!;
        }

        public Task<PanGlossOutcome> RunAsync(PanGlossRequest request, string label,
            CancellationToken cancellationToken, TimeSpan? wallClockCap = null)
        {
            if (request is not PanGlossRequest.GrammarHealth health)
                return _inner.RunAsync(request, label, cancellationToken, wallClockCap);
            HealthRuns.Add(health.GrammarPath);
            return Task.FromResult<PanGlossOutcome>(Report(health.GrammarPath) is { } json
                ? new PanGlossOutcome.Completed(json, string.Empty, TimeSpan.Zero)
                : new PanGlossOutcome.Refused(1, "broken", "", "grammar broke"));
        }

        public void Dispose()
        {
            _inner.Dispose();
            _queue.Dispose();
        }
    }
}
