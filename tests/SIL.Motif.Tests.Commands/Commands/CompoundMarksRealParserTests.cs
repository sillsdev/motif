using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The pinned parser's answers for compounds: the mark on a reading that only splits a listed entry, and a word whose
/// affixed compound member needs more affixes than the parser unapplies.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
[Trait("MotifTestLevel", "System")]
public sealed class CompoundMarksRealParserTests(PristineProjectFixture pristine)
{
    private const string Version = "1.0";

    [RealParserFact]
    public async Task ASplitOfAListedEntryIsMarkedAndAnOverDeepMemberIsStoppedAtTheDepth()
    {
        var path = Author("ka", "ta", "kata");

        string[] words = ["kata", "kasopta"];
        using var invoker = new PanGlossInvoker();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var outcome = await invoker.RunAsync(
            new PanGlossRequest.Batch(path, words, TimeSpan.FromSeconds(5)) { CollectAnalyses = true },
            "test:compound-marks", cancellation.Token, wallClockCap: TimeSpan.FromSeconds(30));
        var completed = Assert.IsType<PanGlossOutcome.Completed>(outcome);
        var evidence = ParseMorphEvidence.Read(completed.MorphologyOutput!, words);

        var split = Assert.Single(evidence[0].Analyses, analysis => analysis.Morphs.Count == 2);
        var whole = Assert.Single(evidence[0].Analyses, analysis => analysis.Morphs.Count == 1);
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            var listed = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
                .Single(entry => entry.LexemeFormOA.Form.VernacularDefaultWritingSystem.Text == "kata");
            Assert.Equal(listed.Guid.ToString("D"), split.SplitOfListedEntry);
        }
        Assert.Null(whole.SplitOfListedEntry);
        Assert.False(evidence[0].DepthCapped);
        Assert.True(evidence[1].DepthCapped);
        Assert.True(evidence[1].Capped);
        var ending = ParseEnding.Of("capped", evidence[1]);
        Assert.Equal(ParseEnding.Depth, ending.StoppedBy);

        var traced = RejectionTraceQuery.Run(invoker, path, path, words[1], 8, "test", cancellation.Token);
        Assert.True(traced.Succeeded, traced.Refusal?.Message);
        var explained = traced.Value!.Search;
        Assert.Contains(RejectionTraceSearch.DepthStopReason, explained.StopReasons);
        Assert.Equal("search stopped at the parser's compound depth", explained.Description);
    }

    // Assess screens words first, as Motif always runs it; the listed entry gives the deep word a reading.
    [RealParserFact]
    public void AssessNamesTheDepthForASearchedWordAndReportsAScreenedOneAsNoAnalysis()
    {
        var path = Author("ka", "ta", "tasopka");
        var root = Path.Combine(Path.GetDirectoryName(path)!, "assess-root");

        var assessed = AssessCommand.Assess(new AssessRequest(path,
            new SelectionRequest(false, [], ["tasopka", "kasopta"], false, null)), root);

        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new AssessmentRepository(database);
        var coverage = Assert.Single(assessed.Value!.AssessmentIds,
            id => repository.GetHeader(id)!.Kind == AssessmentKinds.Coverage);
        var rows = repository.ReadWordBatches(coverage, ["tasopka", "kasopta"])
            .SelectMany(batch => batch).ToDictionary(row => row.Word);
        var searched = rows["tasopka"];
        Assert.NotEmpty(searched.Morphology!.Analyses);
        Assert.Equal(ParseEnding.Depth, ParseEnding.Of(searched.Outcome, searched.Morphology).StoppedBy);
        var screened = rows["kasopta"];
        Assert.Equal("no-analysis", screened.Outcome);
        Assert.False(screened.Morphology!.Capped);
        Assert.False(screened.Morphology.DepthCapped);
    }

    // Noun stems, three derivational prefixes, and a compound rule that derives its members first.
    private string Author(params string[] stems)
    {
        var path = Prepare(out var ws, out var analysisWs);
        Assert.True(ProposalCommands.New(new(path, Version, "c", "c"), TestActors.Person).Succeeded);
        foreach (var (form, gloss) in stems.Select((form, i) => (form, "stem-" + i)))
            Compose(path, "compose-author-lexical-entry", new
            {
                form, formWs = ws, morphType = MorphType(MoMorphTypeTags.kguidMorphStem), gloss, analysisWs,
                msa = new { kind = "stem", category = "lookup:category:Noun" },
            });
        foreach (var form in new[] { "p", "o", "s" })
            Compose(path, "compose-author-lexical-entry", new
            {
                form, formWs = ws, morphType = MorphType(MoMorphTypeTags.kguidMorphPrefix), gloss = "der-" + form, analysisWs,
                msa = new { kind = "derivational", category = "lookup:category:Noun", toCategory = "lookup:category:Noun" },
            });
        var batch = ProposalCommands.ComposeBatch(new(path, Version, "c", """
            {"intents":[
              {"verb":"compose-author-compound-rule","as":"nn","intent":{"kind":"endocentric","name":"N+N","left":"lookup:category:Noun","right":"lookup:category:Noun","head":"left"}},
              {"verb":"compose-edit-compound-rule","intent":{"target":"@nn","deriveBeforeCompounding":true}}]}
            """), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        DraftRationale.Author(path, "c", "c", "A compound rule beside a listed compound.");
        var finalized = DraftRationale.Finalize(new(path, Version, "c"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.True(DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId).Succeeded);
        var applied = ProposalCommands.Apply(new(path, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        return path;
    }

    private string Prepare(out string ws, out string analysisWs)
    {
        using var cache = pristine.NewScratch();
        ws = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        analysisWs = cache.ServiceLocator.WritingSystems.DefaultAnalysisWritingSystem.Id;
        RealParserProject.PrepareForParsing(cache, ["k", "a", "t", "p", "o", "s"]);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(pos);
            pos.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("Noun", cache.DefaultAnalWs));
        });
        new FwDataProjectLoader().SavePrivate(cache);
        return cache.ProjectId.Path;
    }

    private static string MorphType(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static void Compose(string path, string verb, object intent)
    {
        var composed = ProposalCommands.ComposeIntent(new(path, Version, "c", verb, JsonSerializer.Serialize(intent)), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
    }
}
