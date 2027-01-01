using SIL.Motif.Contract.Commands;
using SIL.Motif.Commands;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Commands.Review.SyntheticTrialPublish;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>The short page of a Trial: decisions first, then the changes by kind, on one screen.</summary>
public sealed class TrialPageTests
{
    private static readonly string NoProject = MachineScope.UniqueScratch("motif-no-project-") + ".fwdata";

    private static ParseAnalysis[] Two => [Reading(1, 1), Reading(1, 2)];

    private static readonly AlertRead NoAlerts = new(new ReadingAlertTable.Result(
        new ReadingAlerts(new ReadingAlertSummary(0, 0, new Dictionary<string, long>(), 0, 0, 0, 0.01), []),
        new Dictionary<string, string>()), null);

    private static JsonObject Page(ReportView report, AlertRead? alerts = null, int limit = 5) => TrialPage.Of(NoProject,
        new AvailableTrialResult(report with { Freshness = new Freshness(FreshnessRelation.Current, []) }),
        alerts ?? NoAlerts, Verdict(report), TestActors.Person, limit: limit)!;

    // A held report comes with the answer apply would give it, a gate refusal.
    private static ApplyVerdict.Answer Verdict(ReportView report) => new(
        report.Gate?.State is null or TrialGateState.Green && report.Gate?.Holds is not { Count: > 0 } ? null
            : new Refusal(RefusalCodes.ApplyTrialGate, FailureReason.Refused, "The Trial's gate holds."));

    private static Task<Published> Mixed(int copies, int words) => RunAsync(words,
        i => i >= 6 * copies ? [Reading(1, 1)] : (i % 6) switch
        {
            0 => Two,
            1 => [Reading(2, 1), Reading(2, 1, allomorph: 1)],
            2 => [Reading(3, 1), Reading(4, 1)],
            3 => [Reading(5, 1)],
            4 => [],
            _ => [Reading(6, 1)],
        },
        i => i >= 6 * copies ? null : (i % 6) switch
        {
            0 => [Reading(1, 1)],
            1 => [Reading(2, 1)],
            2 => [Reading(3, 1)],
            3 => [],
            4 => [Reading(7, 1)],
            _ => [Reading(6, 1), Reading(8, 1)],
        });

    [Fact]
    public async Task EachChangedWordIsCountedOnceByWhatHappenedToItsReadings()
    {
        var published = await Mixed(copies: 1, words: 8);

        var kinds = published.Report.ChangeFacts!.Kinds.ToDictionary(kind => kind.Kind, kind => kind.Group.Words);
        Assert.Equal(new Dictionary<TrialChangeKind, long>
        {
            [TrialChangeKind.CannotBeRead] = 1, [TrialChangeKind.ReadingGone] = 1, [TrialChangeKind.AnotherMeaning] = 1,
            [TrialChangeKind.DuplicateGone] = 1, [TrialChangeKind.SecondReadingAdded] = 1, [TrialChangeKind.NowRead] = 1,
        }, kinds);
        Assert.All(published.Report.ChangeFacts.Kinds, kind => Assert.Null(kind.Group.Uses));
        Assert.Contains("lost-reading/same-parts-another-meaning", published.Causes);
        Assert.Contains("lost-reading/duplicate-gone", published.Causes);
        Assert.Contains("lost-reading/reading-gone", published.Causes);
    }

    [Fact]
    public async Task ALostWordIsADecisionWithItsAnswersAndCommands()
    {
        var page = Page((await Mixed(copies: 1, words: 8)).Report);

        Assert.Equal("2 decisions for you.", (string)page["heading"]!);
        var decision = page["decisions"]!.AsArray()[0]!;
        Assert.StartsWith("1 word can no longer be read,", (string)decision["ask"]!);
        Assert.Contains("\"word3\" (uses unknown", (string)decision["ask"]!);
        var commands = decision["answers"]!.AsArray().Select(answer => (string)answer!["command"]!).ToArray();
        Assert.Contains("--expect-loss <file>", commands[0]);
        Assert.StartsWith("motif reject --proposal ", commands[1]);
        Assert.StartsWith("motif proposal comment add ", commands[2]);
    }

    [Fact]
    public async Task AChangeThatOnlyGainsNeedsNothingAndAUnknownUseCountIsNeverZero()
    {
        var page = Page((await RunAsync(5, _ => [], i => i < 2 ? [Reading(7, 1)] : null)).Report);

        var text = string.Join("\n", TrialPage.Lines(page));
        Assert.StartsWith("Nothing needs you.", text);
        Assert.Contains("2 words can now be read (uses unknown).", text);
        Assert.DoesNotContain("0 uses", text);
        Assert.Contains("How often some words are used is not known", text);
    }

    [Fact]
    public async Task ARegressionAlertNothingElseSpeaksForIsAQuestion()
    {
        var report = (await RunAsync(5, _ => [], i => i < 2 ? [Reading(7, 1)] : null)).Report;
        AlertRead Raised(params ReadingAlert[] rows) =>
            new(NoAlerts.Result! with { Alerts = new ReadingAlerts(NoAlerts.Result.Alerts.Summary, rows) }, null);

        var page = Page(report, Raised(new ReadingAlert("word0", "change", "group", ReadingAlertKinds.DisapprovedGained)));

        Assert.Equal("One decision for you.", (string)page["heading"]!);
        Assert.Contains("\"word0\"", (string)page["decisions"]![0]!["ask"]!);
        Assert.Equal("Nothing needs you.", (string)Page(report, Raised())["heading"]!);
    }

    [Fact]
    public async Task ReadingThePageCostsTheSameForALongerWordList()
    {
        var small = Cost((await Mixed(copies: 8, words: 100)).Report);
        var large = Cost((await Mixed(copies: 8, words: 400)).Report);

        Assert.True(small == large,
            $"trial page read: {small} for 100 words, {large} for 400; the page reads only what it names, so they must " +
            "be equal. Look in TrialPage.Build.");
        Assert.True(small.Writes == 1 && small.Readings <= 40, $"trial page read: {small}. Look in TrialPage.Writer.");

        static (int Writes, int Readings, int Opens, int Alerts) Cost(ReportView report)
        {
            var work = new TrialPage.Work();
            TrialPage.Counted.Value = work;
            Page(report);
            TrialPage.Counted.Value = null;
            return (work.Writes, work.ReadingsNamed, work.BaselineOpens, work.AlertRows);
        }
    }

    [Fact]
    public async Task EveryCauseOfLostReadingsGoesInOneFile()
    {
        var report = (await RunAsync(6, i => [Reading(1, 1), Reading(2 + i % 2, 1)], _ => [Reading(1, 1)])).Report;
        TrialLostCause Cause(string word) => new(word, 1, [word], 1, null);
        report = report with
        {
            Gate = report.Gate! with
            {
                State = TrialGateState.Loss,
                Holds = [new TrialHold(TrialHoldKind.LostGoldReadings, 2, ["word0", "word1"], "Declare them.", null)],
            },
            Losses = report.Losses! with { LostGoldReadings = [Cause("word0"), Cause("word1")] },
        };

        var decision = Assert.Single(Page(report)["decisions"]!.AsArray())!;

        Assert.Contains("word<TAB>why", (string)decision["ask"]!);
        Assert.Single(decision["answers"]!.AsArray(),
            answer => ((string)answer!["command"]!).Contains("--expect-lost-reading"));
    }

    [Fact]
    public void AWordOfAnotherWritingSystemHasUnknownUsesNotNone()
    {
        var counter = new SIL.Motif.Worker.Runtime.Review.TrialChangeCounter(
            new Dictionary<string, long> { ["a"] = 2 }, EntryMergeMap.Empty, "main");
        var side = ReviewCaseSideFacts.NotMeasured with { Completion = Completion.Complete };
        counter.Add(new ReviewCaseDelta("c", "k", "other", "second", false, false, false, [], [], [], [])
            { Before = side, After = side }, null, null);

        var facts = counter.Facts([], [(TrialHoldKind.LostWords, ["a", "other"]), (TrialHoldKind.OpenWords, ["a"])]);

        Assert.Null(facts.Questions[0].Group.Uses);
        Assert.Null(facts.Questions[0].Group.Top.Single(word => word.Word == "other").Uses);
        Assert.Equal(2, facts.Questions[1].Group.Uses);
    }

    [Fact]
    public async Task AReportSavedWithoutTheCountsOpensAndSaysSo()
    {
        var report = (await Mixed(copies: 1, words: 8)).Report with { ChangeFacts = null };

        var text = string.Join("\n", TrialPage.Lines(Page(report)));

        Assert.Contains("was not counted in this saved report", text);
        Assert.Contains("1 word can no longer be read", text);
    }

    [Fact]
    public async Task ThePageStaysOnOneScreenAndItsFactsDoNotGrowWithTheList()
    {
        var small = await Mixed(copies: 8, words: 100);
        var large = await Mixed(copies: 8, words: 400);
        var bigger = await Mixed(copies: 60, words: 400);

        Assert.True(Lines(small) == Lines(large) && Lines(bigger) <= 25,
            $"trial page: {Lines(small)} lines for 100 words, {Lines(large)} for 400, {Lines(bigger)} for 360 changed " +
            "words; a longer list adds none and none may pass 25. Look in TrialPage.Of.");
        Assert.True(small.Work.Rows == large.Work.Rows && small.Work.Statements == large.Work.Statements,
            $"report-publish: {small.Work.Rows} rows and {small.Work.Statements} statements for 100 words, " +
            $"{large.Work.Rows} and {large.Work.Statements} for 400; they must be equal.");
        Assert.All(bigger.Report.ChangeFacts!.Kinds, kind =>
            Assert.True(kind.Group.Top.Count <= TrialChangeFacts.WordsKept,
                $"{kind.Kind} keeps {kind.Group.Top.Count} words. Look in TrialChangeCounter.Group."));

        static int Lines(Published published) => TrialPage.Lines(Page(published.Report)).Count();
    }

    [Fact]
    public async Task EveryQuestionIsEitherPrintedOrOneNamedCommandAway()
    {
        var report = (await Mixed(copies: 8, words: 100)).Report;
        TrialHold Hold(TrialHoldKind kind) => new(kind, 2, ["a", "b"], "Run it again.", null);
        report = report with
        {
            Gate = report.Gate! with
            {
                Holds = [.. report.Gate!.Holds!, Hold(TrialHoldKind.OpenWords), Hold(TrialHoldKind.ParserWork),
                    Hold(TrialHoldKind.MaxWords)],
            },
        };

        var page = Page(report);
        var whole = Page(report, limit: 200);

        var questions = whole["decisions"]!.AsArray().Count;
        Assert.Equal(questions + " decisions for you.", (string)page["heading"]!);
        Assert.Null(whole["moreDecisions"]);
        Assert.StartsWith("And " + (questions - 3) + " more questions: motif proposal trial --project <fwdata> ",
            (string)page["moreDecisions"]!);
        Assert.EndsWith(" --limit 200", (string)page["moreDecisions"]!);
        Assert.InRange(TrialPage.Lines(page).Count(), 1, 25);
    }

    [Fact]
    public async Task AHeldTrialNeverSaysThatNothingNeedsYou()
    {
        var report = (await RunAsync(5, _ => [], i => i < 2 ? [Reading(7, 1)] : null)).Report;
        report = report with
        {
            Gate = report.Gate! with { State = TrialGateState.Unmeasured, Reason = "Held for a reason.", Holds = [] },
        };

        Assert.Equal("One decision for you.", (string)Page(report)["heading"]!);
    }

    [Fact]
    public async Task AWordAPersonApprovedIsNotOfferedAsAMisprintFirst()
    {
        var report = (await Mixed(copies: 1, words: 8)).Report;
        var plain = Page(report)["decisions"]![0]!["answers"]![0]!;
        Assert.Equal("Misprints: accept that they are no longer read", (string)plain["say"]!);

        report = report with
        {
            Losses = report.Losses! with { NewApprovedLossWords = [.. report.Gate!.UnexpectedLosses] },
        };
        var approved = Page(report)["decisions"]![0]!;

        Assert.Contains("A person approved a reading of 1 of them.", (string)approved["ask"]!);
        Assert.Equal("Real words: send the change back", (string)approved["answers"]![0]!["say"]!);
    }

    [Fact]
    public void UsesAreTheRunningWordsAndOrderTheWordsNamed()
    {
        var uses = new Dictionary<string, long> { ["b"] = 9, ["a"] = 2 };
        var counter = new SIL.Motif.Worker.Runtime.Review.TrialChangeCounter(uses, EntryMergeMap.Empty);

        var facts = counter.Facts([], [(TrialHoldKind.LostWords, ["a", "b", "c"])]);

        var group = Assert.Single(facts.Questions).Group;
        Assert.Equal(11, group.Uses);
        Assert.Equal(["b", "a", "c"], group.Top.Select(word => word.Word));
        Assert.Equal(0, group.Top[2].Uses);
    }

    [Fact]
    public async Task StaleAndDanglingPatternLinksOfferCommandsTheAskerCanRun()
    {
        var report = (await RunAsync(4, _ => [Reading(1, 1)], _ => [Reading(1, 1)])).Report;
        var stale = new ApplyVerdict.Answer(new SIL.Motif.Contract.Commands.Refusal(
            SIL.Motif.Contract.Commands.RefusalCodes.ApplyStaleLinks, FailureReason.Refused, "Stale."));
        var dangling = new ApplyVerdict.Answer(new SIL.Motif.Contract.Commands.Refusal(
            SIL.Motif.Contract.Commands.RefusalCodes.ApplyDanglingLinks, FailureReason.Refused, "Dangling.",
            new Dictionary<string, string> { ["pattern"] = "pat123" }));

        var stalePerson = TrialPage.Of(NoProject, new AvailableTrialResult(report), NoAlerts, stale, TestActors.Person)!;
        var stalePersonCommands = stalePerson["decisions"]![0]!["answers"]!.AsArray()
            .Select(item => (string)item!["command"]!).ToArray();
        Assert.Contains(stalePersonCommands, command => command.StartsWith("motif guide reaffirm ", StringComparison.Ordinal));
        Assert.Contains(stalePersonCommands, command => command.StartsWith("motif reject --proposal ", StringComparison.Ordinal));
        Assert.DoesNotContain(stalePersonCommands, command => command.StartsWith("motif reopen ", StringComparison.Ordinal));

        var staleAgent = TrialPage.Of(NoProject, new AvailableTrialResult(report), NoAlerts, stale, TestActors.Agent)!;
        var staleAgentCommands = staleAgent["decisions"]![0]!["answers"]!.AsArray()
            .Select(item => (string)item!["command"]!).ToArray();
        Assert.Contains(staleAgentCommands, command => command.StartsWith("motif reopen --proposal ", StringComparison.Ordinal));

        var danglingPage = TrialPage.Of(NoProject, new AvailableTrialResult(report), NoAlerts, dangling, TestActors.Person)!;
        var danglingCommands = danglingPage["decisions"]![0]!["answers"]!.AsArray()
            .Select(item => (string)item!["command"]!).ToArray();
        Assert.Contains(danglingCommands, command =>
            command.StartsWith("motif guide pattern retire pat123 --project ", StringComparison.Ordinal));
    }
}
