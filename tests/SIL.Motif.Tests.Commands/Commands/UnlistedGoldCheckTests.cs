using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Early warnings in <c>check</c> for unlisted gold and approved words.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class UnlistedGoldCheckTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        foreach (var cache in _tempCaches)
            cache.Dispose();
        foreach (var folder in _folders)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void DraftThatBreaksUnlistedGoldWordWarnsWithCauseAndLeavesVerdictGreen()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, ["goldword", "othergold"]);
        ComposeNewEntryDraft(project, "break-gold", "tempstem", ws, analWs, cat);

        var screenCalls = 0;
        var parsedBefore = new List<string>();
        var parsedAfter = new List<string>();
        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
        {
            screenCalls++;
            return new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, w == "goldword" ? "maybe" : "no", w == "goldword" ? ["op1"] : [], null))],
                [], null, "fake-screen", 0.01);
        }));

        var invoker = MakeBatchInvoker(
            project,
            word => word == "goldword" ? [readings["r1"], readings["r2"]] : [readings["plain"]],
            word => word == "goldword" ? [readings["r2"]] : [readings["plain"]],
            parsedBefore, parsedAfter,
            out var batchPaths);

        var outcome = CheckCommand.Run(new CheckRequest(project, "break-gold", ["listed"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.Equal(1, screenCalls);
        Assert.Contains("goldword", parsedBefore);
        Assert.Contains("goldword", parsedAfter);
        Assert.DoesNotContain("othergold", parsedBefore);
        Assert.DoesNotContain("othergold", parsedAfter);
        // Without a Baseline, the before-batch reads the private snapshot, not the live file.
        Assert.DoesNotContain(batchPaths, p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(project), StringComparison.Ordinal));
        Assert.Equal(TrialGateState.Green, check.Verdict);
        Assert.Null(check.Hold);

        var unlisted = check.UnlistedGold;
        Assert.NotNull(unlisted);
        Assert.Equal(2, unlisted.TotalUnlisted);
        Assert.Equal(1, unlisted.Checked);
        Assert.Equal(0, unlisted.Skipped);
        Assert.Equal(UnlistedGoldCheck.SelectionAffectedSet, unlisted.Selection);
        var loss = Assert.Single(unlisted.Losses);
        Assert.Equal("goldword", loss.Word);
        Assert.Equal(UnlistedGoldCheck.KindLostReading, loss.Kind);
        Assert.Single(loss.LostReadings);
        Assert.Single(loss.RemainingReadings);
        Assert.NotEmpty(unlisted.Causes);
        Assert.Contains("1 unlisted gold/approved word lost a reading", check.Summary, StringComparison.Ordinal);
        Assert.Contains(check.Page!.Decisions, d => d.Ask.Contains("unlisted gold/approved", StringComparison.Ordinal));
    }

    [Fact]
    public void DraftThatStopsUnlistedGoldWordParsingReportsStoppedParsing()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, ["goldstop"]);
        ComposeNewEntryDraft(project, "stop-gold", "tempstem", ws, analWs, cat);

        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
            new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, "maybe", ["op1"], null))],
                [], null, "fake-screen", 0.01)));

        var invoker = MakeBatchInvoker(
            project,
            word => word == "goldstop" ? [readings["r1"]] : [readings["plain"]],
            word => word == "goldstop" ? [] : [readings["plain"]]);

        var outcome = CheckCommand.Run(new CheckRequest(project, "stop-gold", ["listed"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.Equal(TrialGateState.Green, check.Verdict);
        var loss = Assert.Single(check.UnlistedGold!.Losses);
        Assert.Equal("goldstop", loss.Word);
        Assert.Equal(UnlistedGoldCheck.KindStoppedParsing, loss.Kind);
        Assert.Single(loss.LostReadings);
        Assert.Empty(loss.RemainingReadings);
    }

    [Fact]
    public void UnlistedApprovedWordNotInAnyGoldSetReportsLostApproved()
    {
        var approvedWord = "approvedonly";
        var (project, readings, ws, analWs, cat) = SetupProject(approvedWord: approvedWord);
        ComposeNewEntryDraft(project, "break-approved", "tempstem", ws, analWs, cat);

        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
            new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, "maybe", ["op1"], null))],
                [], null, "fake-screen", 0.01)));

        var invoker = MakeBatchInvoker(
            project,
            word => word == approvedWord ? [readings["approved1"], readings["approved2"]] : [readings["plain"]],
            word => word == approvedWord ? [readings["approved2"]] : [readings["plain"]]);

        var outcome = CheckCommand.Run(new CheckRequest(project, "break-approved", ["listed"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.Equal(TrialGateState.Green, check.Verdict);
        var loss = Assert.Single(check.UnlistedGold!.Losses);
        Assert.Equal(approvedWord, loss.Word);
        Assert.Equal(UnlistedGoldCheck.KindLostApproved, loss.Kind);
        Assert.Single(loss.LostReadings);
        Assert.Single(loss.RemainingReadings);
    }

    [Fact]
    public void UnaffectedGoldWordIsNotParsedOrFlagged()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, ["goldsafe"]);
        ComposeNewEntryDraft(project, "unrelated", "otherstem", ws, analWs, cat);

        var parsedBefore = new List<string>();
        var parsedAfter = new List<string>();
        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
            new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, "no", [], null))],
                [], null, "fake-screen", 0.01)));

        var invoker = MakeBatchInvoker(
            project,
            word => [readings["plain"]],
            word => word == "goldsafe" ? [] : [readings["plain"]], // Even if goldsafe would fail, it must not be parsed.
            parsedBefore, parsedAfter);

        var outcome = CheckCommand.Run(new CheckRequest(project, "unrelated", ["listed"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.DoesNotContain("goldsafe", parsedBefore);
        Assert.DoesNotContain("goldsafe", parsedAfter);
        Assert.NotNull(check.UnlistedGold);
        Assert.Equal(1, check.UnlistedGold.TotalUnlisted);
        Assert.Equal(0, check.UnlistedGold.Checked);
        Assert.Equal(0, check.UnlistedGold.Skipped);
        Assert.Equal(UnlistedGoldCheck.SelectionAffectedSet, check.UnlistedGold.Selection);
        Assert.Empty(check.UnlistedGold.Losses);
        Assert.Equal(TrialGateState.Green, check.Verdict);
    }

    [Fact]
    public void ParseNeutralDraftSkipsScreenAndOmitsUnlistedGold()
    {
        var (project, readings, ws, _, _) = SetupProject();
        WriteGoldManifest(project, ws, ["goldword"]);
        Assert.True(ProposalCommands.New(new(project, Version, "empty-draft", "Nothing"), TestActors.Person).Succeeded);

        var screenCalls = 0;
        var parsedBefore = new List<string>();
        var parsedAfter = new List<string>();
        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(_ =>
        {
            screenCalls++;
            throw new InvalidOperationException("Screen must not run for a parse-neutral Draft.");
        }));

        var invoker = MakeBatchInvoker(
            project,
            _ => [readings["plain"]],
            _ => [readings["plain"]],
            parsedBefore, parsedAfter);

        var outcome = CheckCommand.Run(new CheckRequest(project, "empty-draft", ["listed"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(0, screenCalls);
        Assert.DoesNotContain("goldword", parsedBefore);
        Assert.DoesNotContain("goldword", parsedAfter);
        Assert.Null(outcome.Value!.UnlistedGold);
    }

    [Fact]
    public void ListedGoldWordIsNotDuplicatedInUnlistedGold()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, ["goldlisted"]);
        ComposeNewEntryDraft(project, "listed-gold", "tempstem", ws, analWs, cat);

        var screenCalls = 0;
        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(_ =>
        {
            screenCalls++;
            throw new InvalidOperationException("Screen must not run when there are no unlisted gold words.");
        }));

        var invoker = MakeBatchInvoker(
            project,
            _ => [readings["r1"], readings["r2"]],
            _ => [readings["r2"]]);

        var outcome = CheckCommand.Run(new CheckRequest(project, "listed-gold", ["goldlisted"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.Equal(0, screenCalls);
        Assert.Null(check.UnlistedGold);
        Assert.Contains("1 gold word(s) lost a reading", check.Hold ?? "", StringComparison.Ordinal);
        Assert.Equal(TrialGateState.Unmeasured, check.Verdict);
    }

    [Fact]
    public void UnboundedAffectedSetSkipsAboveCapAndChecksWithinCap()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        var manyWords = Enumerable.Range(1, UnlistedGoldCheck.MaxUnboundedWords + 5)
            .Select(i => $"gold{i:D3}")
            .ToArray();
        WriteGoldManifest(project, ws, manyWords);
        ComposeNewEntryDraft(project, "unbounded-many", "tempstem", ws, analWs, cat);

        var parsedBefore = new List<string>();
        var parsedAfter = new List<string>();
        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(_ =>
            new MarkedScreenRun([], [], AffectedFallbacks.ScreenUnavailable, "fake-screen", 0.01)));

        var invoker = MakeBatchInvoker(
            project,
            _ => [readings["plain"]],
            _ => [readings["plain"]],
            parsedBefore, parsedAfter);

        var manyOutcome = CheckCommand.Run(new CheckRequest(project, "unbounded-many", ["listed"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(manyOutcome.Succeeded, manyOutcome.Refusal?.Message);
        var manyCheck = manyOutcome.Value!;
        Assert.Equal(["listed"], parsedBefore);
        Assert.Equal(["listed"], parsedAfter);
        Assert.NotNull(manyCheck.UnlistedGold);
        Assert.Equal(UnlistedGoldCheck.SelectionSkippedUnbounded, manyCheck.UnlistedGold.Selection);
        Assert.Equal(0, manyCheck.UnlistedGold.Checked);
        Assert.Equal(manyWords.Length, manyCheck.UnlistedGold.Skipped);
        Assert.Contains("exceed", manyCheck.UnlistedGold.Note ?? "", StringComparison.Ordinal);

        // Within the fallback cap, check parses them all.
        var (smallProject, smallReadings, smallWs, smallAnalWs, smallCat) = SetupProject();
        WriteGoldManifest(smallProject, smallWs, ["g1", "g2"]);
        ComposeNewEntryDraft(smallProject, "unbounded-small", "tempstem", smallWs, smallAnalWs, smallCat);
        var smallBefore = new List<string>();
        var smallAfter = new List<string>();
        var smallInvoker = MakeBatchInvoker(
            smallProject,
            w => w == "g1" ? [smallReadings["r1"], smallReadings["r2"]] : [smallReadings["plain"]],
            w => w == "g1" ? [smallReadings["r2"]] : [smallReadings["plain"]],
            smallBefore, smallAfter);

        var smallOutcome = CheckCommand.Run(new CheckRequest(smallProject, "unbounded-small", ["listed"]), "pangloss",
            CancellationToken.None, smallInvoker);

        Assert.True(smallOutcome.Succeeded, smallOutcome.Refusal?.Message);
        var smallCheck = smallOutcome.Value!;
        Assert.Equal(UnlistedGoldCheck.SelectionAllBounded, smallCheck.UnlistedGold!.Selection);
        Assert.Equal(2, smallCheck.UnlistedGold.Checked);
        Assert.Equal(0, smallCheck.UnlistedGold.Skipped);
        Assert.Single(smallCheck.UnlistedGold.Losses);
        Assert.Equal("g1", smallCheck.UnlistedGold.Losses[0].Word);
    }

    [Fact]
    public void UnlistedGoldReusesCheckBeforeCacheOnRepeatRun()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, ["goldcached"]);
        ComposeNewEntryDraft(project, "cached-gold", "tempstem", ws, analWs, cat);
        var cacheDir = Path.Combine(Path.GetDirectoryName(project)!, "check-before-cache");
        _folders.Add(cacheDir);
        using var rootHook = CheckBeforeCache.TestRoot.Set(cacheDir);
        using var digestHook = CheckBeforeCache.TestGrammarDigest.Set(_ => "sha256:gold-cache-grammar");
        using var identityHook = CheckBeforeCache.TestParserIdentity.Set((_, _) => ("sha256:parser-gold", "0.50.0"));
        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
            new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, "maybe", ["op1"], null))],
                [], null, "fake-screen", 0.01)));

        var firstBefore = new List<string>();
        var firstAfter = new List<string>();
        var first = CheckCommand.Run(new CheckRequest(project, "cached-gold", ["listed"]), "pangloss",
            CancellationToken.None, MakeBatchInvoker(project,
                w => w == "goldcached" ? [readings["r1"], readings["r2"]] : [readings["plain"]],
                w => w == "goldcached" ? [readings["r2"]] : [readings["plain"]],
                firstBefore, firstAfter));
        Assert.True(first.Succeeded, first.Refusal?.Message);
        Assert.Contains("goldcached", firstBefore);
        Assert.Equal(2, first.Value!.WordsParsedBefore);
        Assert.Equal(0, first.Value.WordsReusedBefore);

        var secondBatches = new List<IReadOnlyList<string>>();
        var second = CheckCommand.Run(new CheckRequest(project, "cached-gold", ["listed"]), "pangloss",
            CancellationToken.None, new FakeInvoker
            {
                Respond = request =>
                {
                    if (request is PanGlossRequest.GrammarHealth)
                        return new PanGlossOutcome.Completed(CheckDroppedGrammarTests.Report([]), string.Empty, TimeSpan.Zero);
                    var batch = Assert.IsType<PanGlossRequest.Batch>(request);
                    secondBatches.Add([.. batch.Words]);
                    Directory.CreateDirectory(batch.WorkDirectory!);
                    File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "out.tsv"),
                        batch.Words.Select((w, i) => $"{i}\t{w}\t1\tok\t-\t5"));
                    File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "analyses.jsonl"),
                        batch.Words.Select((w, i) => JsonSerializer.Serialize(
                            new ParseWordEvidence(ParseMorphEvidence.Schema, i, w, 1, false, false, false,
                                [.. (w == "goldcached" ? new[] { readings["r2"] } : [readings["plain"]]).Select(m => new ParseAnalysis(m))], [])
                            { SchemaVersion = ParseMorphEvidence.SchemaVersion },
                            ParseMorphEvidence.JsonOptions)));
                    return new PanGlossOutcome.Completed(string.Empty, string.Empty, TimeSpan.Zero);
                },
            });
        Assert.True(second.Succeeded, second.Refusal?.Message);
        // Only the after-side batch runs because both "listed" and "goldcached" came from CheckBeforeCache.
        var afterBatch = Assert.Single(secondBatches);
        Assert.Contains("listed", afterBatch);
        Assert.Contains("goldcached", afterBatch);
        Assert.Equal(0, second.Value!.WordsParsedBefore);
        Assert.Equal(2, second.Value.WordsReusedBefore);
        Assert.Single(second.Value.UnlistedGold!.Losses);
    }

    [Fact]
    public void UnlistedGoldWithBaselineUsesBaselineAndDoesNotFailOnLock()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        var baselineRoot = Directory.CreateTempSubdirectory("motif-gold-baseline-").FullName;
        _folders.Add(baselineRoot);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project), baselineRoot).Succeeded);
        WriteGoldManifest(project, ws, ["goldbase"]);
        ComposeNewEntryDraft(project, "base-gold", "tempstem", ws, analWs, cat);

        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
            new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, "maybe", ["op1"], null))],
                [], null, "fake-screen", 0.01)));

        var before = new List<string>();
        var after = new List<string>();
        var outcome = CheckCommand.Run(new CheckRequest(project, "base-gold", ["listed"]), "pangloss",
            CancellationToken.None, MakeBatchInvoker(project,
                w => w == "goldbase" ? [readings["r1"], readings["r2"]] : [readings["plain"]],
                w => w == "goldbase" ? [readings["r2"]] : [readings["plain"]],
                before, after));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal("baseline", outcome.Value!.ComparedWith);
        Assert.Contains("goldbase", before);
        Assert.Single(outcome.Value.UnlistedGold!.Losses);
        Assert.Equal("goldbase", outcome.Value.UnlistedGold.Losses[0].Word);
    }

    [Fact]
    public void InertDraftWithGrammarChangingPrerequisiteStillChecksUnlistedGold()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, ["goldprereq"]);
        ComposeNewEntryDraft(project, "prereq-draft", "tempstem", ws, analWs, cat);
        DraftRationale.Author(project, "prereq-draft", "Temp stem", "Tests prerequisite check.");
        var finalized = ProposalCommands.Finalize(new(project, Version, "prereq-draft"), TestActors.Person);
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var prereqId = finalized.Value!.ProposalId;

        Assert.True(ProposalCommands.New(
            new(project, Version, "empty-with-prereq", "Empty wrapper"), TestActors.Person).Succeeded);
        using (var database = ProjectMotifDatabase.Open(project))
        {
            var repository = new SIL.Motif.Worker.Store.ProposalRepository(database);
            var draft = ProposalCommands.DeserializeDraft(repository.GetDraft("empty-with-prereq").ProposalJson!);
            draft.Requires = [prereqId];
            repository.SaveDraft("empty-with-prereq", ProposalCommands.SerializeDraft(draft));
        }

        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
            new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, "maybe", ["op1"], null))],
                [], null, "fake-screen", 0.01)));

        var outcome = CheckCommand.Run(new CheckRequest(project, "empty-with-prereq", ["listed"]), "pangloss",
            CancellationToken.None, MakeBatchInvoker(project,
                w => w == "goldprereq" ? [readings["r1"], readings["r2"]] : [readings["plain"]],
                w => w == "goldprereq" ? [readings["r2"]] : [readings["plain"]]));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var unlisted = outcome.Value!.UnlistedGold;
        Assert.NotNull(unlisted);
        Assert.Single(unlisted.Losses);
        Assert.Equal("goldprereq", unlisted.Losses[0].Word);
    }

    [Fact]
    public void MixedListedAndUnlistedGoldWordsReportEachOnce()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, ["goldlisted", "goldunlisted"]);
        ComposeNewEntryDraft(project, "mixed-gold", "tempstem", ws, analWs, cat);

        var screened = new List<string>();
        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
        {
            screened.AddRange(input.Words);
            return new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, "maybe", ["op1"], null))],
                [], null, "fake-screen", 0.01);
        }));

        var outcome = CheckCommand.Run(new CheckRequest(project, "mixed-gold", ["goldlisted"]), "pangloss",
            CancellationToken.None, MakeBatchInvoker(project,
                _ => [readings["r1"], readings["r2"]],
                _ => [readings["r2"]]));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.DoesNotContain("goldlisted", screened);
        Assert.Contains("goldunlisted", screened);
        Assert.Contains("1 gold word(s) lost a reading", check.Hold ?? "", StringComparison.Ordinal);
        Assert.Equal(TrialGateState.Unmeasured, check.Verdict);
        var loss = Assert.Single(check.UnlistedGold!.Losses);
        Assert.Equal("goldunlisted", loss.Word);
        Assert.Equal(1, check.UnlistedGold.TotalUnlisted);
    }

    [Fact]
    public void SkippedLimitWhenThousandWordsListedChecksNoUnlistedGold()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, ["goldextra"]);
        ComposeNewEntryDraft(project, "full-limit", "tempstem", ws, analWs, cat);
        var listedWords = Enumerable.Range(0, CheckCommand.MaxWords).Select(i => $"w{i:D4}").ToArray();

        var screenCalls = 0;
        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(_ =>
        {
            screenCalls++;
            throw new InvalidOperationException("Screen must not run when room <= 0.");
        }));

        var outcome = CheckCommand.Run(new CheckRequest(project, "full-limit", listedWords), "pangloss",
            CancellationToken.None, MakeBatchInvoker(project,
                _ => [readings["plain"]],
                _ => [readings["plain"]]));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(0, screenCalls);
        var unlisted = outcome.Value!.UnlistedGold;
        Assert.NotNull(unlisted);
        Assert.Equal(UnlistedGoldCheck.SelectionSkippedLimit, unlisted.Selection);
        Assert.Equal(0, unlisted.Checked);
        Assert.Equal(1, unlisted.Skipped);
    }

    [Fact]
    public void DirectWordsSelectionDoesNotRunScreenAndCapToRoomContinuesPastTwoFormWord()
    {
        var (project, _, _, _, _) = SetupProject();
        var casing = SIL.Motif.Host.Parser.LowercasePass.ForTag("en");
        var allOps = Array.Empty<Contract.Model.OperationEnvelope>();
        var cache = LoadTempCache(project);
        var impact = SIL.Motif.Runner.Operations.ParseImpactRegistry.ClassifyBatch(allOps, cache);
        var selection = UnlistedGoldCheck.Select(
            unlistedGoldWords: ["Alpha", "beta"],
            grammarUnchanged: false,
            preApplyImpact: impact,
            hasPrerequisites: false,
            allOperations: allOps,
            beforeFwDataPath: project,
            baselineLockPath: null,
            afterCache: cache,
            afterFwDataPath: project,
            project: new ProjectLocator(project, Path.GetFileNameWithoutExtension(project)),
            invoker: new FakeInvoker(),
            parserPath: "pangloss",
            casing: casing,
            listedForms: new HashSet<string>(StringComparer.Ordinal),
            room: 1,
            CancellationToken.None);

        Assert.NotNull(selection);
        Assert.Equal(UnlistedGoldCheck.SelectionDirectWords, selection.Kind);
        Assert.Empty(selection.Words);
        Assert.Equal(0, selection.Skipped);

        // With room == 1, capitalized "Alpha" needs 2 forms and is skipped while 1-form "beta" still fits.
        var (chosen, skipped) = UnlistedGoldCheck.CapToRoom(
            ["Alpha", "beta"], casing, new HashSet<string>(StringComparer.Ordinal), room: 1);
        Assert.Equal(["beta"], chosen);
        Assert.Equal(1, skipped);
    }

    [Fact]
    public void LowercaseFallbackAndWhitespaceTrimmedGoldWordAreCheckedWhenScreenFlagsLowercase()
    {
        var (project, readings, ws, analWs, cat) = SetupProject();
        WriteGoldManifest(project, ws, [" Goldcap "]);
        ComposeNewEntryDraft(project, "cap-gold", "tempstem", ws, analWs, cat);

        using var screenHook = AffectedSubject.Source.Set(() => new FakeScreenSource(input =>
            new MarkedScreenRun(
                [.. input.Words.Select(w => new MarkedWord(w, w == "goldcap" ? "maybe" : "no", w == "goldcap" ? ["op1"] : [], null))],
                [], null, "fake-screen", 0.01)));

        var outcome = CheckCommand.Run(new CheckRequest(project, "cap-gold", ["listed"]), "pangloss",
            CancellationToken.None, MakeBatchInvoker(project,
                w => w.Trim() == "goldcap" ? [readings["r1"], readings["r2"]] : w.Trim() == "Goldcap" ? [] : [readings["plain"]],
                w => w.Trim() == "goldcap" ? [readings["r2"]] : w.Trim() == "Goldcap" ? [] : [readings["plain"]],
                invalidShape: w => w.Trim() == "Goldcap"));

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var unlisted = outcome.Value!.UnlistedGold;
        Assert.NotNull(unlisted);
        Assert.Equal(1, unlisted.Checked);
        Assert.Single(unlisted.Losses);
    }

    private LcmCache LoadTempCache(string projectPath)
    {
        var cache = new FwDataProjectLoader().LoadScratchCopy(projectPath);
        _tempCaches.Add(cache);
        return cache;
    }

    private readonly List<LcmCache> _tempCaches = [];

    private (string ProjectPath, Dictionary<string, ParseMorph[]> Readings, string WsTag, string AnalWsTag, string CategoryId) SetupProject(
        string? approvedWord = null)
    {
        var readings = new Dictionary<string, ParseMorph[]>(StringComparer.Ordinal);
        string path;
        string wsTag;
        string analWsTag;
        string categoryId;
        using (var cache = pristine.NewScratch())
        {
            wsTag = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            analWsTag = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            var entries = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
            var first = entries.GetObject(pristine.Seed.FirstEntryId);
            var second = entries.GetObject(pristine.Seed.SecondEntryId);
            categoryId = CanonicalId.FromGuid(first.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>().First().PartOfSpeechRA.Guid).Value;
            static ParseMorph MorphOf(ILexEntry entry) => new(
                entry.LexemeFormOA.Guid.ToString("D"),
                entry.MorphoSyntaxAnalysesOC.First().Guid.ToString("D"),
                null,
                null);
            readings["r1"] = [MorphOf(first)];
            readings["r2"] = [MorphOf(second)];
            readings["plain"] = [MorphOf(second)];
            readings["approved1"] = [MorphOf(first)];
            readings["approved2"] = [MorphOf(second)];

            if (approvedWord is not null)
            {
                SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString(approvedWord, cache.DefaultVernWs));
                    var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                    wordform.AnalysesOC.Add(analysis);
                    foreach (var morph in readings["approved1"])
                    {
                        var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                        analysis.MorphBundlesOS.Add(bundle);
                        bundle.MorphRA = cache.ServiceLocator.GetInstance<IMoFormRepository>().GetObject(Guid.Parse(morph.Form!));
                        bundle.MsaRA = cache.ServiceLocator.GetInstance<IMoMorphSynAnalysisRepository>()
                            .GetObject(Guid.Parse(morph.Msa!));
                    }
                    cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
                });
            }
            new FwDataProjectLoader().Save(cache);
            path = cache.ProjectId.Path;
            _folders.Add(Path.GetDirectoryName(path)!);
        }
        return (path, readings, wsTag, analWsTag, categoryId);
    }

    private static void WriteGoldManifest(string projectPath, string wsTag, IReadOnlyList<string> words)
    {
        var dir = Path.GetDirectoryName(projectPath)!;
        var located = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        File.WriteAllText(ProjectConfigurationReader.PathFor(located),
            "[gate]\nword-sets = [\"gold\"]\n" +
            "[[review-word-set]]\nid = \"gold\"\nname = \"Gold\"\nrole = \"regression\"\nmanifest = \"gold.jsonl\"\n");
        var lines = new List<string> { "{\"schema\":\"motif.review-word-set\",\"schemaVersion\":1}" };
        for (var i = 0; i < words.Count; i++)
            lines.Add($"{{\"caseId\":\"g-{i}\",\"word\":\"{words[i]}\",\"writingSystemId\":\"{wsTag}\",\"source\":{{\"citation\":\"s\"}},\"expectationRefs\":[]}}");
        File.WriteAllLines(Path.Combine(dir, "gold.jsonl"), lines);
    }

    private static void ComposeNewEntryDraft(
        string projectPath, string draftName, string form, string formWs, string analysisWs, string categoryId)
    {
        Assert.True(ProposalCommands.New(new(projectPath, Version, draftName, "test"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(new(projectPath, Version, draftName,
            "compose-author-lexical-entry",
            JsonSerializer.Serialize(new
            {
                form,
                formWs,
                morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                gloss = "temp",
                analysisWs,
                msa = new { kind = "stem", category = categoryId },
            })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
    }

    private static FakeInvoker MakeBatchInvoker(
        string beforeProjectPath,
        Func<string, ParseMorph[][]> beforeAnalyses,
        Func<string, ParseMorph[][]> afterAnalyses,
        List<string>? parsedBefore = null,
        List<string>? parsedAfter = null,
        Func<string, bool>? invalidShape = null) =>
        MakeBatchInvoker(beforeProjectPath, beforeAnalyses, afterAnalyses, parsedBefore, parsedAfter, out _, invalidShape);

    private static FakeInvoker MakeBatchInvoker(
        string beforeProjectPath,
        Func<string, ParseMorph[][]> beforeAnalyses,
        Func<string, ParseMorph[][]> afterAnalyses,
        List<string>? parsedBefore,
        List<string>? parsedAfter,
        out List<string> batchPaths,
        Func<string, bool>? invalidShape = null)
    {
        var recordedPaths = new List<string>();
        batchPaths = recordedPaths;
        var batches = 0;
        var listedWord = "";
        return new FakeInvoker
        {
            Respond = request =>
            {
                if (request is PanGlossRequest.GrammarHealth)
                    return new PanGlossOutcome.Completed(CheckDroppedGrammarTests.Report([]), string.Empty, TimeSpan.Zero);
                var batch = Assert.IsType<PanGlossRequest.Batch>(request);
                recordedPaths.Add(batch.ProjectFilePath);
                var index = batches++;
                if (index == 0)
                    listedWord = batch.Words.FirstOrDefault() ?? "";
                // Listed before is batch 0; unlisted before omits the listed word; after contains it.
                var isBefore = index == 0 || (listedWord.Length > 0 && !batch.Words.Contains(listedWord, StringComparer.Ordinal));
                (isBefore ? parsedBefore : parsedAfter)?.AddRange(batch.Words);
                var side = isBefore ? beforeAnalyses : afterAnalyses;
                Directory.CreateDirectory(batch.WorkDirectory!);
                File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "out.tsv"),
                    batch.Words.Select((w, i) => $"{i}\t{w}\t1\tok\t-\t5"));
                File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "analyses.jsonl"),
                    batch.Words.Select((w, i) =>
                    {
                        var bad = invalidShape?.Invoke(w) == true;
                        return JsonSerializer.Serialize(
                            new ParseWordEvidence(ParseMorphEvidence.Schema, i, w, 1, false, false, bad,
                                bad ? [] : [.. side(w).Select(morphs => new ParseAnalysis(morphs))], [])
                            { SchemaVersion = ParseMorphEvidence.SchemaVersion },
                            ParseMorphEvidence.JsonOptions);
                    }));
                return new PanGlossOutcome.Completed(string.Empty, string.Empty, TimeSpan.Zero);
            },
        };
    }

    private sealed class FakeScreenSource(Func<MarkedScreenInput, MarkedScreenRun> respond) : IMarkedScreenSource
    {
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
            respond(input);
    }
}
