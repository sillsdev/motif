using SIL.Motif.Contract.Commands;
using SIL.Motif.Commands;
using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Commands.Review.SyntheticTrialPublish;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>The page says what stands in the way, names every changed word as what it is, and fits its answer.</summary>
public sealed class TrialPageTruthTests
{
    private static readonly string NoProject = MachineScope.UniqueScratch("motif-no-project-") + ".fwdata";

    private static Task<Published> OnlyGains() => RunAsync(5, _ => [], i => i < 2 ? [Reading(7, 1)] : null);

    private static ReportView Current(ReportView report) =>
        report with { Freshness = new Freshness(FreshnessRelation.Current, []) };

    private static JsonObject Summary(ReportView report)
    {
        var read = ProposalTrialReads.Summarize(NoProject, new AvailableTrialResult(report), TestActors.Person);
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return JsonNode.Parse(read.Value!.Json)!.AsObject();
    }

    private static string[] Asks(JsonObject summary) =>
        [.. summary["page"]!["decisions"]!.AsArray().Select(decision => (string)decision!["ask"]!)];

    private static string[] Commands(JsonObject summary) =>
        [.. summary["page"]!["decisions"]!.AsArray()
            .SelectMany(decision => decision!["answers"]!.AsArray()).Select(answer => (string)answer!["command"]!)];

    private static string Changes(JsonObject summary) =>
        string.Join("\n", summary["page"]!["changes"]!.AsArray().Select(line => (string)line!));

    [Fact]
    public async Task WordsApplyWouldRefuseAreAQuestion()
    {
        var report = Current((await OnlyGains()).Report) with { StoppedRefusedWords = 3, StoppedDeclarableWords = 3 };

        var refusal = new Refusal(RefusalCodes.ApplyNotReady, FailureReason.Refused, "3 words stopped.");
        var summary = new JsonObject
        {
            ["page"] = TrialPage.Of(NoProject, new AvailableTrialResult(report),
                new AlertRead(null, "not read here"), new(refusal), TestActors.Person),
        };

        Assert.NotEqual("Nothing needs you.", (string)summary["page"]!["heading"]!);
        Assert.Contains(Asks(summary), ask => ask.StartsWith("Apply will refuse", StringComparison.Ordinal));
        Assert.Contains(Commands(summary), command => command.Contains("--expect-capped <file>"));
    }

    [Fact]
    public async Task AnOutOfDateReportIsSaidFirst()
    {
        var report = (await OnlyGains()).Report with
        {
            Freshness = new Freshness(FreshnessRelation.Historical, ["baseline-changed", "proposal-changed"]),
        };

        var summary = Summary(report);

        Assert.StartsWith("This report is out of date: the project changed, the Proposal changed.", Asks(summary)[0]);
        Assert.StartsWith("motif trial --project <fwdata> ", Commands(summary)[0]);
    }

    [Fact]
    public async Task AlertsThatCannotBeReadAreNotNothing()
    {
        var summary = Summary(Current((await OnlyGains()).Report));

        Assert.NotEqual("Nothing needs you.", (string)summary["page"]!["heading"]!);
    }

    [Fact]
    public async Task WordsThatCannotBeSplitIntoSoundsAreCounted()
    {
        var report = (await RunAsync(5, _ => [Reading(1, 1)], i => i < 2 ? Unsegmented : null)).Report;

        var changes = Changes(Summary(report));

        Assert.StartsWith("2 words can no longer be split into the grammar's sounds", changes);
    }

    [Fact]
    public async Task UnfinishedWordsAreCounted()
    {
        var report = (await RunAsync(5, _ => [Reading(1, 1)], i => i < 2 ? Unfinished : null)).Report;

        var changes = Changes(Summary(report));

        Assert.StartsWith("2 words were not finished or not tested by the parser", changes);
        Assert.DoesNotContain("No word's readings changed", changes);
    }

    [Fact]
    public async Task AWordThatAlsoGainsAReadingIsNotOnlyADuplicate()
    {
        var published = await RunAsync(5,
            i => i == 0 ? [Reading(2, 1), Reading(2, 1, allomorph: 1)] : [Reading(1, 1)],
            i => i == 0 ? [Reading(2, 1), Reading(9, 1), Reading(9, 2)] : null);

        var changes = Changes(Summary(published.Report));

        Assert.StartsWith("1 word gains another reading", changes);
        Assert.DoesNotContain("duplicate", changes);
        Assert.Contains("lost-reading/duplicate-gone", published.Causes);
    }

    [Fact]
    public async Task ARefreshCountsAReportSavedByTheEarlierRule()
    {
        var published = await RunAsync(5, _ => [], i => i < 2 ? [Reading(7, 1)] : null,
            refreshedFromTheEarlierRule: true);

        Assert.NotNull(published.Report.ChangeFacts);
    }

    private static TrialHold Hold(TrialHoldKind kind, int count = 2) => new(kind, count, ["a", "b"], "Run it again.", null);

    private static ReportView Held(ReportView report, params TrialHold[] holds) => Current(report) with
    {
        Gate = report.Gate! with { State = TrialGateState.Loss, Reason = "Held.", Holds = holds },
    };

    [Fact]
    public async Task OneFileOfAKindHoldsEveryWordOfThatKind()
    {
        var report = Held((await OnlyGains()).Report, Hold(TrialHoldKind.HeldWords), Hold(TrialHoldKind.DoubledWords),
            Hold(TrialHoldKind.ParserWork));

        var commands = Commands(Summary(report));

        Assert.Single(commands, command => command.Contains("--expect-gold-doubled"));
        Assert.Contains(commands, command => command.EndsWith("--refresh-report --expect-work \"<reason>\""));
    }

    [Fact]
    public async Task AHoldWithNoCauseToAskAboutIsStillSaid()
    {
        var report = Held((await OnlyGains()).Report, Hold(TrialHoldKind.LostGoldReadings));

        Assert.Contains(Asks(Summary(report)), ask => ask.Contains("cannot be relied on"));
    }

    [Fact]
    public async Task WordsStoppedAtTheCompoundDepthAreCountedAndAdvisedAsTheGateDoes()
    {
        var published = (await OnlyGains()).Report;
        string[] stopped = ["word0", "word1"];
        var report = Current(published) with
        {
            StoppedWords = [.. stopped.Select(word =>
                new TrialStoppedWord(word, word, Side.After, [ParseEnding.Depth], []))],
        };
        var gate = TrialGateEvaluation.GateOf(new AvailableTrialResult(report), [],
            new TrialGateEvaluation.GateWords([], stopped)
            {
                DepthStoppedWords = stopped.ToHashSet(), HasBudgetStop = true,
            });
        var hold = Assert.Single(gate.Holds!, item => item.Kind == TrialHoldKind.StoppedWords);

        var summary = Summary(report with { Gate = gate });
        var ask = Assert.Single(Asks(summary), text => text.Contains("could not be finished", StringComparison.Ordinal));

        Assert.StartsWith(hold.Count + " words could not be finished", ask);
        Assert.Contains(ParseEnding.DepthWayOut, hold.Remedy);
        Assert.Contains(ParseEnding.DepthWayOut, ask);
        Assert.DoesNotContain("larger limit", summary["page"]!.ToJsonString());
    }

    [Theory]
    [InlineData(8)]
    [InlineData(24)]
    public async Task LongWordsAtEveryKindAndHoldStillGetAnAnswerThatFits(int letters)
    {
        var word = new string('\u0915', letters);
        TrialChangeWord Named(int i) => new(word + i, 12, [], []);
        var group = new TrialWordGroup(60, 500, [Named(0), Named(1), Named(2), Named(3), Named(4)]);
        TrialHold[] holds = [.. new[]
        {
            TrialHoldKind.LostWords, TrialHoldKind.HeldWords, TrialHoldKind.DoubledWords, TrialHoldKind.OpenWords,
            TrialHoldKind.StoppedWords,
        }.Select(kind => new TrialHold(kind, 60, [word], "Run it again.", null))];
        var report = Held((await OnlyGains()).Report, holds) with
        {
            ChangeFacts = new TrialChangeFacts(
                [.. Enum.GetValues<TrialChangeKind>().Select(kind => new TrialKindCount(kind, group, null))],
                [.. holds.Select(hold => new TrialQuestionWords(hold.Kind, group))]),
        };
        report = report with { Gate = report.Gate! with { Reason = new string('r', 900) } };

        var read = ProposalTrialReads.Summarize(NoProject, new AvailableTrialResult(report), TestActors.Person);
        var longList = ProposalTrialReads.Summarize(NoProject, new AvailableTrialResult(report), TestActors.Person, limit: 200);

        Assert.True(longList.Succeeded && Encoding.UTF8.GetByteCount(longList.Value!.Json) <= 8192,
            "trial page: a longer list must obey the same byte budget.");
        Assert.True(read.Succeeded, $"trial page: refused ({read.Refusal?.Message}); it must shorten instead.");
        var bytes = Encoding.UTF8.GetByteCount(read.Value!.Json);
        Assert.True(bytes <= 8192, $"trial page: the answer is {bytes} bytes, over 8192.");
        var page = JsonNode.Parse(read.Value.Json)!["page"]!.AsObject();
        Assert.Contains(word, page.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        Assert.InRange(TrialPage.Lines(page).Count(), 1, 25);
    }
}
