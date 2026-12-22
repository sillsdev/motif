using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// Answers write wordform analyses, evaluations, a spelling status and the assistant agent, none of which the
/// <c>pangloss import</c> snapshot holds, so they never move the grammar content digest that keys the parse index.
/// </summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class AnswerGrammarDigestTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly ReadingSignature _reading;

    public AnswerGrammarDigestTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(_cache, "s", "i", "t", "a", "k", "u");
        var sita = Seed("sita");
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .First(item => item.LexemeFormOA is not null && item.MorphoSyntaxAnalysesOC.Any());
        var morphs = $$"""[{"form":"{{CanonicalId.FromGuid(entry.LexemeFormOA.Guid).Value}}","msa":"{{CanonicalId.FromGuid(entry.MorphoSyntaxAnalysesOC.First().Guid).Value}}"}]""";
        Apply(EditAnalysisDecisionComposer.Build(_cache, EditAnalysisDecisionIntentParser.Parse(
            JsonDocument.Parse($$"""{"decision":"add-reading","wordform":"{{CanonicalId.FromGuid(sita.Guid).Value}}","morphs":{{morphs}}}""").RootElement)));
        _reading = ReadingSignatureReader.Read(sita.AnalysesOC.Single())!;
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [RealParserFact]
    public void AProposalOfOnlyAnswersLeavesTheGrammarContentDigestOfThePanGlossImportUnchanged()
    {
        var kitu = Seed("kitu");
        var builder = new PanGlossIndexBuilder(PanGlossExecutable.TryLocate()!, new SIL.Motif.Contract.Query.Corpus.ParseLimitsUsed(SIL.Motif.Contract.Assess.ParserWorkLimit.Default, 180_000, "test"));
        string GrammarDigest()
        {
            new FwDataProjectLoader().SavePrivate(_cache);
            using var prepared = builder.Prepare(_cache.ProjectId.Path, SIL.Motif.Host.MachineScope.UniqueScratch("motif-digest-"), default);
            return prepared.Digest;
        }
        var before = GrammarDigest();

        var answers = new[]
        {
            Build("sita", new AnswerIntent("approve", "x", null, null, false), assistant: false),
            Build("kitu", new AnswerIntent("approve", "x", null, null, false), assistant: true),
            Build("kitu", new AnswerIntent("disapprove", "x", null, "the gloss is wrong", false), assistant: false),
            Build("sita", new AnswerIntent("misspelled", "x", null, null, false), assistant: false),
        };
        foreach (var answer in answers)
        {
            Assert.All(answer.Operations, operation => Assert.True(AnswerOperations.IsAnswer(operation)));
            Apply(answer.Operations);
        }

        Assert.Equal(2, _cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().First(w => w.Form.VernacularDefaultWritingSystem.Text == "sita").SpellingStatus);
        Assert.NotEmpty(kitu.AnalysesOC);
        Assert.Equal(before, GrammarDigest());
    }

    private ComposedAnswer Build(string word, AnswerIntent intent, bool assistant)
    {
        var id = ReadingChangeIds.Of(word, ReadingChangeIds.Added, _reading);
        var change = new TrialChange(word, id, ReadingChangeIds.GroupOf(ReadingChangeIds.Added, _reading), ReadingChangeIds.Added, _reading);
        return AnswerComposer.Build(_cache, change, intent, assistant, _ => null, _ => null, null);
    }

    private void Apply(IReadOnlyList<OperationEnvelope> operations)
    {
        var proposal = new Proposal(new Dictionary<string, string> { ["analysis"] = "1.0", ["texts"] = "1.0" },
            CanonicalId.Mint(), null, operations);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
    }

    private IWfiWordform Seed(string form)
    {
        IWfiWordform created = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => created = _cache.ServiceLocator
            .GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString(form, _cache.DefaultVernWs)));
        return created;
    }
}
