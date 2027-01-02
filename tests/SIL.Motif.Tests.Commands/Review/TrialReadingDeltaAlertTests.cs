using System.Collections.Immutable;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed partial class TrialReadingDeltaTests
{
    private static ReadingDeltaInput Input(string word, int[] before, int[] after) =>
        new(word, "case/" + word, false, [.. before.Select(item => new ReadingCopy(Sig(item).Id, Sig(item)))],
            [.. after.Select(item => new ReadingCopy(Sig(item).Id, Sig(item)))]);

    private static ReadingAlertTable.Result Alerts(IReadOnlyList<ReadingDeltaInput> inputs, long parsedBefore, double slop = ReadingAlertTable.DefaultSlop,
        Func<string, WordOpinions>? opinions = null, Func<string, bool>? misspelled = null, IReadOnlyCollection<string>? answers = null) =>
        ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute(inputs), parsedBefore, opinions ?? (_ => WordOpinions.None),
            misspelled ?? (_ => false), slop, answers);

    private static WordOpinions Opinions(int[]? humanApproved = null, int[]? humanDisapproved = null, int[]? assistantApproved = null,
        int[]? assistantDisapproved = null, bool spelling = false) =>
        new([.. (humanApproved ?? []).Select(number => Sig(number))], [.. (humanDisapproved ?? []).Select(number => Sig(number))], [.. (assistantApproved ?? []).Select(number => Sig(number))],
            [.. (assistantDisapproved ?? []).Select(number => Sig(number))], spelling);

    private static string KindOf(ReadingAlertTable.Result result, string word) =>
        Assert.Single(result.Alerts.Rows, alert => alert.Word == word).Kind;

    [Fact]
    public void AChangeIdIsStableAcrossReadsEqualReadingsAndSpellingsOfTheWord()
    {
        var first = ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute([Input("k\u00e1t\u00e1", [1], [])]), 1, _ => WordOpinions.None, _ => false);
        var again = ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute([Input("k\u00e1t\u00e1", [1], [])]), 1, _ => WordOpinions.None, _ => false);
        var decomposed = ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute([Input("ka\u0301ta\u0301", [1], [])]), 1,
            _ => WordOpinions.None, _ => false);
        var id = Assert.Single(first.Alerts.Rows).ChangeId;

        Assert.Equal(id, Assert.Single(again.Alerts.Rows).ChangeId);
        Assert.Equal(id, Assert.Single(decomposed.Alerts.Rows).ChangeId);
        Assert.Equal(ReadingChangeIds.Of("k\u00e1t\u00e1".Normalize(System.Text.NormalizationForm.FormD), "retired", Sig(1)), id);
        Assert.Equal(64, id.Length);
        Assert.NotEqual(id, ReadingChangeIds.Of("k\u00e1t\u00e1", "added", Sig(1)));
        Assert.NotEqual(id, ReadingChangeIds.Of("k\u00e1t\u00e1", "retired", Sig(2)));
    }

    [Fact]
    public void ChangesOfDifferentWordsWithTheSameSideAndSignatureShareAGroupButNotAnId()
    {
        var result = Alerts([Input("a", [1], []), Input("b", [1], []), Input("c", [2], [])], 3);

        var alerts = result.Alerts.Rows.ToDictionary(alert => alert.Word);
        Assert.Equal(alerts["a"].Group, alerts["b"].Group);
        Assert.NotEqual(alerts["a"].Group, alerts["c"].Group);
        Assert.NotEqual(alerts["a"].ChangeId, alerts["b"].ChangeId);
        Assert.Equal(ReadingChangeIds.GroupOf("retired", Sig(1)), alerts["a"].Group);
    }

    [Fact]
    public void ASenseOnlyChangeIsOneChangeWithOneId()
    {
        var form = new ReadingDeltaInput("become", "case/become", false, [new(Sig(1).Id, Sig(1))], [new(AmbiguousSig(1).Id, AmbiguousSig(1))]);
        var opinions = new WordOpinions([Sig(1)], [], [], [], false);

        var result = ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute([form]), 1, _ => opinions, _ => false);

        var alert = Assert.Single(result.Alerts.Rows);
        Assert.Equal(ReadingChangeIds.OfSense("become", Sig(1), AmbiguousSig(1)), alert.ChangeId);
        Assert.Equal(ReadingChangeIds.GroupOfSense(Sig(1), AmbiguousSig(1)), alert.Group);
        Assert.Equal(ReadingAlertKinds.ApprovedChanged, alert.Kind);
        Assert.Equal(ReadingMechanisms.SenseChange, alert.Mechanism);
        Assert.Equal(alert.Kind, result.ByChange[alert.ChangeId]);
    }

    [Fact]
    public void AnEntryMergeRemapPairsIntoNoChangeAndRaisesNoAlert()
    {
        var fixture = sharedAcceptance.RestoreSqlite();
        var proposal = PublishMerge(fixture.Project, [Merge(11, 12)], AbsorbAll(),
            Swap("a", StemAffix(21, 11, 900002, 111, 211, Plural), StemAffix(21, 12, 900002, 112, 212, Plural)));
        var job = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, ProposalId: proposal)).Value!.JobId;

        var read = TrialReadingDelta.ReadAlerts(fixture.Project, job);

        Assert.True(read.Succeeded, read.Refusal?.Message);
        Assert.Equal(0, read.Value!.Result!.Alerts.Summary.Total);
        Assert.Empty(read.Value.Result.ByChange);
    }

    [Fact]
    public void LostAndChangedReadingsOnUnreviewedWordsRaiseAlertsAndAGainedWordRaisesNone()
    {
        var result = Alerts([Input("lost", [1], []), Input("changed", [2], [3]), Input("gained", [], [4]), Input("same", [5], [5])], 3);

        Assert.Equal(ReadingAlertKinds.Lost, KindOf(result, "lost"));
        Assert.Equal(ReadingMechanisms.Unclassified, Assert.Single(result.Alerts.Rows, alert => alert.Word == "lost").Mechanism);
        Assert.All(result.Alerts.Rows.Where(alert => alert.Word == "changed"), alert => Assert.Equal(ReadingMechanisms.Reanalysis, alert.Mechanism));
        Assert.Equal([ReadingAlertKinds.Changed, ReadingAlertKinds.Changed], result.Alerts.Rows.Where(alert => alert.Word == "changed").Select(alert => alert.Kind));
        Assert.DoesNotContain(result.Alerts.Rows, alert => alert.Word is "gained" or "same");
        Assert.Equal(0, result.Alerts.Summary.Regressions);
    }

    [Fact]
    public void ApprovedLostApprovedChangedAndTheUnexpectedHomographAreToldApart()
    {
        WordOpinions Approved(string word) => word == "plain" ? WordOpinions.None : Opinions(humanApproved: [1]);
        var result = Alerts([Input("lostapproval", [1, 2], [2]), Input("changedother", [1, 3], [1]), Input("homograph", [1], [1, 4]),
            Input("plain", [1], [1, 4])], 4, slop: 1, opinions: Approved);

        Assert.Equal(ReadingAlertKinds.ApprovedLost, KindOf(result, "lostapproval"));
        Assert.Equal(ReadingAlertKinds.ApprovedChanged, KindOf(result, "changedother"));
        Assert.Equal(ReadingAlertKinds.UnexpectedHomograph, KindOf(result, "homograph"));
        Assert.Equal(1, result.Alerts.Summary.Regressions);
    }

    [Fact]
    public void AMisspelledWordGainingAReadingIsARegressionWhetherFieldWorksOrTheMotifStoreMarksIt()
    {
        var result = Alerts([Input("fw", [], [1]), Input("store", [], [2]), Input("fine", [], [3])], 0,
            opinions: word => word == "fw" ? Opinions(spelling: true) : WordOpinions.None, misspelled: word => word == "store");

        Assert.Equal(ReadingAlertKinds.MisspelledGained, KindOf(result, "fw"));
        Assert.Equal(ReadingAlertKinds.MisspelledGained, KindOf(result, "store"));
        Assert.DoesNotContain(result.Alerts.Rows, alert => alert.Word == "fine");
        Assert.Equal(2, result.Alerts.Summary.Regressions);
    }

    [Fact]
    public void AGainedReadingThatMatchesADisapprovedAnalysisIsARegressionForAPersonAndAnAlertForTheAssistant()
    {
        var result = Alerts([Input("person", [], [1]), Input("assistant", [], [2])], 0,
            opinions: word => word == "person" ? Opinions(humanDisapproved: [1]) : Opinions(assistantDisapproved: [2]));

        Assert.Equal(ReadingAlertKinds.DisapprovedGained, KindOf(result, "person"));
        Assert.Equal(ReadingAlertKinds.AssistantDisapprovedGained, KindOf(result, "assistant"));
        Assert.Equal(1, result.Alerts.Summary.Regressions);
    }

    [Fact]
    public void AnAssistantsApprovalOfAReadingAPersonRejectsRaisesNoAlertWhenItIsLost()
    {
        var person = Alerts([Input("w", [1], [])], 1, opinions: _ => Opinions(humanDisapproved: [1]));
        var both = Alerts([Input("w", [1], [])], 1, opinions: _ => Opinions(humanDisapproved: [1], assistantApproved: [1]));

        Assert.DoesNotContain(both.Alerts.Rows, alert => alert.Kind == ReadingAlertKinds.AssistantApprovedChanged);
        Assert.Equal(person.Alerts.Rows.Select(alert => alert.Kind), both.Alerts.Rows.Select(alert => alert.Kind));
    }

    [Fact]
    public void AnAssistantsRejectionOfAReadingAPersonApprovesRaisesNoAlertWhenItComesBack()
    {
        var result = Alerts([Input("w", [], [1])], 0,
            opinions: _ => Opinions(humanApproved: [1], assistantDisapproved: [1]));

        Assert.Empty(result.Alerts.Rows);
    }

    [Fact]
    public void ALostAssistantApprovalIsAnAlertAndNotARegression()
    {
        var result = Alerts([Input("helped", [1], [])], 1, opinions: _ => Opinions(assistantApproved: [1]));

        Assert.Equal(ReadingAlertKinds.AssistantApprovedChanged, KindOf(result, "helped"));
        Assert.Equal(0, result.Alerts.Summary.Regressions);
    }

    [Theory]
    [InlineData(1, 100, 0.01, false)]
    [InlineData(2, 100, 0.01, true)]
    [InlineData(1, 100, 0.0, true)]
    [InlineData(0, 100, 0.0, false)]
    public void NewDoublingRaisesAlertsOnlyAboveTheSlopShareOfTheWordsThatParsedBefore(int doubled, int parsedBefore, double slop, bool alerts)
    {
        var inputs = Enumerable.Range(0, doubled).Select(item => Input("w" + item, [1], [1, 2])).ToArray();

        var result = Alerts(inputs, parsedBefore, slop);

        Assert.Equal(alerts ? doubled : 0, result.Alerts.Summary.Kinds[ReadingAlertKinds.NewlyDoubled]);
        Assert.Equal(doubled, result.Alerts.Summary.DoubledWords);
        Assert.Equal(doubled == 0 ? 0 : (double)doubled / parsedBefore, result.Alerts.Summary.DoubledShare);
    }

    [Fact]
    public void ASenseOnlyChangeOnAWordNoPersonApprovedRaisesNoAlert()
    {
        var form = new ReadingDeltaInput("become", "case/become", false, [new(Sig(1).Id, Sig(1))], [new(AmbiguousSig(1).Id, AmbiguousSig(1))]);

        var result = ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute([form]), 1, _ => WordOpinions.None, _ => false);

        Assert.Empty(result.Alerts.Rows);
    }

    [Fact]
    public void ASenseOnlyChangeOnAPersonApprovedWordStillRaisesApprovedChanged()
    {
        var form = new ReadingDeltaInput("become", "case/become", false, [new(Sig(1).Id, Sig(1))], [new(AmbiguousSig(1).Id, AmbiguousSig(1))]);

        var result = ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute([form]), 1, _ => Opinions(humanApproved: [1]), _ => false);

        Assert.Equal(ReadingAlertKinds.ApprovedChanged, KindOf(result, "become"));
    }

    [Fact]
    public void AWordWithAnAnswerInTheOpenProposalLeavesTheDoubledSlopNumerator()
    {
        var inputs = Enumerable.Range(0, 3).Select(item => Input("w" + item, [1], [1, 2])).ToArray();
        var answered = new HashSet<string>(StringComparer.Ordinal) { "w0", "w1" };

        var result = ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute(inputs), 100, _ => WordOpinions.None, _ => false,
            ReadingAlertTable.DefaultSlop, null, answered);

        Assert.Equal(1, result.Alerts.Summary.DoubledWords);
        Assert.Equal(100, result.Alerts.Summary.ParsedBefore);
    }

    [Fact]
    public void AnAnsweredWordLeavesTheDoubledSlopNumeratorAndTheDenominatorIsUnchanged()
    {
        var inputs = Enumerable.Range(0, 3).Select(item => Input("w" + item, [1], [1, 2])).ToArray();
        WordOpinions Answered(string word) => word switch
        {
            "w0" => Opinions(assistantApproved: [1, 2]),
            "w1" => Opinions(humanApproved: [1]),
            "w2" => Opinions(spelling: true),
            _ => WordOpinions.None,
        };

        var result = Alerts(inputs, 100, opinions: Answered);

        Assert.Equal(0, result.Alerts.Summary.DoubledWords);
        Assert.Equal(100, result.Alerts.Summary.ParsedBefore);
        Assert.Equal(0, result.Alerts.Summary.Kinds[ReadingAlertKinds.NewlyDoubled]);
        Assert.Equal(3, Alerts(inputs, 100).Alerts.Summary.DoubledWords);
    }

    [Theory]
    [InlineData("assistant-approved-old")]
    [InlineData("assistant-approved-new")]
    [InlineData("assistant-disapproved")]
    [InlineData("person-disapproved")]
    public void AnOpinionOnOneReadingDoesNotSilenceTheDoubledWord(string opinion)
    {
        var word = opinion switch
        {
            "assistant-approved-old" => Opinions(assistantApproved: [1]),
            "assistant-approved-new" => Opinions(assistantApproved: [2]),
            "assistant-disapproved" => Opinions(assistantDisapproved: [1]),
            _ => Opinions(humanDisapproved: [1]),
        };

        var result = Alerts([Input("w", [1], [1, 2])], 1, opinions: _ => word);

        Assert.Equal(1, result.Alerts.Summary.DoubledWords);
        Assert.Equal(ReadingAlertKinds.NewlyDoubled, KindOf(result, "w"));
    }

    [Fact]
    public void AnAnswerThatNamesNoChangeOfTheTrialIsUnused()
    {
        var present = Alerts([Input("lost", [1], [])], 1);
        var named = present.Alerts.Rows.Single();

        var result = Alerts([Input("lost", [1], [])], 1, answers: [named.ChangeId, named.Group, "feed", "beef"]);

        Assert.Equal(2, result.Alerts.Summary.Kinds[ReadingAlertKinds.AnswersUnused]);
        Assert.Equal(["beef", "feed"], result.Alerts.Rows.Where(alert => alert.Kind == ReadingAlertKinds.AnswersUnused).Select(alert => alert.ChangeId));
        Assert.False(ReadingAlertKinds.Find(ReadingAlertKinds.AnswersUnused)!.BlocksAutonomousApply);
    }

    [Fact]
    public void TheAlertTableNamesEveryKindOnceWithItsRegressionFlag()
    {
        Assert.Equal(12, ReadingAlertKinds.All.Count);
        Assert.Equal(ReadingAlertKinds.All.Count, ReadingAlertKinds.All.Select(kind => kind.Name).Distinct().Count());
        Assert.Equal(["approved-lost", "disapproved-gained", "misspelled-gained"],
            ReadingAlertKinds.All.Where(kind => kind.Regression).Select(kind => kind.Name).Order());
    }

    private static ReadingSignature[] AddAnalyses(string project, params (string Word, Func<LcmCache, IWfiAnalysis, IWfiWordform, Action>? Mark, int[] FormIndexes)[] specs)
    {
        using var cacheLease = ProjectApplyLease.TryAcquire(project)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease);
        var forms = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .Where(entry => entry.LexemeFormOA is not null && entry.MorphoSyntaxAnalysesOC.Any())
            .Select(entry => (Form: entry.LexemeFormOA, Msa: entry.MorphoSyntaxAnalysesOC.First())).ToArray();
        var created = new IWfiAnalysis[specs.Length];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            for (var i = 0; i < specs.Length; i++)
            {
                var (word, mark, formIndexes) = specs[i];
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                    SIL.LCModel.Core.Text.TsStringUtils.MakeString(word, cache.DefaultVernWs));
                var made = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(made);
                foreach (var index in formIndexes)
                {
                    var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                    made.MorphBundlesOS.Add(bundle);
                    bundle.MorphRA = forms[index].Form;
                    bundle.MsaRA = forms[index].Msa;
                }
                mark?.Invoke(cache, made, wordform)();
                created[i] = made;
            }
        });
        new FwDataProjectLoader().Save(cache);
        return [.. created.Select(analysis => ReadingSignatureReader.Read(analysis)!)];
    }

    private static ReadingSignature AddAnalysis(string project, string word, Func<LcmCache, IWfiAnalysis, IWfiWordform, Action>? mark, params int[] formIndexes) =>
        AddAnalyses(project, (word, mark, formIndexes))[0];

    private static string PublishAndJob(string project, params ProposalCompareExports.FormSpec[] forms) =>
        TrialReadingDelta.Read(new ReadTrialDeltaRequest(project, ProposalId: Publish(project, forms))).Value!.JobId;

    private static ProposalCompareExports.FormSpec Change(string word, ReadingSignature[] before, ReadingSignature[] after) =>
        new(word, [], []) { BeforeSignatures = before, AfterSignatures = after };

    private static string[] Kinds(string project, string job, string word) =>
        [.. TrialReadingDelta.ReadAlerts(project, job).Value!.Result!.Alerts.Rows.Where(alert => alert.Word == word).Select(alert => alert.Kind)];

    [Fact]
    public void EachApprovalAndSpellingKindIsReadFromTheProjectOnAFixture()
    {
        var project = pristine.CopyProjectFile();
        var added = AddAnalyses(project,
            ("approved", (_, analysis, _) => () => analysis.Cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, SIL.LCModel.Opinions.approves), [0, 1]),
            ("bad", (_, analysis, _) => () => analysis.Cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions_Disapproves), [1, 0]),
            ("typo", (_, _, wordform) => () => wordform.SpellingStatus = 2, [0, 0]),
            ("other", null, [1, 1]));
        var (approved, disapproved, typo, other) = (added[0], added[1], added[2], added[3]);
        var job = PublishAndJob(project,
            Change("approved", [approved, other], [other]), Change("bad", [], [disapproved]), Change("typo", [], [typo]),
            Change("plainlost", [other], []));

        Assert.Equal(["approved-lost"], Kinds(project, job, "approved"));
        Assert.Equal(["disapproved-gained"], Kinds(project, job, "bad"));
        Assert.Equal(["misspelled-gained"], Kinds(project, job, "typo"));
        Assert.Equal(["lost"], Kinds(project, job, "plainlost"));
    }

    [Fact]
    public void TheAlertsOfADoubledWordLoadTheProjectOnce()
    {
        var project = pristine.CopyProjectFile();
        var added = AddAnalyses(project, ("first", null, [0, 1]), ("second", null, [1, 0]));
        var job = PublishAndJob(project, Change("twice", [added[0]], [added[0], added[1]]));
        static Guid G(int value) => new(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);
        // A pattern that counts makes the cover rule ask what people said about the doubled word.
        var pattern = new GdrPattern(G(77), G(5000), "Ambiguity: pair",
            new GuidePatternBlock("person", "person", DateTimeOffset.UnixEpoch, null, null, null, "c1:0", "c1:0", []),
            [new GdrPatternForm(G(771), "f0", [G(10)], null, []), new GdrPatternForm(G(772), "f1", [G(20)], null, [])],
            GdrPattern.Ok, []);
        var loads = 0;
        SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.PatternsForTests.Value = GuidePatternMatcher.Of([pattern]);
        BaselineReadCache.LoadedForTests.Value = () => loads++;
        try
        {
            var read = TrialReadingDelta.ReadAlerts(project, job);

            Assert.True(read.Succeeded, read.Refusal?.Message);
            Assert.Null(read.Value!.Unavailable);
            Assert.Equal(1, loads);
        }
        finally
        {
            BaselineReadCache.LoadedForTests.Value = null;
            SIL.Motif.Worker.Runtime.Review.AmbiguityPatternRule.PatternsForTests.Value = null;
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void AWaitingAnswerLoadsEachStateOfTheProjectOnce(bool savedSinceTheBaseline, int expected)
    {
        var project = pristine.CopyProjectFile();
        var added = AddAnalyses(project, ("first", null, [0, 1]), ("second", null, [1, 0]));
        var proposal = Publish(project, Change("twice", [added[0]], [added[0], added[1]]), Change("gone", [added[1]], []));
        var job = TrialReadingDelta.Read(new ReadTrialDeltaRequest(project, ProposalId: proposal)).Value!.JobId;
        var root = MachineScope.Scratch("SIL.Motif.AlertLoads", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(project), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        if (savedSinceTheBaseline) AddAnalysis(project, "later", null, 0, 0);
        var loads = 0;
        BaselineReadCache.LoadedForTests.Value = () => loads++;
        try
        {
            var read = TrialReviewReads.ReadJobAfterWait(project, MotifProductVersion.CurrentText, proposal, job,
                TimeSpan.FromMinutes(1), withAlerts: true);

            var available = Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.NotNull(available.Alerts);
            Assert.Equal(expected, loads);
        }
        finally { BaselineReadCache.LoadedForTests.Value = null; }
    }

    [Fact]
    public void AProjectBeingSavedLeavesTheGuideAndAlertsUnavailableAndStillAnswers()
    {
        var project = pristine.CopyProjectFile();
        var added = AddAnalyses(project, ("first", null, [0, 1]));
        var proposal = Publish(project, Change("gone", [added[0]], []));
        var job = TrialReadingDelta.Read(new ReadTrialDeltaRequest(project, ProposalId: proposal)).Value!.JobId;
        // A save in progress: the file ends before its closing element.
        var saved = File.ReadAllText(project);
        File.WriteAllText(project, saved[..saved.LastIndexOf("</languageproject>", StringComparison.Ordinal)]);

        var read = TrialReviewReads.ReadJobAfterWait(project, MotifProductVersion.CurrentText, proposal, job,
            TimeSpan.FromMinutes(1), withAlerts: true);

        Assert.True(read.Succeeded, read.Refusal?.Message);
        var available = Assert.IsType<AvailableTrialResult>(read.Value);
        Assert.NotNull(available.Report.GuideSections!.Unavailable);
        Assert.Contains("FieldWorks is saving the project", available.Alerts!.ToJsonString(), StringComparison.Ordinal);
    }

    private static readonly SIL.LCModel.Opinions Opinions_Disapproves = SIL.LCModel.Opinions.disapproves;

    [Fact]
    public void AFieldWorksApprovalMadeAfterTheTrialChangesTheAlertsOnTheNextRead()
    {
        var project = pristine.CopyProjectFile();
        var plain = AddAnalysis(project, "plain", null, 0, 1);
        var job = PublishAndJob(project, Change("plain", [plain], []));
        Assert.Equal(["lost"], Kinds(project, job, "plain"));

        using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease))
        {
            var analysis = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                .Single(item => item.Form.VernacularDefaultWritingSystem.Text == "plain").AnalysesOC.Single();
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
                () => cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, SIL.LCModel.Opinions.approves));
            new FwDataProjectLoader().Save(cache);
        }

        Assert.Equal(["approved-lost"], Kinds(project, job, "plain"));
    }

    [Fact]
    public void AProjectDecisionSpellingMarkMakesAGainedReadingARegression()
    {
        var project = pristine.CopyProjectFile();
        var root = Path.GetDirectoryName(project)!;
        var gained = AddAnalysis(project, "unrelated", null, 0, 0, 1);
        Assert.True(ProposalCommands.New(new NewDraftRequest(project, MotifProductVersion.CurrentText, "spell", "Spelling mark"),
            TestActors.Person).Succeeded);
        var recorded = WordTypeDispositionCommands.Record(
            new DisposeWordFormsRequest(project, MotifProductVersion.CurrentText, ["stóred"], "misspelling", "test",
                "stored", DraftName: "spell"), TestActors.Person);
        Assert.True(recorded.Succeeded, recorded.Refusal?.Message);
        Assert.True(DraftRationale.Write(project, MotifProductVersion.CurrentText, "spell", "Mark stóred misspelled.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(project, MotifProductVersion.CurrentText, "spell"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(project, MotifProductVersion.CurrentText, finalized.Value!.ProposalId),
            new InCommandRun(Path.Combine(root, "managed"), null), CancellationToken.None);
        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(project, MotifProductVersion.CurrentText,
            finalized.Value!.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var job = PublishAndJob(project, Change("stóred", [], [gained]));

        Assert.Equal(["misspelled-gained"], Kinds(project, job, "stóred"));
    }

    [Fact]
    public void ThePrecomposedAndDecomposedSpellingOfAWordJoinTheTrialAlertsTheProjectAndTheWordsQuery()
    {
        var project = pristine.CopyProjectFile();
        const string composed = "káta";
        var gained = AddAnalysis(project, composed.Normalize(System.Text.NormalizationForm.FormD), (_, _, wordform) => () => wordform.SpellingStatus = 2, 0, 0);
        var job = PublishAndJob(project, Change(composed, [], [gained]));

        var kinds = Kinds(project, job, composed);
        var rows = SIL.Motif.Commands.Queries.Subjects.SubjectQueryCommand.Run(new SIL.Motif.Contract.Requests.SubjectQueryRequest(project, "readings",
            Where: "word is " + composed, Select: "word,change-id,alert", In: "trial:" + job), TestActors.Person);

        Assert.Equal(["misspelled-gained"], kinds);
        Assert.True(rows.Succeeded, rows.Refusal?.Message);
        var row = Assert.Single(rows.Value!["rows"]!.AsArray())!;
        Assert.Equal("misspelled-gained", row["alert"]!.ToString());
        Assert.Equal(ReadingChangeIds.Of(composed.Normalize(System.Text.NormalizationForm.FormD), "added", gained), row["changeId"]!.ToString());
        Assert.Equal(composed, row["word"]!.ToString());
        Assert.Equal(64, row["changeId"]!.ToString().Length);
    }

    [Fact]
    public void TheAssistantsAgentApprovalsAreReadBySeparateAgentIdentityAndNeverCountAsAPersons()
    {
        var project = pristine.CopyProjectFile();
        var helped = AddAnalysis(project, "helped", null, 0, 1, 0);
        var dubious = AddAnalysis(project, "dubious", null, 1, 0, 1);
        using (var cacheLease = ProjectApplyLease.TryAcquire(project)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(project, cacheLease))
        {
            var id = MotifAssistantAgent.IdentityOf(cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var agent = cache.ServiceLocator.GetInstance<ICmAgentFactory>().Create(id);
                cache.LangProject.AnalyzingAgentsOC.Add(agent);
                agent.Human = false;
                agent.Name.set_String(cache.DefaultAnalWs, SIL.LCModel.Core.Text.TsStringUtils.MakeString(MotifAssistantAgent.Name, cache.DefaultAnalWs));
                agent.Version = MotifAssistantAgent.Version;
                var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances();
                agent.SetEvaluation(wordforms.Single(item => item.Form.VernacularDefaultWritingSystem.Text == "helped").AnalysesOC.Single(), SIL.LCModel.Opinions.approves);
                agent.SetEvaluation(wordforms.Single(item => item.Form.VernacularDefaultWritingSystem.Text == "dubious").AnalysesOC.Single(), SIL.LCModel.Opinions.disapproves);
            });
            new FwDataProjectLoader().Save(cache);
        }
        var job = PublishAndJob(project, Change("helped", [helped], []), Change("dubious", [], [dubious]));

        Assert.Equal(["assistant-approved-changed"], Kinds(project, job, "helped"));
        Assert.Equal(["assistant-disapproved-gained"], Kinds(project, job, "dubious"));
    }

    [Fact]
    public void ThePublishedSummaryListsAlertsFirstAndNeverCutsThemAtTheBudget()
    {
        var fixture = sharedAcceptance.Restore();
        var forms = Enumerable.Range(0, 900).Select(item => Change("wordnumber" + item, [Sig(item + 1)], [])).ToArray();
        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, _) =>
        {
            ProposalCompareExports.PublishExport(database, "job/acceptance", fixture.Proposal, forms);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);

        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, fixture.Proposal, ReportId: fixture.Report), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        Assert.True(answer.Value!.Json.Length > ProposalTrialRequest.BudgetBytes);
        var summary = JsonNode.Parse(answer.Value.Json)!.AsObject();
        Assert.Equal(["schema", "state", "alerts"], summary.Take(3).Select(pair => pair.Key));
        var alerts = summary["alerts"]!.AsObject();
        Assert.Equal(900, alerts["rows"]!.AsArray().Count);
        Assert.Equal(900, (int)alerts["kinds"]!["lost"]!);
        Assert.Equal(0, (int)alerts["regressions"]!);
        Assert.Equal(["word", "changeId", "group", "kind", "mechanism"], alerts["rows"]![0]!.AsObject().Select(pair => pair.Key));
    }

    [Fact]
    public void TwoSpellingsOfOneWordShareAChangeIdAndRaiseNoException()
    {
        var result = Alerts([Input("\u00e9", [1], []), Input("e\u0301", [1], [])], 2);

        Assert.Single(result.ByChange);
        Assert.Equal(2, result.Alerts.Rows.Count);
    }

    [Fact]
    public void UnreadableConfigurationMakesTheAlertsUnavailableInTheSummaryAndTheRead()
    {
        var fixture = sharedAcceptance.Restore();
        var plain = AddAnalysis(fixture.Project, "plain", null, 0, 1);
        var job = PublishAndJob(fixture.Project, Change("plain", [plain], []));
        File.WriteAllText(Path.ChangeExtension(fixture.Project, ".motif.toml"), "[alerts]\ndoubled-slop = 9\n");

        var read = TrialReadingDelta.ReadAlerts(fixture.Project, job);
        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, fixture.Proposal, ReportId: fixture.Report), TestActors.Person);

        Assert.Null(read.Value!.Result);
        Assert.Contains("doubled-slop", read.Value.Unavailable);
        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        var alerts = JsonNode.Parse(answer.Value!.Json)!["alerts"]!;
        Assert.Equal("unavailable", (string?)alerts["status"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)alerts["reason"]));
    }

    [Fact]
    public void ATrialWhoseReadingChangesCannotBeReadStillCarriesAnUnavailableAlertsBlock()
    {
        var fixture = sharedAcceptance.Restore();

        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, fixture.Proposal, ReportId: fixture.Report), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        var alerts = JsonNode.Parse(answer.Value!.Json)!["alerts"];
        Assert.NotNull(alerts);
        Assert.Equal("unavailable", (string?)alerts!["status"]);
    }

    [Fact]
    public void TheAffectedSetsNfdFormJoinsTheAlertOfTheSameWordWhateverItsSpelling()
    {
        var universe = SIL.Motif.Commands.Affected.AffectedSet.Universe(["ka\u0301ta"], []);
        var result = Alerts([Input("k\u00e1ta", [1], [])], 1);

        var alert = Assert.Single(result.Alerts.Rows);
        Assert.Equal("ka\u0301ta", universe.Single().Form);
        Assert.Equal(ReadingChangeIds.Of(universe.Single().Form, "retired", Sig(1)), alert.ChangeId);
    }

    [Fact]
    public void AnyChangeToACanaryWordRaisesCanaryChangedAndOtherWordsKeepTheirOwnKind()
    {
        var canary = new HashSet<string>(StringComparer.Ordinal) { "ka\u0301ta\u0301" };
        var result = ReadingAlertTable.Evaluate(
            ReadingDeltaBuilder.Compute([Input("k\u00e1t\u00e1", [1], [2]), Input("other", [1], [])]), 2, _ => WordOpinions.None,
            _ => false, ReadingAlertTable.DefaultSlop, null, null, canary);

        Assert.Contains(result.Alerts.Rows, alert => alert.Word == "k\u00e1t\u00e1" && alert.Kind == ReadingAlertKinds.CanaryChanged);
        Assert.DoesNotContain(result.Alerts.Rows, alert => alert.Word == "other" && alert.Kind == ReadingAlertKinds.CanaryChanged);
        Assert.True(ReadingAlertKinds.Find(ReadingAlertKinds.CanaryChanged)!.BlocksAutonomousApply);
    }

    [Fact]
    public void ACanaryWordThatLosesAnApprovedReadingKeepsItsRegressionAlertBesideCanaryChanged()
    {
        var canary = new HashSet<string>(StringComparer.Ordinal) { "canary" };
        var result = ReadingAlertTable.Evaluate(ReadingDeltaBuilder.Compute([Input("canary", [1, 2], [2])]), 1,
            _ => Opinions(humanApproved: [1]), _ => false, ReadingAlertTable.DefaultSlop, null, null, canary);

        var kinds = result.Alerts.Rows.Where(alert => alert.Word == "canary").Select(alert => alert.Kind).ToArray();
        Assert.Contains(ReadingAlertKinds.ApprovedLost, kinds);
        Assert.Contains(ReadingAlertKinds.CanaryChanged, kinds);
        Assert.True(result.Alerts.Summary.Regressions >= 1);
    }

    private static ReadingSignature SigWithFeatures(
        string entryId,
        string msaId,
        string allomorphId,
        params (string FeatureId, string ValueId)[] features)
    {
        var values = features
            .Select(f => new ReadingFeatureValue(ReadingFeatureRole.Inflection, [f.FeatureId], [f.ValueId]))
            .ToImmutableArray();
        return new([new ReadingMorpheme(entryId, null, [], ReadingSenseStatus.Unresolved, msaId, allomorphId, null, false, null, values)]);
    }

    [Fact]
    public void AnApprovedReadingThatChangesOnlyItsFeatureValuesIsChangedRatherThanLost()
    {
        var entry = CanonicalId.FromGuid(Guid.Parse("11111111-1111-1111-1111-111111111111")).Value;
        var msa = CanonicalId.FromGuid(Guid.Parse("22222222-2222-2222-2222-222222222222")).Value;
        var allo = CanonicalId.FromGuid(Guid.Parse("33333333-3333-3333-3333-333333333333")).Value;
        var feat = CanonicalId.FromGuid(Guid.Parse("44444444-4444-4444-4444-444444444444")).Value;
        var valA = CanonicalId.FromGuid(Guid.Parse("66666666-6666-6666-6666-666666666666")).Value;
        var valB = CanonicalId.FromGuid(Guid.Parse("77777777-7777-7777-7777-777777777777")).Value;
        var before = SigWithFeatures(entry, msa, allo, (feat, valA));
        var after = SigWithFeatures(entry, msa, allo, (feat, valB));
        var swap = new ReadingDeltaForm("swapped", "swapped", 1, 1, [(before, 1)], [(after, 1)],
            new HashSet<string> { ReadingDeltaClasses.Changed })
        {
            AfterReadings = [after],
        };

        var result = ReadingAlertTable.Evaluate([swap], 1, _ => new WordOpinions([before], [], [], [], false), _ => false);

        Assert.Equal([ReadingAlertKinds.ApprovedChanged, ReadingAlertKinds.ApprovedChanged],
            result.Alerts.Rows.Select(row => row.Kind));
        Assert.Equal(0, result.Alerts.Summary.Regressions);
    }

    [Fact]
    public void FeatureChangesGroupsSortsNamesAndOmitsWhenEmpty()
    {
        var none = Alerts([Input("plain", [1], [2])], 1);
        Assert.Null(none.Alerts.Summary.FeatureChanges);

        var entry = CanonicalId.FromGuid(Guid.Parse("11111111-1111-1111-1111-111111111111")).Value;
        var msa = CanonicalId.FromGuid(Guid.Parse("22222222-2222-2222-2222-222222222222")).Value;
        var allo = CanonicalId.FromGuid(Guid.Parse("33333333-3333-3333-3333-333333333333")).Value;
        var featPast = CanonicalId.FromGuid(Guid.Parse("44444444-4444-4444-4444-444444444444")).Value;
        var featPass = CanonicalId.FromGuid(Guid.Parse("55555555-5555-5555-5555-555555555555")).Value;
        var valNone = CanonicalId.FromGuid(Guid.Parse("66666666-6666-6666-6666-666666666666")).Value;
        var valYes = CanonicalId.FromGuid(Guid.Parse("77777777-7777-7777-7777-777777777777")).Value;

        var beforeBoth = SigWithFeatures(entry, msa, allo, (featPast, valNone));
        var afterBoth = SigWithFeatures(entry, msa, allo, (featPass, valYes));
        var beforeOnlyPast = SigWithFeatures(entry, msa, allo, (featPast, valNone));
        var afterEmpty = SigWithFeatures(entry, msa, allo);

        ReadingDeltaForm Swap(string word, ReadingSignature before, ReadingSignature after) =>
            new(word, word, 1, 1, [(before, 1)], [(after, 1)], new HashSet<string> { ReadingDeltaClasses.Changed })
            {
                AfterReadings = [after],
            };

        var result = ReadingAlertTable.Evaluate(
            [Swap("zeta", beforeBoth, afterBoth), Swap("alpha", beforeOnlyPast, afterEmpty)],
            2, _ => WordOpinions.None, _ => false);

        var raw = result.Alerts.Summary.FeatureChanges;
        Assert.NotNull(raw);
        Assert.Equal(2, raw.Count);
        Assert.Equal(new FeatureChangeGroup(entry, featPast, valNone, "removed", 2, "alpha"), raw[0]);
        Assert.Equal(new FeatureChangeGroup(entry, featPass, valYes, "added", 1, "zeta"), raw[1]);

        var named = ReadingAlertTable.NameFeatureChanges(
            raw,
            id => id == entry ? "-di (past)" : id,
            id => id == featPast ? "copular past" : id == featPass ? "open to passive" : id,
            id => id == valNone ? "none" : id == valYes ? "yes" : id);
        Assert.Equal(new FeatureChangeGroup("-di (past)", "copular past", "none", "removed", 2, "alpha"), named[0]);
        Assert.Equal(new FeatureChangeGroup("-di (past)", "open to passive", "yes", "added", 1, "zeta"), named[1]);

        var serialized = System.Text.Json.JsonSerializer.Serialize(none.Alerts.Summary);
        Assert.DoesNotContain("featureChanges", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FeatureChangesPreservesRoleMovesAndSplitsRolePrefix()
    {
        var entry = CanonicalId.FromGuid(Guid.Parse("11111111-1111-1111-1111-111111111111")).Value;
        var msa = CanonicalId.FromGuid(Guid.Parse("22222222-2222-2222-2222-222222222222")).Value;
        var allo = CanonicalId.FromGuid(Guid.Parse("33333333-3333-3333-3333-333333333333")).Value;
        var feat = CanonicalId.FromGuid(Guid.Parse("44444444-4444-4444-4444-444444444444")).Value;
        var val = CanonicalId.FromGuid(Guid.Parse("66666666-6666-6666-6666-666666666666")).Value;

        ReadingSignature WithRole(ReadingFeatureRole role) => new([
            new ReadingMorpheme(entry, null, [], ReadingSenseStatus.Unresolved, msa, allo, null, false, null,
                [new ReadingFeatureValue(role, [feat], [val])])
        ]);

        var before = WithRole(ReadingFeatureRole.DerivationInput);
        var after = WithRole(ReadingFeatureRole.DerivationOutput);
        var swap = new ReadingDeltaForm("moved", "moved", 1, 1, [(before, 1)], [(after, 1)],
            new HashSet<string> { ReadingDeltaClasses.Changed })
        {
            AfterReadings = [after],
        };

        var result = ReadingAlertTable.Evaluate([swap], 1, _ => WordOpinions.None, _ => false);

        var changes = result.Alerts.Summary.FeatureChanges;
        Assert.NotNull(changes);
        Assert.Equal(2, changes.Count);
        Assert.Contains(new FeatureChangeGroup(entry, $"derivation-input:{feat}", val, "removed", 1, "moved"), changes);
        Assert.Contains(new FeatureChangeGroup(entry, $"derivation-output:{feat}", val, "added", 1, "moved"), changes);
        Assert.Equal(("derivation-input:", feat), ReadingAlertTable.SplitFeatureRole($"derivation-input:{feat}"));
        Assert.Equal(("", feat), ReadingAlertTable.SplitFeatureRole(feat));
    }

    [Fact]
    public void FeatureChangesSkipsUnalertedRetiredReadingsAndSlopSuppressedDoubling()
    {
        var entry = CanonicalId.FromGuid(Guid.Parse("11111111-1111-1111-1111-111111111111")).Value;
        var msa = CanonicalId.FromGuid(Guid.Parse("22222222-2222-2222-2222-222222222222")).Value;
        var allo = CanonicalId.FromGuid(Guid.Parse("33333333-3333-3333-3333-333333333333")).Value;
        var feat = CanonicalId.FromGuid(Guid.Parse("44444444-4444-4444-4444-444444444444")).Value;
        var valA = CanonicalId.FromGuid(Guid.Parse("66666666-6666-6666-6666-666666666666")).Value;
        var valB = CanonicalId.FromGuid(Guid.Parse("77777777-7777-7777-7777-777777777777")).Value;

        var before = SigWithFeatures(entry, msa, allo, (feat, valA));
        var after = SigWithFeatures(entry, msa, allo, (feat, valB));

        // Rejected + Doubled under slop: retired raises nothing, added NewlyDoubled is suppressed.
        var rejectedDoubled = new ReadingDeltaForm("suppressed", "suppressed", 1, 2, [(before, 1)], [(after, 1)],
            new HashSet<string> { ReadingDeltaClasses.Rejected, ReadingDeltaClasses.Doubled })
        {
            AfterReadings = [after],
        };
        var suppressedResult = ReadingAlertTable.Evaluate([rejectedDoubled], 1000, _ => WordOpinions.None, _ => false, slop: 0.01);
        Assert.Empty(suppressedResult.Alerts.Rows);
        Assert.Null(suppressedResult.Alerts.Summary.FeatureChanges);

        // Rejected retired + DisapprovedGained added: added raises an alert, retired does not.
        var rejectedWithOtherAlert = new ReadingDeltaForm("other", "other", 1, 1, [(before, 1)], [(after, 1)],
            new HashSet<string> { ReadingDeltaClasses.Rejected })
        {
            AfterReadings = [after],
        };
        var disapproved = new WordOpinions([], [after], [], [], false);
        var otherResult = ReadingAlertTable.Evaluate([rejectedWithOtherAlert], 1, _ => disapproved, _ => false);
        Assert.Equal([ReadingAlertKinds.DisapprovedGained], otherResult.Alerts.Rows.Select(row => row.Kind));
        Assert.Null(otherResult.Alerts.Summary.FeatureChanges);
    }

    [Fact]
    public void SummaryCapsFeatureChangesToStayWithinTheHeaderBudgetWhileFullReadKeepsAll()
    {
        var fixture = sharedAcceptance.Restore();
        var msa = CanonicalId.FromGuid(Guid.Parse("22222222-2222-2222-2222-222222222222")).Value;
        var allo = CanonicalId.FromGuid(Guid.Parse("33333333-3333-3333-3333-333333333333")).Value;
        var sense = CanonicalId.FromGuid(Guid.Parse("88888888-8888-8888-8888-888888888888")).Value;
        var valA = CanonicalId.FromGuid(Guid.Parse("66666666-6666-6666-6666-666666666666")).Value;
        var valB = CanonicalId.FromGuid(Guid.Parse("77777777-7777-7777-7777-777777777777")).Value;

        ReadingSignature CompleteWithFeature(string entryId, string featId, string valId) => new([
            new ReadingMorpheme(entryId, sense, [], ReadingSenseStatus.Resolved, msa, allo, null, true, null,
                [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [featId], [valId])])
        ]);

        var forms = Enumerable.Range(1, 50).Select(index =>
        {
            var entry = CanonicalId.FromGuid(new Guid(index, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1)).Value;
            var feat = CanonicalId.FromGuid(new Guid(index, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2)).Value;
            return Change("featword" + index, [CompleteWithFeature(entry, feat, valA)],
                [CompleteWithFeature(entry, feat, valB)]);
        }).ToArray();

        var published = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, _) =>
        {
            ProposalCompareExports.PublishExport(database, "job/acceptance", fixture.Proposal, forms);
            return CommandOutcome<string>.Success("");
        });
        Assert.True(published.Succeeded, published.Refusal?.Message);

        var answer = ProposalTrialReads.Run(new ProposalTrialRequest(fixture.Project, fixture.Proposal, ReportId: fixture.Report), TestActors.Person);

        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        var summary = JsonNode.Parse(answer.Value!.Json)!.AsObject();
        var alerts = summary["alerts"]!.AsObject();
        Assert.True(alerts["featureChanges"] is JsonArray, alerts.ToJsonString());
        Assert.Equal(10, alerts["featureChanges"]!.AsArray().Count);
        Assert.Equal(90, (int)alerts["featureChangesOmitted"]!);
        alerts.Remove("rows");
        // Measured as the answer is written, which does not escape the <...> of its commands.
        var written = new System.Text.Json.JsonSerializerOptions
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(summary.ToJsonString(written)) <= ProposalTrialRequest.BudgetBytes);

        var full = TrialReadingDelta.ReadAlerts(fixture.Project, "job/acceptance");
        Assert.True(full.Succeeded, full.Refusal?.Message);
        Assert.Equal(100, full.Value!.Result!.Alerts.Summary.FeatureChanges!.Count);
    }
}
