using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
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

/// <summary>Early warnings in <c>check</c> for unlisted gold and approved words (#2569).</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class UnlistedGoldCheckTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "0.1.0";
    private readonly List<string> _folders = [];

    public void Dispose()
    {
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
            parsedBefore, parsedAfter);

        var outcome = CheckCommand.Run(new CheckRequest(project, "break-gold", ["listed"]), "pangloss",
            CancellationToken.None, invoker);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var check = outcome.Value!;
        Assert.Equal(1, screenCalls);
        Assert.Contains("goldword", parsedBefore);
        Assert.Contains("goldword", parsedAfter);
        Assert.DoesNotContain("othergold", parsedBefore);
        Assert.DoesNotContain("othergold", parsedAfter);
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
        List<string>? parsedAfter = null)
    {
        var fullBefore = Path.GetFullPath(beforeProjectPath);
        var batches = 0;
        return new FakeInvoker
        {
            Respond = request =>
            {
                if (request is PanGlossRequest.GrammarHealth)
                    return new PanGlossOutcome.Completed(CheckDroppedGrammarTests.Report([]), string.Empty, TimeSpan.Zero);
                var batch = Assert.IsType<PanGlossRequest.Batch>(request);
                var isBefore = batches++ == 0 ||
                    string.Equals(Path.GetFullPath(batch.ProjectFilePath), fullBefore, StringComparison.Ordinal);
                (isBefore ? parsedBefore : parsedAfter)?.AddRange(batch.Words);
                var side = isBefore ? beforeAnalyses : afterAnalyses;
                Directory.CreateDirectory(batch.WorkDirectory!);
                File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "out.tsv"),
                    batch.Words.Select((w, i) => $"{i}\t{w}\t1\tok\t-\t5"));
                File.WriteAllLines(Path.Combine(batch.WorkDirectory!, "analyses.jsonl"),
                    batch.Words.Select((w, i) => JsonSerializer.Serialize(
                        new ParseWordEvidence(ParseMorphEvidence.Schema, i, w, 1, false, false, false,
                            [.. side(w).Select(morphs => new ParseAnalysis(morphs))], [])
                        { SchemaVersion = ParseMorphEvidence.SchemaVersion },
                        ParseMorphEvidence.JsonOptions)));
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
