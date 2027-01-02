using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Contract.Review;

/// <summary>The exact state and reason text of the gate, for every kind of hold alone and in combination.</summary>
public sealed class TrialGateReasonTextTests
{
    private const string Golden = "trial-gate-reasons.txt";

    private sealed record Facts(ReportView Report, TrialGateEvaluation.GateWords Words, string[] Expected);

    private static readonly (string Name, Func<Facts, Facts> Add)[] Holds =
    [
        ("lost", f => f with { Words = f.Words with { LostWords = ["gone"] } }),
        ("lost-expected", f => f with { Words = f.Words with { LostWords = ["gone"] }, Expected = ["gone"] }),
        ("unnamed-lost", f => Summary(f, s => s with { Flags = [new FlagFact(ReviewFlagId.NewWordFailures, "lost", 3, null, EvidenceState.Complete, [], [], new ParserWorkChange())] })),
        ("no-text", f => Affected(f, a => a with { UniverseWords = 0 })),
        ("no-row", f => Affected(f, a => a with { NoBaselineRow = 2 })),
        ("max-words", f => Affected(f, a => a with { MaxWords = new SIL.Motif.Contract.Assess.MaxWordsReport("5", 7, 5, 4, 9, 0, true) })),
        ("no-words", f => Summary(f, s => s with { Wordforms = s.Wordforms with { Requested = 0 } })),
        ("not-measured", f => Summary(f, s => s with { Incomplete = s.Incomplete with { After = s.Incomplete.After with { NotMeasured = 2 } } })),
        ("interrupted", f => Summary(f, s => s with
        {
            Incomplete = s.Incomplete with { RunInterruptions = [new RunInterruption("run", "crash", Side.After, "d", 1, null)] },
        })),
        ("changed-canary", f => f with { Words = f.Words with { ChangedCanaryWords = ["g", "f", "e", "d", "c", "b", "a"] } }),
        ("stopped", f => f with { Words = f.Words with { StoppedWords = [.. Enumerable.Range(10, 25).Select(i => "s" + i)] } }),
        ("stopped-budget", f => f with
        {
            Words = f.Words with { StoppedWords = ["budget"] },
            Report = f.Report with { StoppedWords = [new TrialStoppedWord("c", "budget", Side.After, ["work-limit"], [])] },
        }),
        ("stopped-unlisted", f => Summary(f with { Words = f.Words with { StoppedWords = null } },
            s => s with { Incomplete = s.Incomplete with { After = s.Incomplete.After with { Stopped = 3 } } })),
        ("uncomparable", f => f with { Words = f.Words with { UncomparableCanaryWords = ["u"] } }),
        ("held", f => f with { Report = f.Report with { HeldWords = [.. Enumerable.Range(10, 25).Select(i => "h" + i)] } }),
        ("unidentified", f => Limit(f, TrialGateEvaluation.HoldIdentityUnavailable,
            TrialGateEvaluation.IdentityUnavailableReason(["i"]), ["i"])),
        ("lost-reading", f => f with
        {
            Words = f.Words with { LostReadingWords = ["r", "s"] },
            Report = f.Report with
            {
                Losses = new TrialLosses([], [], [])
                {
                    LostGoldReadings =
                    [
                        new TrialLostCause("@allomorph:a1", 2, ["r", "s"], 1, null),
                        new TrialLostCause("@msa:m1", 1, ["r"], 0, "meant"),
                    ],
                },
            },
        }),
        ("policy", f => f with { Words = f.Words with { PolicyReason = "The project's declared gain gate holds this Trial." } }),
        ("policy-fresh", f => f with { Words = f.Words with { PolicyReason = "A set is wrong, then run a fresh Trial." } }),
        ("unjudged", f => f with { Words = f.Words with { UnjudgedOpenWords = ["slow"] } }),
        ("open", f => f with { Report = f.Report with { OpenWords = ["silent"] } }),
        ("doubled", f => f with { Report = f.Report with { DoubledWords = ["twice"] } }),
        ("split-listed", f => f with { Report = f.Report with { SplitListedWords = ["compound"] } }),
        ("work", f => Summary(f, s => s with
        {
            ParserWork = new ParserWorkChange
            {
                WorkBefore = 10, WorkAfter = 30, WordsCompared = 2, Ratio = 3, OverLimit = true,
                LargestIncreases = [new ParserWorkWord("w", 1, 9)],
            },
        })),
    ];

    private static readonly string[] Combinations =
    [
        "lost open held doubled changed-canary no-row",
        "no-text changed-canary uncomparable unjudged policy",
        "policy-fresh unjudged lost-reading",
        "no-words not-measured interrupted stopped",
        "stopped-budget stopped uncomparable held unidentified lost-reading policy unjudged open doubled work",
        string.Join(' ', Holds.Select(hold => hold.Name)),
    ];

    [Fact]
    public void EveryKindAndTheMainCombinationsKeepTheirExactText()
    {
        var text = new StringBuilder();
        foreach (var name in Holds.Select(hold => hold.Name).Prepend("").Concat(Combinations))
            text.Append(Line(name));

        var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", Golden)).ReplaceLineEndings("\n");
        Assert.Equal(expected, text.ToString());
    }

    [Fact]
    public void EveryPairOfKindsKeepsItsExactText()
    {
        var text = new StringBuilder();
        foreach (var first in Holds)
            foreach (var second in Holds)
                text.Append(Line(first.Name + " " + second.Name));

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        // An assertion on the two strings would cut both off before the end.
        Assert.True(hash == "f2f47a0591a243a001e97ba01b9fcc4eefbedaa81f662df69d7ce6bc0ec61ac5",
            "The pair texts now hash to " + hash);
    }

    [Fact]
    public void TheTypedHoldsAnswerAsTheReasonOfAReportSavedWithoutThemDoes()
    {
        foreach (var first in Holds)
            foreach (var second in Holds)
            {
                var gate = Gate(first.Name + " " + second.Name);
                var saved = gate with { Holds = null, ReasonEndsWithRemedy = null };
                var names = first.Name + " " + second.Name;

                Assert.True((gate.State == TrialGateState.Green) == (gate.Holds!.Count == 0), names);
                Assert.True(TrialGateEvaluation.HoldsOnMeasurement(saved) == TrialGateEvaluation.HoldsOnMeasurement(gate), names);
                Assert.True(TrialGateEvaluation.HoldsOnUnjudgedOpenWords(saved) ==
                    TrialGateEvaluation.HoldsOnUnjudgedOpenWords(gate), names);
                Assert.True(TrialGateEvaluation.ReasonGivesItsRemedy(saved) == TrialGateEvaluation.ReasonGivesItsRemedy(gate), names);
            }
    }

    [Fact]
    public void EveryKindTheReportCanHaveIsTypedWithItsCountAndASampleOfWords()
    {
        var gate = Gate(string.Join(' ', Holds.Select(hold => hold.Name).Where(name => name is not ("lost" or "lost-expected" or "no-words" or "lost-reading"))));
        var held = gate.Holds!.Single(hold => hold.Kind == TrialHoldKind.HeldWords);

        Assert.Equal(Enum.GetValues<TrialHoldKind>().Except(
                [TrialHoldKind.LostWords, TrialHoldKind.NoMeasuredWords, TrialHoldKind.StoppedWords, TrialHoldKind.DroppedGrammar,
                    TrialHoldKind.UncheckedGrammar, TrialHoldKind.LostGoldReadings]),
            gate.Holds!.Select(hold => hold.Kind).Order());
        Assert.Equal(25, held.Count);
        Assert.Equal(TrialGateEvaluation.MaxNamedHeldWords, held.Words.Count);
        Assert.Equal("--expect-gold-doubled", held.Waiver);
        Assert.Equal(TrialHoldKind.LostWords, Assert.Single(Gate("lost").Holds!).Kind);
        Assert.Equal(TrialHoldKind.NoMeasuredWords, Assert.Single(Gate("no-words").Holds!).Kind);
        // A report that judges lost readings names its losses, so this kind never sits beside unnamed lost words.
        var lostReading = Assert.Single(Gate("lost-reading").Holds!);
        Assert.Equal((TrialHoldKind.LostGoldReadings, "--expect-lost-reading"), (lostReading.Kind, lostReading.Waiver));
        var splitListed = Assert.Single(Gate("split-listed").Holds!);
        Assert.Equal((TrialHoldKind.SplitListedWords, "--expect-split-listed"), (splitListed.Kind, splitListed.Waiver));
        Assert.Equal("--expect-capped", Assert.Single(Gate("stopped-budget").Holds!).Waiver);
        Assert.Null(Assert.Single(Gate("stopped").Holds!).Waiver);
    }

    [Fact]
    public void IsHeldForReviewSeparatesMeasuredReviewHoldsFromUnmeasuredHolds()
    {
        HashSet<TrialHoldKind> reviewKinds =
        [
            TrialHoldKind.LostGoldReadings,
            TrialHoldKind.HeldWords,
            TrialHoldKind.DoubledWords,
            TrialHoldKind.SplitListedWords,
            TrialHoldKind.OpenWords,
            TrialHoldKind.ParserWork,
        ];

        foreach (var kind in Enum.GetValues<TrialHoldKind>())
        {
            var gate = new TrialGate(
                kind == TrialHoldKind.LostWords ? TrialGateState.Loss
                : kind == TrialHoldKind.DroppedGrammar ? TrialGateState.DroppedGrammar
                : TrialGateState.Unmeasured,
                "Holds: test.", 0, [], [], [])
            {
                Holds = [new TrialHold(kind, 1, [], "remedy", null)],
            };
            Assert.Equal(reviewKinds.Contains(kind), TrialGateEvaluation.IsHeldForReview(gate));
        }

        Assert.False(TrialGateEvaluation.IsHeldForReview(
            new TrialGate(TrialGateState.Unmeasured, "Holds: legacy.", 0, [], [], [])));
        Assert.False(TrialGateEvaluation.IsHeldForReview(
            new TrialGate(TrialGateState.Green, null, 0, [], [], []) { Holds = [] }));
        Assert.False(TrialGateEvaluation.IsHeldForReview(
            new TrialGate(TrialGateState.Unmeasured, "Holds: both.", 0, [], [], [])
            {
                Holds =
                [
                    new TrialHold(TrialHoldKind.HeldWords, 1, [], "remedy", null),
                    new TrialHold(TrialHoldKind.StoppedWords, 1, [], "remedy", null),
                ],
            }));
    }

    [Fact]
    public void AGateSavedWithoutTypedHoldsReadsAndWritesWithoutThem()
    {
        const string Saved = """{"state":"unmeasured","reason":"Holds: x.","lostWords":0,"expectedLosses":[],"unexpectedLosses":[],"stoppedWords":[]}""";

        var gate = JsonSerializer.Deserialize<TrialGate>(Saved, ReviewJson.Options)!;

        Assert.Null(gate.Holds);
        Assert.Equal(Saved, JsonSerializer.Serialize(gate, ReviewJson.Options));
        var typed = Gate("open lost");
        var round = JsonSerializer.Deserialize<TrialGate>(JsonSerializer.Serialize(typed, ReviewJson.Options), ReviewJson.Options)!;
        Assert.Equal(typed.Holds!.Select(hold => hold.Kind), round.Holds!.Select(hold => hold.Kind));
    }

    [Fact]
    public void AHoldAddedToAGateLeadsItsListAndOnlyAGateThatSavedItsHoldsKeepsAList()
    {
        var added = new TrialHold(TrialHoldKind.UncheckedGrammar, 1, [], "Run a fresh Trial.", null);
        var held = Gate("open");

        var typed = TrialGateEvaluation.AlsoHolds(held, added, "Detail.");
        var saved = TrialGateEvaluation.AlsoHolds(held with { Holds = null, ReasonEndsWithRemedy = null }, added, "Detail.");
        var green = TrialGateEvaluation.AlsoHolds(Gate(""), added, "Detail.");

        const string Entry = "1 grammar that was not checked (report.droppedGrammar)";
        Assert.Equal("Holds: " + Entry + "; " + held.Reason!["Holds: ".Length..] + " Detail.", typed.Reason);
        Assert.Equal(typed.Reason, saved.Reason);
        Assert.Equal([TrialHoldKind.UncheckedGrammar, TrialHoldKind.OpenWords], typed.Holds!.Select(hold => hold.Kind));
        Assert.Null(saved.Holds);
        Assert.Equal("Holds: " + Entry + ". Detail.", green.Reason);
        Assert.Equal(TrialHoldKind.UncheckedGrammar, Assert.Single(green.Holds!).Kind);
    }

    [Fact]
    public void AStopAtTheCompoundDepthIsNeverAnsweredWithALargerLimit()
    {
        var facts = Build("stopped-budget");
        facts = facts with
        {
            Report = facts.Report with { StoppedWords = [new TrialStoppedWord("c", "budget", Side.After, ["compound-depth"], [])] },
        };

        var hold = Assert.Single(TrialGateEvaluation.GateOf(new AvailableTrialResult(facts.Report), facts.Expected, facts.Words)
            .Holds!, item => item.Kind == TrialHoldKind.StoppedWords);

        Assert.Contains("--expect-capped", hold.Remedy);
        Assert.Contains("compound depth", hold.Remedy);
        Assert.DoesNotContain("larger limit", hold.Remedy);
    }

    [Fact]
    public void AnOpenWordStoppedAtTheCompoundDepthIsNeverAnsweredWithALargerLimit()
    {
        var facts = Build("stopped-budget");
        facts = facts with
        {
            Report = facts.Report with { StoppedWords = [new TrialStoppedWord("c", "budget", Side.After, ["compound-depth"], [])] },
            Words = facts.Words with { UnjudgedOpenWords = ["budget"] },
        };

        var gate = TrialGateEvaluation.GateOf(new AvailableTrialResult(facts.Report), facts.Expected, facts.Words);

        Assert.Contains("compound depth", gate.Reason);
        Assert.DoesNotContain("larger limit", gate.Reason);
    }

    // The report keeps only the first stopped words, so the remedy comes from the gate's complete lists.
    [Theory]
    [InlineData(30)]
    [InlineData(5)]
    public void TheStoppedRemedyCountsDepthStopsTheReportDoesNotList(int atDepth)
    {
        var words = Enumerable.Range(0, 30).Select(number => "w" + number.ToString("D2")).ToArray();
        var facts = Build("stopped-budget");
        facts = facts with
        {
            Report = facts.Report with
            {
                StoppedWords = [.. words.Take(ReportView.StoppedWordsShown).Select(word =>
                    new TrialStoppedWord(word, word, Side.After, [atDepth == 30 ? "compound-depth" : "time-limit"], []))],
                StoppedWordsTotal = words.Length,
            },
            Words = facts.Words with
            {
                StoppedWords = words, DepthStoppedWords = words.TakeLast(atDepth).ToHashSet(), HasBudgetStop = true,
            },
        };

        var hold = Assert.Single(TrialGateEvaluation.GateOf(new AvailableTrialResult(facts.Report), facts.Expected, facts.Words)
            .Holds!, item => item.Kind == TrialHoldKind.StoppedWords);

        Assert.Contains("compound depth", hold.Remedy);
        Assert.Contains("--expect-capped", hold.Remedy);
        Assert.Equal(atDepth < 30, hold.Remedy.Contains("larger limit", StringComparison.Ordinal));
    }

    private static TrialGate Gate(string names)
    {
        var facts = Build(names);
        return TrialGateEvaluation.GateOf(new AvailableTrialResult(facts.Report), facts.Expected, facts.Words);
    }

    private static string Line(string names)
    {
        var gate = Gate(names);
        return $"[{names}] {gate.State.Name()}: {gate.Reason}\n";
    }

    private static Facts Build(string names)
    {
        var report = ReviewReportExpandedTests.CreateReport();
        report = report with
        {
            Affected = new TrialAffected("auto", "affected", 5, 5, "d", null, [], new TrialAffectedMarks(0, 0, 0),
                new TrialAffectedScreen("none needed", 0)),
            Limitations = [],
            Summary = report.Summary with
            {
                Flags = [],
                Wordforms = report.Summary.Wordforms with { Requested = 5 },
                Incomplete = report.Summary.Incomplete with
                {
                    RunInterruptions = [],
                    Before = report.Summary.Incomplete.Before with { NotMeasured = 0, Stopped = 0 },
                    After = report.Summary.Incomplete.After with { NotMeasured = 0, Stopped = 0 },
                },
            },
        };
        var facts = new Facts(report, new TrialGateEvaluation.GateWords([], []), []);
        foreach (var name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            facts = Holds.Single(hold => hold.Name == name).Add(facts);
        return facts;
    }

    private static Facts Summary(Facts facts, Func<ReviewSummary, ReviewSummary> change) =>
        facts with { Report = facts.Report with { Summary = change(facts.Report.Summary) } };

    private static Facts Affected(Facts facts, Func<TrialAffected, TrialAffected> change) =>
        facts with { Report = facts.Report with { Affected = change(facts.Report.Affected!) } };

    private static Facts Limit(Facts facts, string code, string text, string[] words) =>
        facts with { Report = facts.Report with { Limitations = [.. facts.Report.Limitations, new Limitation(code, [], text, words)] } };
}
