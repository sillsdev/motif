using System.Security.Cryptography;
using System.Text;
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
        ("replaced", f => Limit(f, TrialGateEvaluation.BaselineReplaced,
            TrialGateEvaluation.BaselineReplacedReason(["r"]), ["r"])),
        ("policy", f => f with { Words = f.Words with { PolicyReason = "The project's declared gain gate holds this Trial." } }),
        ("policy-fresh", f => f with { Words = f.Words with { PolicyReason = "A set is wrong, then run a fresh Trial." } }),
        ("unjudged", f => f with { Words = f.Words with { UnjudgedOpenWords = ["slow"] } }),
        ("open", f => f with { Report = f.Report with { OpenWords = ["silent"] } }),
        ("doubled", f => f with { Report = f.Report with { DoubledWords = ["twice"] } }),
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
        "policy-fresh unjudged replaced",
        "no-words not-measured interrupted stopped",
        "stopped-budget stopped uncomparable held unidentified replaced policy unjudged open doubled work",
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

        Assert.Equal("11158712c6ee0631681e4ca6a46c7b6abd55fc82a304bd67d02d27d86bb5a5be", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))));
    }

    private static string Line(string names)
    {
        var facts = Build(names);
        var gate = TrialGateEvaluation.GateOf(new AvailableTrialResult(facts.Report), facts.Expected, facts.Words);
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
