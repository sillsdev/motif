using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>Pins the universe of words, the set a marked screen makes of it and the digest of its rows.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AffectedSetTests(PristineProjectFixture pristine)
{
    private static OperationEnvelope Op(string kind, Guid target) => new(CanonicalId.Mint("op/"), kind,
        target: CanonicalId.FromGuid(target), after: JsonSerializer.SerializeToElement(new { ws = "x", text = "y" }));

    private AffectedMarks Marked(out string name)
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute([Op("grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId)], cache, cache);
        name = marks.Queries.Single().Name;
        return marks;
    }

    private AffectedMarks Unmarkable()
    {
        using var cache = pristine.NewScratch();
        return AffectedMarks.Compute([Op("newgroup/newClass/setSomething", pristine.Seed.FirstEntryId)], cache, cache);
    }

    private static MarkedScreenRun Run(string? whole = null, MarkedFallback[]? fallbacks = null, params MarkedWord[] words) =>
        new(words, fallbacks ?? [], whole, "canned", 0);

    private static IReadOnlyList<UniverseWord> Words(params string[] forms) => AffectedSet.Universe(forms, []);

    [Fact]
    public void TheUniverseJoinsTextsAndCorpusAndMergesFormsEqualAfterNfc()
    {
        var universe = AffectedSet.Universe(["café", "ka", " "], ["café", "zi"]);
        Assert.Equal(["café", "ka", "zi"], universe.Select(word => word.Form));
        Assert.Equal(["texts", "corpus"], universe[0].Sources);
        Assert.Equal(["texts"], universe[1].Sources);
        Assert.Equal(["corpus"], universe[2].Sources);
    }

    [Fact]
    public void EveryWordNamesTheSourcesItIsReadFromAndANonWordSourceJoinsTheUniverse()
    {
        var universe = AffectedSet.UniverseOf(["ka", "bo"],
        [
            new SourceWords("W1", AffectedSet.Corpus, ["ka", "zi"]),
            new SourceWords("W2", AffectedSet.Corpus, ["zi"]),
            new SourceWords("NW", AffectedSet.NonWord, ["xx", "bo"]),
        ]);
        Assert.Equal(["bo", "ka", "xx", "zi"], universe.Select(word => word.Form));
        Assert.Equal(["texts", "non-word"], universe[0].Sources);
        Assert.Equal(["NW"], universe[0].SourceIds);
        Assert.Equal(["texts", "corpus"], universe[1].Sources);
        Assert.Equal(["W1"], universe[1].SourceIds);
        Assert.Equal(["non-word"], universe[2].Sources);
        Assert.Equal(["corpus"], universe[3].Sources);
        Assert.Equal(["W1", "W2"], universe[3].SourceIds);
    }

    [Fact]
    public void ARowAndTheDigestAreNfdAndAReportShowsTheRowNfc()
    {
        var composed = "k\u00e1ta";
        var decomposed = "ka\u0301ta";
        var universe = AffectedSet.Universe([composed], []);

        Assert.Equal([decomposed], universe.Select(word => word.Form));
        Assert.Equal(AffectedSet.Digest([composed]), AffectedSet.Digest([decomposed]));
        var row = new AffectedRow(universe[0].Form, ["texts"], [], null);
        Assert.Equal(composed, AffectedSubject.Row(row).Values["form"]!.GetValue<string>());
    }

    [Fact]
    public void AllWordformsIncludeAWordformNoTextHolds()
    {
        using var cache = pristine.NewScratch();
        var ws = cache.DefaultVernWs;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(TsStringUtils.MakeString("orphanword", ws)));
        Assert.Empty(cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances());

        var forms = LcmWordformCorpus.ExtractForms(cache).ToArray();
        var universe = AffectedSet.Universe(forms, []);

        Assert.Contains("orphanword", forms);
        Assert.Equal(["texts"], universe.Single(word => word.Form == "orphanword").Sources);
    }

    [Fact]
    public void AGuideSectionEditAddsNoWordToTheSetAndForcesNoWholeCorpus()
    {
        using var cache = pristine.NewScratch();
        ICmPossibility section = null!;
        IStTxtPara prose = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().Create();
            cache.LangProject.CheckListsOC.Add(list);
            list.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(GdrSectionSupport.ListName, cache.DefaultAnalWs));
            section = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            list.PossibilitiesOS.Add(section);
            section.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            prose = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(prose);
            prose.Contents = SIL.LCModel.Core.Text.TsStringUtils.MakeString("The DAT follows the verb.", cache.DefaultVernWs);
        });
        var marks = AffectedMarks.Compute([new OperationEnvelope(CanonicalId.Mint("op/"), "text/setParagraphs",
            target: CanonicalId.FromGuid(section.Guid),
            after: System.Text.Json.JsonSerializer.SerializeToElement(new { order = new[] { CanonicalId.FromGuid(prose.Guid).Value } }))], cache, cache);

        var set = AffectedSet.Compute(Words("sita", "mbwa", "The", "DAT"), marks, null);

        Assert.Empty(set.Rows);
        Assert.Null(set.WholeCorpusReason);
    }

    [Fact]
    public void WithNoScreenBackendTheSetIsTheWholeUniverseWithNoCapAndEveryRowSaysWhy()
    {
        var universe = Words(Enumerable.Range(0, 500).Select(index => $"w{index:D4}").ToArray());
        var set = AffectedSet.Compute(universe, Marked(out _), new NoMarkedScreenSource().Screen(null!, _ => { }, default));
        Assert.Equal(500, set.Rows.Count);
        Assert.Equal("screen-unavailable", set.WholeCorpusReason);
        Assert.All(set.Rows, row => Assert.Equal("screen-unavailable", row.Fallback));
    }

    [Fact]
    public void AMaybeIsInTheSetWithItsQueryANoIsNotAndAnUndecidedOrMissingWordIsInAloneWithItsReason()
    {
        var marks = Marked(out var name);
        var universe = Words("maybe", "missing", "no", "unsure");
        var screen = Run(words:
        [
            new MarkedWord("maybe", "maybe", [name], null), new MarkedWord("no", "no", [], null),
            new MarkedWord("unsure", "undecided", [], "parse.timeout"),
        ]);

        var set = AffectedSet.Compute(universe, marks, screen);

        Assert.Null(set.WholeCorpusReason);
        Assert.Equal(["maybe", "missing", "unsure"], set.Rows.Select(row => row.Form));
        Assert.Equal([name], set.Rows[0].Objects);
        Assert.Null(set.Rows[0].Fallback);
        Assert.Equal("undecided:no-row", set.Rows[1].Fallback);
        Assert.Equal("undecided:parse.timeout", set.Rows[2].Fallback);
        Assert.Equal(1, set.Operations.Single().Words);
    }

    [Fact]
    public void AnOperationsWordCountEqualsTheRowsThatNameItsObjectCountedOnePerRow()
    {
        var marks = Marked(out var name);
        var forms = Enumerable.Range(0, 400).Select(index => $"w{index:D3}").ToArray();
        // Every third word is maybe; some name the object twice, others an unrelated object too.
        var screen = Run(words: [.. forms.Select((form, index) => index % 3 == 0
            ? new MarkedWord(form, "maybe", index % 2 == 0 ? [name, name] : [name, "other/object"], null)
            : new MarkedWord(form, "no", [], null))]);

        var set = AffectedSet.Compute(Words(forms), marks, screen);

        var expected = set.Rows.Count(row => row.Objects.Any(object_ => object_ == name));
        Assert.Equal(forms.Length / 3 + 1, expected);
        Assert.Equal(expected, set.Operations.Single().Words);
    }

    // The named words are the last of the list, so a search from the front for each one reads most of it.
    private static ReadCounter NamedWordReads(int named, int listed)
    {
        var forms = Enumerable.Range(0, listed).Select(index => $"w{index:D5}").ToArray();
        var reads = new ReadCounter();
        var universe = new CountedList<UniverseWord>(Words(forms), reads);
        var marks = new AffectedMarks([.. forms.TakeLast(named).Select((form, index) => new OperationMarks(
            $"op/{index}", "scripture/source/approveOccurrence", OperationDisposition.DirectWords, null, null, [form]))]);

        var set = AffectedSet.Compute(universe, marks, null);

        Assert.Equal(named, set.Rows.Count);
        Assert.All(set.Rows, row => Assert.Equal([AffectedSet.Texts], row.Sources));
        return reads;
    }

    [Fact]
    public void TheWordListIsReadOnceHoweverManyWordsTheOperationsName()
    {
        var small = NamedWordReads(named: 100, listed: 500);
        var large = NamedWordReads(named: 400, listed: 2_000);

        WorkBudget.AssertReadGrowth(small, 500, large, 2_000, "Looking up the words the operations name in the word list",
            lookAt: "AffectedSet.Compute in src/SIL.Motif.Commands/Affected/AffectedSet.cs");
    }

    [Fact]
    public void ANamedWordListedTwiceTakesItsSourcesFromTheFirst()
    {
        UniverseWord[] universe = [new("ka", [AffectedSet.Texts], ["first"]), new("ka", [AffectedSet.Corpus], ["second"])];
        var marks = new AffectedMarks([new OperationMarks("op/1", "scripture/source/approveOccurrence",
            OperationDisposition.DirectWords, null, null, ["ka"])]);

        var row = Assert.Single(AffectedSet.Compute(universe, marks, null).Rows);

        Assert.Equal([AffectedSet.Texts], row.Sources);
        Assert.Equal(["first"], row.SourceIds);
    }

    private const long WorkLimit = 20_000_000;
    private const int TimeoutMs = 1_000;
    private static readonly TrialBudget Trial = new(WorkLimit, TimeoutMs);

    private static BaselineBudget.Saved Saved(string at, AssessedWord word, long? workLimit) => new(at, [word], workLimit, TimeoutMs);

    private static AssessedWord Parsed(string word, string outcome = "analysed", long? work = null, int? ms = null) =>
        new(word, outcome, [], ms) { ParserWork = work };

    private static Dictionary<string, BaselineWordBudget> Budgets(params AssessedWord[] words) =>
        words.ToDictionary(word => word.Word, word => BaselineBudget.Of(word, Trial), StringComparer.Ordinal);

    [Theory]
    [InlineData("capped", "budget:baseline-cap")]
    [InlineData("timed-out", "budget:baseline-timeout")]
    [InlineData("memory-capped", "budget:baseline-oom")]
    public void AWordWhoseBaselineParseStoppedIsInTheSetWhateverTheScreenSaid(string outcome, string reason)
    {
        var marks = Marked(out _);
        var screen = Run(words: [new MarkedWord("stopped", "no", [], null), new MarkedWord("fine", "no", [], null)]);

        var set = AffectedSet.Compute(Words("fine", "stopped"), marks, screen, Budgets(Parsed("stopped", outcome), Parsed("fine", work: 10, ms: 1)));

        var row = Assert.Single(set.Rows);
        Assert.Equal("stopped", row.Form);
        Assert.Equal(reason, row.Fallback);
        Assert.Equal(1, set.StoppedWords);
        Assert.Equal(0, set.MarginWords);
    }

    [Fact]
    public void AWordAtNinetyFivePercentOfAnyLimitIsInTheSetAndOneAtFiftyIsNot()
    {
        var marks = Marked(out _);
        var forms = new[] { "half", "slow", "wide" };
        var screen = Run(words: [.. forms.Select(form => new MarkedWord(form, "no", [], null))]);
        var budgets = Budgets(
            Parsed("half", work: WorkLimit / 2, ms: TimeoutMs / 2),
            Parsed("slow", work: 1, ms: TimeoutMs * 95 / 100),
            Parsed("wide", work: WorkLimit * 95 / 100, ms: 1));

        var set = AffectedSet.Compute(Words(forms), marks, screen, budgets);

        Assert.Equal(["slow", "wide"], set.Rows.Select(row => row.Form));
        Assert.All(set.Rows, row => Assert.Equal("budget:margin", row.Fallback));
        Assert.Equal(2, set.MarginWords);
        Assert.Equal(0, set.StoppedWords);
    }

    [Fact]
    public void TheMarginStartsAtOrBelowNinetyPercentAndAWordAtItIsIn()
    {
        Assert.True(BaselineBudget.Margin <= 0.90);
        Assert.Equal("budget:margin", BaselineBudget.Of(Parsed("w", work: (long)(WorkLimit * BaselineBudget.Margin)), Trial).Reason);
        Assert.Null(BaselineBudget.Of(Parsed("w", work: (long)(WorkLimit * BaselineBudget.Margin) - 1), Trial).Reason);
    }

    [Fact]
    public void AStoppedWordIsCountedAsStoppedNotAsMarginAndAMaybeWordAddsNothingToEitherCount()
    {
        var marks = Marked(out var name);
        var screen = Run(words: [new MarkedWord("maybe", "maybe", [name], null), new MarkedWord("both", "no", [], null)]);
        var budgets = Budgets(Parsed("maybe", "capped"), Parsed("both", "capped", work: WorkLimit, ms: TimeoutMs));

        var set = AffectedSet.Compute(Words("both", "maybe"), marks, screen, budgets);

        Assert.Equal(["both", "maybe"], set.Rows.Select(row => row.Form));
        Assert.Equal("budget:baseline-cap", set.Rows[0].Fallback);
        Assert.Equal([name], set.Rows[1].Objects);
        Assert.Equal(1, set.StoppedWords);
        Assert.Equal(0, set.MarginWords);
    }

    [Fact]
    public void AWordWithNoBaselineParseAndAnEmptyBudgetAddNothing()
    {
        var marks = Marked(out _);
        var screen = Run(words: [new MarkedWord("a", "no", [], null)]);
        Assert.Empty(AffectedSet.Compute(Words("a"), marks, screen, new Dictionary<string, BaselineWordBudget>()).Rows);
        Assert.Empty(AffectedSet.Compute(Words("a"), marks, screen).Rows);
    }

    [Fact]
    public void TheLaterBaselineParseOfAWordAnswersForItAndTheEarlierOneIsForgotten()
    {
        var budgets = BaselineBudget.Read([Saved("2026-12-02", Parsed("w", "capped"), WorkLimit), Saved("2026-12-03", Parsed("w", work: 5, ms: 1), WorkLimit)], Trial);
        Assert.Null(budgets["w"].Reason);
        budgets = BaselineBudget.Read([Saved("2026-12-03", Parsed("w", work: 5, ms: 1), WorkLimit), Saved("2026-12-02", Parsed("w", "capped"), WorkLimit)], Trial);
        Assert.Null(budgets["w"].Reason);
    }

    [Fact]
    public void AWordCappedAtTheWorkingCapStaysStoppedWhenALaterSaveRanItUnderAHigherOrNoCap()
    {
        var capped = Saved("2026-12-02", Parsed("w", "capped"), WorkLimit);
        var higher = Saved("2026-12-03", Parsed("w", work: WorkLimit * 3 / 2), WorkLimit * 10);
        var unbounded = Saved("2026-12-03", Parsed("w", work: WorkLimit * 4), null);
        Assert.Equal("budget:baseline-cap", BaselineBudget.Read([capped, higher], Trial)["w"].Reason);
        Assert.Equal("budget:baseline-cap", BaselineBudget.Read([capped, unbounded], Trial)["w"].Reason);
        // With no project limit known, the smallest bounded limit among the saves stands for the Trial's.
        Assert.Equal("budget:baseline-cap", BaselineBudget.Read([capped, higher], null)["w"].Reason);
        Assert.Equal("budget:baseline-cap", BaselineBudget.Read([capped, unbounded], null)["w"].Reason);
    }

    [Fact]
    public void AFinishedWordUnderTheWorkingCapIsMeasuredAgainstTheTrialCapNotTheSavesOwn()
    {
        var wide = Saved("2026-12-03", Parsed("w", work: WorkLimit * 8 / 10), WorkLimit * 10);
        Assert.Equal("budget:margin", BaselineBudget.Read([wide], Trial)["w"].Reason);
        Assert.Null(BaselineBudget.Read([Saved("2026-12-03", Parsed("w", work: WorkLimit / 10), WorkLimit * 10)], Trial)["w"].Reason);
    }

    [Fact]
    public void AStoppedRetryReplacementCountsAsStoppedEvenWhenTheRetryFinishedFast()
    {
        var retried = new BaselineBudget.Saved("2026-12-03", [Parsed("w", work: 5, ms: 1)], WorkLimit, TimeoutMs,
            RetryStopped: new Dictionary<string, string> { ["w"] = "budget:baseline-timeout" });
        Assert.Equal("budget:baseline-timeout", BaselineBudget.Read([retried], Trial)["w"].Reason);
    }

    [Fact]
    public void ALowercasePassRowAnswersForItsOwnFormAndForTheCasedFormThatAsksForIt()
    {
        var marks = Marked(out _);
        var screen = Run(words: [new MarkedWord("Habari", "no", [], null), new MarkedWord("habari", "no", [], null)]);
        var budgets = BaselineBudget.Read([new BaselineBudget.Saved("2026-12-03", [Parsed("habari", "capped") with { LowercaseOf = "Habari" }], WorkLimit, TimeoutMs)], Trial);
        Assert.Equal("budget:baseline-cap", budgets["habari"].Reason);

        var set = AffectedSet.Compute(Words("Habari", "habari"), marks, screen, budgets, form => form == "Habari" ? "habari" : null);

        Assert.Equal(["Habari", "habari"], set.Rows.Select(row => row.Form).Order(StringComparer.Ordinal));
        Assert.Equal(2, set.StoppedWords);
    }

    [Fact]
    public void ASaveOfTheCurrentBaselineAnswersBeforeALaterSaveOfAnOlderOne()
    {
        var current = new BaselineBudget.Saved("2026-12-01", [Parsed("w", work: 5)], WorkLimit, TimeoutMs, Current: true);
        var older = new BaselineBudget.Saved("2026-12-03", [Parsed("w", "capped")], WorkLimit, TimeoutMs, Current: false);
        Assert.Null(BaselineBudget.Read([current, older], Trial)["w"].Reason);
        Assert.Null(BaselineBudget.Read([older, current], Trial)["w"].Reason);
    }

    [Fact]
    public void AWordAnOperationNamesIsInTheSetWithItsObjectAndNoBudgetFallbackOrCount()
    {
        using var cache = pristine.NewScratch();
        var marks = AffectedMarks.Compute(
        [
            Op("grammar/moForm/setForm", pristine.Seed.FirstLexemeFormId),
            new OperationEnvelope(CanonicalId.Mint("op/"), "scripture/source/approveOccurrence", target: CanonicalId.FromGuid(pristine.Seed.FirstEntryId),
                after: JsonSerializer.SerializeToElement(new { word = "direct" })),
        ], cache, cache);
        var screen = Run(words: [new MarkedWord("direct", "no", [], null), new MarkedWord("other", "no", [], null)]);

        var set = AffectedSet.Compute(Words("direct", "other"), marks, screen, Budgets(Parsed("direct", "capped"), Parsed("other", "capped")));

        Assert.Equal(["direct", "other"], set.Rows.Select(row => row.Form));
        Assert.Null(set.Rows[0].Fallback);
        Assert.Equal("budget:baseline-cap", set.Rows[1].Fallback);
        Assert.Equal(1, set.StoppedWords);
    }

    [Fact]
    public void TheBudgetHeaderReportsTheStoppedAndMarginCountsAndTheMargin()
    {
        var header = SIL.Motif.Commands.Queries.Subjects.AffectedSubject.BudgetHeader(
            AffectedSet.Compute(Words("a", "b"), Marked(out _), Run(words: [new MarkedWord("a", "no", [], null), new MarkedWord("b", "no", [], null)]),
                Budgets(Parsed("a", "capped"), Parsed("b", work: WorkLimit * 9 / 10))));
        Assert.Equal(1, (int)header["baselineStopped"]!);
        Assert.Equal(1, (int)header["margin"]!);
        Assert.Equal(BaselineBudget.Margin, (double)header["marginAt"]!);
    }

    [Fact]
    public void TheBudgetOfAStoredBaselineParseReadsBackThroughTheStore()
    {
        var root = MachineScope.UniqueScratch("motif-budget-");
        Directory.CreateDirectory(root);
        try
        {
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(Path.Combine(root, "p.fwdata"), "p");
            using var database = SIL.Motif.Host.Store.MotifDatabase.OpenOwned(
                Path.Combine(root, "p.motif.db"), project, SIL.Motif.Host.Store.MotifSchema.CurrentSchema, new Version(1, 0));
            var digest = "sha256:" + new string('a', 64);
            var token = new SIL.Motif.Contract.Baselines.BaselineToken("p", digest, "1", "2026-12-04T00:00:00Z", digest);
            var words = new[] { Parsed("stopped", "capped"), Parsed("fine", work: 10, ms: 1) };
            new SIL.Motif.Worker.Store.AssessmentRepository(database).Record(new SIL.Motif.Worker.Store.NewAssessmentRecord(
                "a1", null, null, "pangloss", "Coverage", "{\"words\":\"all\"}", "sha256:scope",
                new SIL.Motif.Host.Assess.AssessmentSubject.Words(Selection.Create("s", ["stopped", "fine"]), "whitespace", "1"),
                System.Text.Json.JsonSerializer.Serialize(token, SIL.Motif.Contract.MotifJson.CreateOptions()), "sha256:o", "sha256:s", "sha256:g", "f", "p", 0,
                new SIL.Motif.Worker.Store.AssessmentRecordMaterial.Words(words)));

            var budgets = SIL.Motif.Commands.Affected.AffectedRunner.BaselineBudgetOf(database, token, null);

            Assert.Equal("budget:baseline-cap", budgets["stopped"].Reason);
            Assert.Null(budgets["fine"].Reason);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public void EachOperationOfAMergedEnvironmentQueryCountsTheWordsOfTheMergedQuery()
    {
        using var cache = pristine.NewScratch();
        var environments = new List<IPhEnvironment>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var allomorph = (IMoStemAllomorph)cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId).LexemeFormOA;
            for (var index = 0; index < 2; index++)
            {
                var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
                cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
                allomorph.PhoneEnvRC.Add(environment);
                environments.Add(environment);
            }
        });
        var marks = AffectedMarks.Compute([.. environments.Select(environment => new OperationEnvelope(CanonicalId.Mint("op/"),
            "grammar/phEnvironment/setStringRepresentation", target: CanonicalId.FromGuid(environment.Guid),
            after: JsonSerializer.SerializeToElement(new { ws = "x", text = "/ a _" })))], cache, cache);
        var name = marks.Queries.Single().Name;
        Assert.EndsWith("/environments", name, StringComparison.Ordinal);
        var screen = Run(words: [new MarkedWord("a", "maybe", [name], null), new MarkedWord("b", "maybe", [name], null), new MarkedWord("c", "no", [], null)]);

        var set = AffectedSet.Compute(Words("a", "b", "c"), marks, screen);

        Assert.Equal(2, set.Operations.Count);
        Assert.All(set.Operations, operation => Assert.Equal(2, operation.Words));
    }

    [Fact]
    public void ARefusedQueryOnEitherSideMakesTheWholeCorpusTheSetAndNamesTheQuery()
    {
        var marks = Marked(out var name);
        var screen = Run(fallbacks: [new MarkedFallback(name, "after", "mark.unfollowable.phon-rule")],
            words: [new MarkedWord("a", "no", [], null)]);

        var set = AffectedSet.Compute(Words("a", "b"), marks, screen);

        Assert.Equal("query-refused", set.WholeCorpusReason);
        Assert.Equal(["a", "b"], set.Rows.Select(row => row.Form));
        Assert.Equal(name, Assert.Single(set.Fallbacks).Query);
    }

    [Theory]
    [InlineData("mark.unfollowable.category")]
    [InlineData("mark.unfollowable.template-structure")]
    [InlineData("mark.unfollowable.stratum")]
    [InlineData("mark.unfollowable.alphabet")]
    public void AnObjectKindTheScreenCannotFollowMakesTheWholeCorpusTheSet(string code)
    {
        var marks = Marked(out var name);
        var screen = Run(fallbacks: [new MarkedFallback(name, "before", code)], words: [new MarkedWord("a", "no", [], null)]);

        var set = AffectedSet.Compute(Words("a", "b"), marks, screen);

        Assert.Equal("query-refused", set.WholeCorpusReason);
        Assert.Equal(["a", "b"], set.Rows.Select(row => row.Form));
    }

    [Fact]
    public void AGrammarTheScreenAnswersUndecidedForEveryWordPutsEveryWordInTheSet()
    {
        var marks = Marked(out _);
        var screen = Run(words: [new MarkedWord("a", "undecided", [], "construct.ad-hoc-rule"), new MarkedWord("b", "undecided", [], "construct.ad-hoc-rule")]);

        var set = AffectedSet.Compute(Words("a", "b"), marks, screen);

        Assert.Equal(["a", "b"], set.Rows.Select(row => row.Form));
        Assert.All(set.Rows, row => Assert.Equal("undecided:construct.ad-hoc-rule", row.Fallback));
    }

    [Fact]
    public void ANonHeadRestrictionRefusalMakesTheOperationUnmarkableWithThatCode()
    {
        var marks = Marked(out var name);
        var screen = Run(fallbacks: [new MarkedFallback(name, "after", AffectedFallbacks.NonHeadRestriction)]);

        var operation = Assert.Single(AffectedSet.Compute(Words("a"), marks, screen).Operations);

        Assert.Equal("unmarkable", operation.Disposition);
        Assert.Equal("mark.unfollowable.non-head-restriction", operation.Reason);
    }

    [Fact]
    public void ARefusedBuildMakesTheWholeCorpusTheSetWithTheBuildsReason()
    {
        var set = AffectedSet.Compute(Words("a", "b"), Marked(out _), Run(whole: "build-refused:construct.unsupported"));
        Assert.Equal("build-refused:construct.unsupported", set.WholeCorpusReason);
        Assert.All(set.Rows, row => Assert.Equal("build-refused:construct.unsupported", row.Fallback));
    }

    [Fact]
    public void AnUnmarkableOperationMakesTheWholeCorpusTheSetWhateverTheScreenSaid()
    {
        var marks = Unmarkable();
        var op = Assert.Single(marks.Unmarkable);
        var set = AffectedSet.Compute(Words("a", "b"), marks, Run(words: [new MarkedWord("a", "no", [], null)]));
        Assert.Equal("unmarkable:newgroup/newClass/setSomething", set.WholeCorpusReason);
        Assert.Equal(op.OperationId, set.WholeCorpusOperationId);
        Assert.Equal(op.Reason, set.WholeCorpusDetail);
        Assert.Equal(2, set.Rows.Count);
    }

    [Fact]
    public void FlippingTheNoDefaultCompoundingSettingMakesTheWholeCorpusTheSetWithAnUnmarkableCode()
    {
        using var cache = pristine.NewScratch();
        var opId = CanonicalId.Mint("op/");
        var marks = AffectedMarks.Compute([new OperationEnvelope(opId, "grammar/moMorphData/setNoDefaultCompounding",
            target: CanonicalId.FromGuid(cache.LangProject.MorphologicalDataOA.Guid), after: JsonSerializer.SerializeToElement(new { value = true }))], cache, cache);

        var set = AffectedSet.Compute(Words("a", "b"), marks, Run(words: [new MarkedWord("a", "no", [], null)]));

        Assert.Equal("unmarkable:grammar/moMorphData/setNoDefaultCompounding", set.WholeCorpusReason);
        Assert.Equal(opId.Value, set.WholeCorpusOperationId);
        Assert.NotEmpty(set.WholeCorpusDetail!);
        Assert.All(set.Rows, row => Assert.Equal("unmarkable:grammar/moMorphData/setNoDefaultCompounding", row.Fallback));
        Assert.Equal(2, set.Rows.Count);
    }

    [Fact]
    public void TheDigestIsTheStatedHashOfTheRowsFormsSoTheRowsOfAnOutFileCanBeRehashed()
    {
        var set = AffectedSet.Compute(Words("zi", "ka"), Marked(out _), Run(whole: "screen-unavailable"));
        var expected = "sha256:" + Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes("ka\nzi\n"))).ToLowerInvariant();
        Assert.Equal(expected, AffectedSet.Digest(set.Rows.Select(row => row.Form)));
        Assert.Equal(expected, AffectedSet.Digest(["zi", "ka"]));
    }
}
