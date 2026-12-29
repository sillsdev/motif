using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Runner;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class MotifDecisionComposerTests : IDisposable
{
    private static readonly Guid EntryId = new("0a6f7d0e-4a61-4f0a-9d52-2f3f0d9f1a01");
    private static readonly Guid FormId = new("0a6f7d0e-4a61-4f0a-9d52-2f3f0d9f1a02");
    private static readonly Guid MsaId = new("0a6f7d0e-4a61-4f0a-9d52-2f3f0d9f1a03");
    private static readonly DateTimeOffset When = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly PristineProjectFixture _pristine;
    private readonly ITestOutputHelper _output;
    private readonly LcmCache _cache;
    private readonly LcmCache _parsing;
    private readonly string _ws;

    public MotifDecisionComposerTests(PristineProjectFixture pristine, ITestOutputHelper output)
    {
        _pristine = pristine;
        _output = output;
        _cache = Project();
        _parsing = Project();
        _ws = _cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
        if (!_parsing.IsDisposed) _parsing.Dispose();
    }

    [Fact]
    public void AnAgentsReadingBecomesATaggedParagraphAndTheAssistantsEvaluationOnce()
    {
        var decision = Right("d1", byAgent: true);
        var plan = Compose(decision);
        Assert.Equal(1, plan.Counts[MotifDecisionState.Written]);
        var dryRun = ScratchDryRun.Of(_cache, Proposal(plan));
        Assert.Contains(dryRun.ExpectedEffects, effect => effect.After.ContainsKey("tagGroupCreated"));
        Apply(plan);

        var text = Text(1);
        Assert.Equal("Motif · Decisions · grammar", text.Name.get_String(_cache.DefaultVernWs).Text);
        var segment = Assert.Single(text.ContentsOA.ParagraphsOS.OfType<IStTxtPara>()).SegmentsOS[0];
        var note = Assert.Single(segment.NotesOS).Content.get_String(_cache.DefaultAnalWs).Text;
        Assert.Contains("Decided by: an agent", note, StringComparison.Ordinal);
        var tag = Assert.Single(text.ContentsOA.TagsOC);
        Assert.Equal(MotifTags.IdOf(MotifTagKind.RightReading), tag.TagRA.Guid);
        Assert.Equal(MotifTags.GroupId, tag.TagRA.Owner.Guid);
        Assert.Equal(8, ((ICmPossibility)tag.TagRA.Owner).SubPossibilitiesOS.Count);
        Assert.Equal("sita", segment.AnalysesRS[tag.BeginAnalysisIndex].Wordform.Form.get_String(_cache.DefaultVernWs).Text);
        Assert.All(segment.AnalysesRS, analysis => Assert.False(analysis is IWfiAnalysis or IWfiGloss));
        var analysis = Assert.Single(Word("sita").AnalysesOC);
        var assistant = (ICmAgent)_cache.ServiceLocator.ObjectRepository.GetObject(MotifAssistantAgent.IdentityOf(
            _cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version));
        Assert.Equal(Opinions.approves, analysis.GetAgentOpinion(assistant));
        Assert.Equal(Opinions.noopinion, analysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));

        Reparse(1);
        var again = Compose(decision);
        Assert.Equal(1, again.Counts[MotifDecisionState.AlreadyThere]);
        Assert.Empty(again.Operations);
    }

    [Fact]
    public void APersonsDecisionIsTheUsersAndOnlyAPersonSetsSpellingStatus()
    {
        var plan = Compose(Right("d1", byAgent: false), Decision("d2", "mutu", MotifTagKind.Misspelled, byAgent: false),
            Decision("d3", "kitu", MotifTagKind.Misspelled, byAgent: true), Decision("d4", "nyumba", null, byAgent: true));
        Assert.Equal(3, plan.Counts[MotifDecisionState.Written]);
        Assert.Equal(1, plan.Counts[MotifDecisionState.Undecided]);
        Apply(plan);

        Assert.Equal(Opinions.approves,
            Assert.Single(Word("sita").AnalysesOC).GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
        Assert.Equal((int)SpellingStatusStates.incorrect, Word("mutu").SpellingStatus);
        Assert.NotEqual((int)SpellingStatusStates.incorrect, Word("kitu").SpellingStatus);
        Assert.Equal(3, Text(1).ContentsOA.ParagraphsOS.Count);
        Assert.Equal(3, Text(1).ContentsOA.TagsOC.Count);
        Assert.False(_cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
            .TryGetObject(TsStringUtils.MakeString("nyumba", _cache.DefaultVernWs), out _));
        var disagreeing = Compose(Decision("d5", "sita", MotifTagKind.WrongReading, byAgent: true) with { Reading = Reading() });
        Assert.True(Assert.Single(disagreeing.Answers).DiffersFromPerson);
    }

    [Fact]
    public void AnEditedOrRemovedDecisionIsHeldOrGoneAndTheOthersGoOn()
    {
        var first = new[] { Right("d1", byAgent: true), Decision("d2", "mutu", MotifTagKind.NonWord),
            Decision("d3", "kitu", MotifTagKind.Numeral) };
        var written = Compose(first);
        Apply(written);
        Edit(() =>
        {
            var paragraphs = Text(1).ContentsOA.ParagraphsOS.OfType<IStTxtPara>().ToArray();
            var tag = Text(1).ContentsOA.TagsOC.Single(item => item.BeginSegmentRA == paragraphs[1].SegmentsOS[0]);
            Text(1).ContentsOA.TagsOC.Remove(tag);
            Text(1).ContentsOA.ParagraphsOS.Remove(paragraphs[2]);
        });

        var plan = Compose(written.Written, [.. first, Decision("d4", "mbwa", MotifTagKind.ForeignWord),
            Decision("d5", "sita", MotifTagKind.RightReading) with { Sentence = "mutu.", Reading = Reading() }]);

        Assert.Equal(["d2"], plan.Held);
        Assert.Equal(["d3"], plan.Gone);
        Assert.Equal(1, plan.Counts[MotifDecisionState.AlreadyThere]);
        Assert.Equal(1, plan.Counts[MotifDecisionState.Written]);
        Assert.Equal(MotifDecisionState.Refused, plan.Answers[4].State);
        Assert.Equal("its tag differs", plan.Answers[1].Why);
        Apply(plan);
        Assert.Equal(3, Text(1).ContentsOA.ParagraphsOS.Count);
    }

    [Fact]
    public void ADeletedTextIsNotMadeAgainAndNewDecisionsGoIntoTheNextOne()
    {
        var first = Compose(Right("d1", byAgent: true));
        Apply(first);
        Edit(() => Text(1).Delete());

        var plan = Compose(first.Written, [Right("d1", byAgent: true), Decision("d2", "mutu", MotifTagKind.NonWord),
            Decision("d3", "kitu", MotifTagKind.NonWord)]);

        Assert.Equal(["d1"], plan.Gone);
        Assert.Contains("Motif · Decisions · grammar 2", Assert.Single(plan.Notices), StringComparison.Ordinal);
        Apply(plan);
        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(
            MotifTextComposer.TextIdentity("grammar", 1).ToGuid()));
        Assert.Equal(2, Text(2).ContentsOA.ParagraphsOS.Count);
        var later = Compose([.. first.Written, .. plan.Written], [Decision("d4", "mbwa", MotifTagKind.NonWord)]);
        Assert.Empty(later.Notices);
        Assert.Equal(MotifTextComposer.TextIdentity("grammar", 2), Assert.Single(later.Written).Text);
    }

    [Fact]
    public void TwoThousandDecisionsAreOneProposalThatForcesNoWholeCorpusTrial()
    {
        var decisions = Enumerable.Range(0, MotifDecisionComposer.ParagraphsPerText)
            .Select(index => Right("d" + index, byAgent: true)).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var plan = Compose(decisions);
        _output.WriteLine($"2000 decisions composed in {clock.Elapsed.TotalSeconds:F1} s");
        clock.Restart();
        Apply(plan);
        _output.WriteLine($"2000 decisions dry-run and applied in {clock.Elapsed.TotalSeconds:F1} s");

        Assert.Equal(2000, Text(1).ContentsOA.ParagraphsOS.Count);
        Assert.Equal(2000, Text(1).ContentsOA.TagsOC.Count);
        Assert.Single(Word("sita").AnalysesOC);
        using var before = Project();
        var marks = AffectedMarks.Compute(plan.Operations, before, _cache);
        var set = AffectedSet.Compute(AffectedSet.Universe(["sita", "mutu", "nyumba"], []), marks, null);
        Assert.Empty(marks.Unmarkable);
        Assert.Null(set.WholeCorpusReason);
        Assert.Subset(new HashSet<string> { "sita", "mutu" }, marks.DirectWords.ToHashSet());
        var overflow = Compose(plan.Written, [Right("d2000", byAgent: true)]);
        Assert.Equal(MotifTextComposer.TextIdentity("grammar", 2), Assert.Single(overflow.Written).Text);
    }

    // A project with one stem "sita" and the two lists FieldWorks gives a new project that the test project lacks.
    private LcmCache Project()
    {
        var cache = _pristine.NewScratch();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var lists = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>();
            cache.LangProject.GenreListOA ??= lists.Create();
            cache.LangProject.TextMarkupTagsOA ??= lists.Create();
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(EntryId, cache.LangProject.LexDbOA);
            var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create(FormId);
            entry.LexemeFormOA = form;
            form.Form.set_String(cache.DefaultVernWs, "sita");
            form.MorphTypeRA = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
                .GetObject(MoMorphTypeTags.kguidMorphStem);
            entry.MorphoSyntaxAnalysesOC.Add(cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create(MsaId));
        });
        return cache;
    }

    private static ParseAnalysis Reading() =>
        new([new ParseMorph(FormId.ToString("D"), MsaId.ToString("D"), null, null)]);

    private static MotifDecision Decision(string key, string word, MotifTagKind? kind, bool byAgent = true) =>
        new(key, word, kind, byAgent, When);

    private static MotifDecision Right(string key, bool byAgent) =>
        Decision(key, "sita", MotifTagKind.RightReading, byAgent) with { Sentence = "sita mutu.", Reading = Reading() };

    private MotifDecisionPlan Compose(params MotifDecision[] decisions) => Compose([], decisions);

    private MotifDecisionPlan Compose(IReadOnlyList<MotifWritten> written, MotifDecision[] decisions) =>
        MotifDecisionComposer.Build(_cache, _parsing,
            new MotifDecisionIntent("grammar", _ws, decisions, WrittenBefore: written));

    private static Proposal Proposal(MotifDecisionPlan plan) => new(
        new Dictionary<string, string> { ["analysis"] = "1.0", ["texts"] = "1.0" }, CanonicalId.Mint(), null,
        [.. plan.Operations]);

    private void Apply(MotifDecisionPlan plan)
    {
        var proposal = Proposal(plan);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "tester", "", ApplyModes.Person);
    }

    private IText Text(int number) => (IText)_cache.ServiceLocator.ObjectRepository.GetObject(
        MotifTextComposer.TextIdentity("grammar", number).ToGuid());

    private IWfiWordform Word(string form)
    {
        Assert.True(_cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
            .TryGetObject(TsStringUtils.MakeString(form, _cache.DefaultVernWs), out var wordform));
        return wordform!;
    }

    private void Edit(Action change) => NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, change);

    // What opening the Text in FieldWorks does before it saves: the paragraphs are parsed again.
    private void Reparse(int number)
    {
        Edit(() =>
        {
            foreach (var paragraph in Text(number).ContentsOA.ParagraphsOS.OfType<IStTxtPara>())
            {
                paragraph.ParseIsCurrent = false;
                ParagraphParser.ParseParagraph(paragraph);
            }
        });
        new FwDataProjectLoader().SavePrivate(_cache);
    }
}
