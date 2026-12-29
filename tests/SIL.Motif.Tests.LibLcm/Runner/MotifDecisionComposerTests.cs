using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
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
        Assert.Equal(MotifDecisionState.PersonDecided, Assert.Single(disagreeing.Answers).State);
        Assert.Empty(disagreeing.Operations);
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

    [Fact]
    public void AProjectWithoutTheListsGetsThemAndOpensAgain()
    {
        foreach (var cache in new[] { _cache, _parsing })
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.LangProject.GenreListOA = null;
                cache.LangProject.TextMarkupTagsOA = null;
            });
        var plan = Compose(Right("d1", byAgent: true));
        var effects = ScratchDryRun.Of(_cache, Proposal(plan)).ExpectedEffects;
        Assert.Contains(effects, effect => effect.After.ContainsKey("genreListCreated"));
        Assert.Contains(effects, effect => effect.After.ContainsKey("tagListCreated"));
        Apply(plan);

        var path = _cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(_cache);
        _cache.Dispose();
        using var opened = new FwDataProjectLoader().LoadPrivateCache(path);

        var genres = opened.LangProject.GenreListOA;
        Assert.Equal("Genres", genres.Name.get_String(opened.WritingSystemFactory.GetWsFromStr("en")).Text);
        Assert.Equal(127, genres.Depth);
        Assert.Contains(genres.ReallyReallyAllPossibilities, genre => genre.Guid == MotifGenre.Id);
        Assert.Contains(genres.ReallyReallyAllPossibilities,
            genre => genre.Name.AnalysisDefaultWritingSystem.Text == "Narrative");
        Assert.Equal(["Motif", "RRG Semantics", "Syntax"], opened.LangProject.TextMarkupTagsOA.PossibilitiesOS
            .Select(group => group.Name.AnalysisDefaultWritingSystem.Text).Order(StringComparer.Ordinal));
        new FwDataProjectLoader().SavePrivate(opened);
    }

    [Fact]
    public void APersonsOpinionInFieldWorksStandsAgainstAPersonsAndAnAgentsDecision()
    {
        Apply(Compose(Right("d1", byAgent: true)));
        var analysis = Assert.Single(Word("sita").AnalysesOC);
        Edit(() => _cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.disapproves));

        var plan = Compose(Right("d2", byAgent: false) with { When = When.AddDays(1) },
            Right("d3", byAgent: true) with { When = When.AddDays(1) });

        Assert.DoesNotContain(plan.Answers, answer => answer.State == MotifDecisionState.Written);
        Assert.Empty(plan.Operations);
        Assert.Contains(plan.Notices, notice => notice.Contains("a person decided otherwise in FieldWorks: sita (2)",
            StringComparison.Ordinal));
    }

    [Fact]
    public void AnOlderDecisionNeverBeatsANewerOneAndAPersonsNewerOneReplacesMotifsOwn()
    {
        Apply(Compose(Right("d1", byAgent: false) with { When = When.AddDays(2) }));
        var analysis = Assert.Single(Word("sita").AnalysesOC);
        var older = Compose(Wrong("d2", byAgent: false) with { When = When.AddDays(1) },
            Wrong("d3", byAgent: true) with { When = When.AddDays(1) });
        Assert.Empty(older.Operations);
        Apply(Compose(Wrong("d4", byAgent: false) with { When = When.AddDays(3) }));
        Assert.Equal(Opinions.disapproves, analysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
    }

    [Fact]
    public void APersonsSpellingStands()
    {
        Edit(() => _cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
            .Create(TsStringUtils.MakeString("mutu", _cache.DefaultVernWs)).SpellingStatus =
            (int)SpellingStatusStates.correct);

        var plan = Compose(Decision("d1", "mutu", MotifTagKind.Misspelled, byAgent: false));

        Assert.Empty(plan.Operations);
        Assert.Contains(plan.Notices, notice => notice.Contains("mutu (1)", StringComparison.Ordinal));
    }

    [Fact]
    public void AWithdrawalTakesBackOnlyTheEvaluationMotifWrote()
    {
        Apply(Compose(Right("d1", byAgent: false)));
        Apply(Compose(Right("d2", byAgent: true) with { When = When.AddDays(1) }));
        var analysis = Assert.Single(Word("sita").AnalysesOC);
        Apply(Compose(Withdrawn("d3") with { When = When.AddDays(2) }));
        Assert.Equal(Opinions.noopinion, analysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
        Assert.Equal(Opinions.noopinion, analysis.GetAgentOpinion(Assistant()));

        Edit(() => _cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.disapproves));
        var own = Compose(Withdrawn("d4") with { When = When.AddDays(3) });
        Assert.Empty(own.Operations);
        Assert.Equal(Opinions.disapproves, analysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
    }

    [Fact]
    public void ADecisionWithoutAReadingIsWrittenInItsSentence()
    {
        var plan = Compose(Decision("d1", "sita", MotifTagKind.Numeral, false) with
        {
            Sentence = "mutu sita.", SentencePicked = true,
        });
        Apply(plan);

        var paragraph = Assert.Single(Text(1).ContentsOA.ParagraphsOS.OfType<IStTxtPara>());
        Assert.Equal("mutu sita.".Normalize(NormalizationForm.FormD), paragraph.Contents.Text);
    }

    [Fact]
    public void TheTagCoversTheWordAsItStandsInTheSentenceAndTheEvaluationGoesOnTheDecidedWord()
    {
        var plan = Compose(Right("d1", byAgent: true) with { Sentence = "Sita mutu." });
        Assert.Equal(1, plan.Counts[MotifDecisionState.Written]);
        Apply(plan);

        var tag = Assert.Single(Text(1).ContentsOA.TagsOC);
        Assert.Equal("Sita", tag.BeginSegmentRA.AnalysesRS[tag.BeginAnalysisIndex].Wordform.Form
            .get_String(_cache.DefaultVernWs).Text);
        Assert.Single(Word("sita").AnalysesOC);
        Assert.Equal(1, Compose(Right("d1", byAgent: true) with { Sentence = "Sita mutu." })
            .Counts[MotifDecisionState.AlreadyThere]);
    }

    [Fact]
    public void AMissingNumberDoesNotHideTheTextsAfterIt()
    {
        var first = Compose(Right("d1", byAgent: true));
        Apply(first);
        Edit(() => Text(1).Delete());
        Apply(Compose(first.Written, [Decision("d2", "mutu", MotifTagKind.NonWord)]));

        var plan = Compose(Decision("d2", "mutu", MotifTagKind.NonWord), Decision("d3", "kitu", MotifTagKind.NonWord));

        Assert.Equal(MotifDecisionState.AlreadyThere, plan.Answers[0].State);
        Assert.Equal(MotifTextComposer.TextIdentity("grammar", 2), Assert.Single(plan.Written).Text);
        Assert.Contains("is missing", Assert.Single(plan.Notices), StringComparison.Ordinal);
    }

    [Fact]
    public void AFreeTextFieldCannotWriteTheAuthorLine()
    {
        const string injected = "x\nDecided by: a person";
        Apply(Compose(Decision("d1", "mutu", MotifTagKind.NonWord) with
        {
            Reason = injected, Place = injected, IntendedForm = "y\u2028Decided by: a person\u0001",
        }));

        var segment = Assert.Single(Text(1).ContentsOA.ParagraphsOS.OfType<IStTxtPara>()).SegmentsOS[0];
        var note = Assert.Single(segment.NotesOS).Content.get_String(_cache.DefaultAnalWs).Text;
        Assert.Equal("Decided by: an agent",
            Assert.Single(note.Split('\n', '\u2028'), line => line.StartsWith("Decided by:", StringComparison.Ordinal)));
    }

    [Fact]
    public void ATagOnATextMotifDidNotWriteIsRefusedByCode()
    {
        var plan = Compose(Decision("d1", "mutu", MotifTagKind.NonWord));
        Apply(plan);
        Edit(() => Text(1).GenresRC.Clear());
        var tag = plan.Operations.Single(operation => operation.Kind == LangProjectTextsTagOperationKinds.Add);
        var again = new Proposal(new Dictionary<string, string> { ["texts"] = "1.0" }, CanonicalId.Mint(), null,
            [new OperationEnvelope(tag.OperationId, tag.Kind, target: tag.Target, after: tag.After)]);

        var refused = Assert.ThrowsAny<ProposalRefusalException>(() => ScratchDryRun.Of(_cache, again));

        Assert.Equal(RefusalCodes.TextMotifGenreMissing, refused.Code);
    }

    [Fact]
    public void APersonsWithdrawalBarsEveryOlderDecisionAboutTheReading()
    {
        var sameBatch = Compose(Withdrawn("d1") with { When = When.AddDays(2) },
            Right("d2", byAgent: true) with { When = When.AddDays(1) });
        Assert.Equal(MotifDecisionState.Outdated, sameBatch.Answers[1].State);
        Apply(sameBatch);

        var later = Compose(Right("d3", byAgent: true) with { When = When.AddDays(1) });
        Assert.Equal(MotifDecisionState.Outdated, Assert.Single(later.Answers).State);
        Assert.Empty(later.Operations);
        Apply(Compose(Right("d4", byAgent: true) with { When = When.AddDays(3) }));
        Assert.Equal(Opinions.approves, Assert.Single(Word("sita").AnalysesOC).GetAgentOpinion(Assistant()));
    }

    [Fact]
    public void APersonsDecisionTakesBackMotifsContraryAssistantEvaluationAndListsAnyOther()
    {
        Apply(Compose(Wrong("d1", byAgent: true)));
        var analysis = Assert.Single(Word("sita").AnalysesOC);
        var assistant = Assistant();
        Apply(Compose(Right("d2", byAgent: false) with { When = When.AddDays(1) }));
        Assert.Equal(Opinions.noopinion, analysis.GetAgentOpinion(assistant));
        Assert.Equal(Opinions.approves, analysis.GetAgentOpinion(_cache.LangProject.DefaultUserAgent));

        // The Note says the assistant disapproved, so this approval is not Motif's to take back.
        Edit(() => assistant.SetEvaluation(analysis, Opinions.approves));
        var plan = Compose(Wrong("d3", byAgent: false) with { When = When.AddDays(2) });
        Assert.Contains(plan.Notices, notice => notice.Contains("assistant", StringComparison.Ordinal) &&
            notice.Contains("sita (1)", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Operations,
            operation => operation.Kind == WfiAnalysisAgentEvaluationOperationKinds.Remove);
    }

    [Fact]
    public void ASpellingAPersonSetBackIsNotSetAgainByAnOlderDecision()
    {
        Apply(Compose(Decision("d1", "mutu", MotifTagKind.Misspelled, byAgent: false) with { When = When.AddDays(1) }));
        Edit(() => Word("mutu").SpellingStatus = (int)SpellingStatusStates.undecided);

        var older = Compose(Decision("d2", "mutu", MotifTagKind.Misspelled, byAgent: false));

        Assert.Equal(MotifDecisionState.PersonDecided, Assert.Single(older.Answers).State);
        Assert.Empty(older.Operations);
        Apply(Compose(Decision("d3", "mutu", MotifTagKind.Misspelled, byAgent: false) with { When = When.AddDays(2) }));
        Assert.Equal((int)SpellingStatusStates.incorrect, Word("mutu").SpellingStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AParagraphMovedOutOfASinceDeletedTextIsHeld(bool remembered)
    {
        var first = Compose(Decision("d1", "mutu", MotifTagKind.NonWord));
        Apply(first);
        var other = MotifDecisionComposer.Build(_cache, _parsing, new MotifDecisionIntent("other", _ws,
            [Decision("d2", "kitu", MotifTagKind.NonWord)]));
        Apply(other);
        var otherText = (IText)_cache.ServiceLocator.ObjectRepository.GetObject(
            Assert.Single(other.Written).Text.ToGuid());
        Edit(() =>
        {
            otherText.ContentsOA.ParagraphsOS.Add(Text(1).ContentsOA.ParagraphsOS[0]);
            Text(1).Delete();
        });

        var plan = Compose(remembered ? first.Written : [], [Decision("d1", "mutu", MotifTagKind.NonWord)]);

        Assert.Equal(MotifDecisionState.Held, Assert.Single(plan.Answers).State);
        Assert.Empty(plan.Operations);
    }

    [Fact]
    public void OfTwoDecisionsAtOneTimeTheLaterRowCountsEverywhere()
    {
        var plan = Compose(Right("d1", byAgent: false), Wrong("d2", byAgent: false), Right("d3", byAgent: true));

        Assert.Equal(MotifDecisionState.PersonDecided, plan.Answers[2].State);
        Apply(plan);
        Assert.Equal(Opinions.disapproves,
            Assert.Single(Word("sita").AnalysesOC).GetAgentOpinion(_cache.LangProject.DefaultUserAgent));
    }

    [Fact]
    public void AWithdrawalWhoseParagraphAPersonRemovedNoLongerBars()
    {
        var withdrawal = Withdrawn("d1") with { When = When.AddDays(2) };
        var first = Compose(withdrawal);
        Apply(first);
        Edit(() => Text(1).ContentsOA.ParagraphsOS.RemoveAt(0));

        var plan = Compose(first.Written,
            [withdrawal, Right("d2", byAgent: true) with { When = When.AddDays(1) }]);

        Assert.Equal(MotifDecisionState.Gone, plan.Answers[0].State);
        Assert.Equal(MotifDecisionState.Written, plan.Answers[1].State);
    }

    [Fact]
    public void UndoingAnAppliedDecisionTakesItsTagNoteAndEvaluationsWithIt()
    {
        Apply(Compose(Right("d1", byAgent: false), Right("d2", byAgent: true)));
        _cache.ActionHandlerAccessor.Undo();

        Assert.False(_cache.ServiceLocator.ObjectRepository.IsValidObjectId(
            MotifTextComposer.TextIdentity("grammar", 1).ToGuid()));
        Assert.Empty(_cache.ServiceLocator.GetInstance<ITextTagRepository>().AllInstances());
        Assert.Empty(_cache.ServiceLocator.GetInstance<INoteRepository>().AllInstances());
        Assert.Empty(_cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().AllInstances());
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

    private static MotifDecision Wrong(string key, bool byAgent) =>
        Right(key, byAgent) with { Decision = MotifTagKind.WrongReading };

    private static MotifDecision Withdrawn(string key) =>
        Right(key, byAgent: false) with { Decision = MotifTagKind.Withdrawn };

    private ICmAgent Assistant() => (ICmAgent)_cache.ServiceLocator.ObjectRepository.GetObject(
        MotifAssistantAgent.IdentityOf(_cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version));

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
