using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>A spelling judged in two writing systems is never held more leniently than in either one alone.</summary>
public sealed class SharedSpellingGateTests
{
    private const string Word = "subject";

    private sealed record Case(string Name, int[] Before, int[] After, bool Unmeasured = false, bool? PatternAccepts = null);

    private static readonly Case[] Cases =
    [
        new("unchanged", [1], [1]),
        new("gained", [], [3]),
        new("partial-loss", [1, 2], [1]),
        new("replaced", [1, 2], [1, 4]),
        new("changed", [1], [2]),
        new("lost", [1], []),
        new("doubled", [1], [1, 2]),
        new("doubled-pattern-accepted", [1], [1, 2], PatternAccepts: true),
        new("doubled-pattern-disapproved", [1], [1, 2], PatternAccepts: false),
        new("never-parsed", [], []),
        new("capped", [1], [1], Unmeasured: true),
        new("unresolved", [1], [1], Unmeasured: true),
    ];

    private static readonly string[][] Roles = [[], ["regression"], ["negative"], ["control"], ["regression", "negative"]];

    [Fact]
    public void NoPairOfWritingSystemsIsMoreLenientThanEitherAlone()
    {
        var lenient = new List<string>();
        foreach (var roles in Roles)
        foreach (var first in Cases)
        foreach (var second in Cases)
        foreach (var (mode, expectations) in Modes(roles))
        {
            var joined = Hold(roles, expectations(first, second), first, second);
            foreach (var alone in new[] { first, second })
            {
                var one = Hold(roles, expectations(alone, alone), alone);
                var context = $"[{string.Join('+', roles)}] {mode}: {first.Name} with {second.Name}, against {alone.Name}";
                if (joined.State == ReadingExpectationStates.Green && one.State != ReadingExpectationStates.Green)
                    lenient.Add($"{context}: green, but {one.State} alone");
                var missing = Blocking(one).Except(Blocking(joined)).ToArray();
                if (missing.Length > 0) lenient.Add($"{context}: lost {string.Join(", ", missing)}");
            }
        }

        Assert.True(lenient.Count == 0, $"{lenient.Count} lenient pairs:\n" + string.Join('\n', lenient.Take(20)));
    }

    [Fact]
    public void AStoppedNonWordInOneWritingSystemStillLeavesTheOthersManifestRowsChecked()
    {
        var expected = new TrialExpectations([], [ReadingManifestFormat.Row(Word, TrialReadingDeltaTests.Sig(9), 1)]);
        var stopped = new Case("stopped-non-word", [1], []);

        var result = Hold(["negative"], expected, new Case("unchanged", [], []), stopped);

        Assert.Equal(ReadingExpectationStates.Mismatch, result.State);
    }

    private static IEnumerable<string> Blocking(ReadingExpectationResult result) =>
        result.Sets.SelectMany(set => set.Findings).Where(finding => finding.Blocks).Select(finding => finding.Kind);

    // A manifest row names a word, so the manifests of a pair hold each row either writing system earns.
    private static IEnumerable<(string Name, Func<Case, Case, TrialExpectations> Expectations)> Modes(string[] roles)
    {
        yield return ("--max-doubled 0", (_, _) => new TrialExpectations(MaxDoubled: 0));
        yield return ("--max-doubled 5", (_, _) => new TrialExpectations(MaxDoubled: 5));
        yield return ("--max-doubled-frac 0", (_, _) => new TrialExpectations(MaxDoubledFrac: 0));
        yield return ("empty manifests", (_, _) => new TrialExpectations([], []));
        yield return ("own manifests", (first, second) =>
        {
            var union = Join([Deltas(roles, first), Deltas(roles, second)]);
            return new TrialExpectations(Rows(union, form => form.Retired), Rows(union, form => form.Added));
        });
    }

    private static string[] Rows(IReadOnlyList<ReadingDeltaForm> forms,
        Func<ReadingDeltaForm, IReadOnlyList<(SIL.Motif.Contract.HandAnalysis.ReadingSignature Signature, long Count)>> pick) =>
        [.. forms.SelectMany(form => pick(form).Select(item =>
            ReadingManifestFormat.Row(form.Word, item.Signature, item.Count)))];

    private static IReadOnlyList<ReadingDeltaForm> Join(IEnumerable<IReadOnlyList<ReadingDeltaForm>> sides) =>
        SharedSpelling.Join([.. sides.SelectMany(side => side)]);

    private static IReadOnlyList<ReadingDeltaForm> Deltas(string[] roles, Case item)
    {
        if (item.Unmeasured) return [];
        ReadingCopy[] Copies(int[] numbers) =>
            [.. numbers.Select(number => TrialReadingDeltaTests.Sig(number)).Select(signature => new ReadingCopy(signature.Id, signature))];
        var forms = ReadingDeltaBuilder.MarkCompetingParses(
            ReadingDeltaBuilder.Compute([new ReadingDeltaInput(Word, "case", roles.Contains("negative"),
                Copies(item.Before), Copies(item.After))]),
            roles.Contains("regression") ? [Word] : [], StringComparer.Ordinal);
        return item.PatternAccepts is not { } accepts ? forms
            : [.. forms.Select(form => form with { Pattern = new ReadingPatternCover("p", "Pattern", "s", !accepts) })];
    }

    private static ReadingExpectationResult Hold(string[] roles, TrialExpectations expectations, params Case[] items)
    {
        var sides = items.Select(item => Deltas(roles, item)).ToArray();
        var forms = Join(sides);
        var counts = new ReadingDeltaCounts(forms.Count, forms.Count(form => form.BeforeCount > 0), 0, 0, 0, 0, 0, 0, 0,
            items.Any(item => item.Unmeasured) ? 1 : 0, 0);
        Dictionary<string, Dictionary<string, long>>? Parsed(string kind, IReadOnlyList<string>? rows)
        {
            if (rows is null) return null;
            var parsed = TrialExpectationCheck.Parse(kind, rows, keepCase: false);
            Assert.Null(parsed.Error);
            return parsed.Rows;
        }

        var retired = Parsed(ReadingExpectationKinds.Retired, expectations.RetiredRows);
        var added = Parsed(ReadingExpectationKinds.Added, expectations.AddedRows);
        ResolvedGateSet[] sets = [.. roles.Select(role => new ResolvedGateSet(role, role, [Word]))];
        var gate = new TrialExpectationCheck.GateContext(sets, [])
            { Sides = sides, Unjudged = items.Any(item => item.Unmeasured) ? [Word] : [] };
        return TrialExpectationCheck.Evaluate(forms, counts, expectations, retired, added, null, keepCase: false, [], gate)
            .Result;
    }
}
