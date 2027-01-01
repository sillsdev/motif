using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Assess;

/// <summary>The coverage report over a word list to which the run added lowercase forms.</summary>
public sealed class CoverageReportProducerTests
{
    [Fact]
    public void CoversTheGivenWordsAndCountsAWordThatParsesOnlyThroughItsLowercaseForm()
    {
        // "Bat" parses through "bat"; "Cat" and the caller's own "cat" stay two words; "Dog" parses neither way.
        var text = Report(["Bat", "Cat", "cat", "Dog"],
        [
            Row("Bat", WordOutcome.NoAnalysis), Row("Cat", WordOutcome.Analysed), Row("cat", WordOutcome.Analysed),
            Row("Dog", WordOutcome.NoAnalysis), Row("bat", WordOutcome.Analysed, "Bat"),
            Row("dog", WordOutcome.NoAnalysis, "Dog"),
        ]);

        Assert.Contains("(3 of 4 completed searches)", text, StringComparison.Ordinal);
        Assert.Contains("2 lowercase forms", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AWordSharingItsLowercaseFormWithAnotherUsesTheProjectsCasing()
    {
        // One "bat" row serves both capitalisations and can name only one of them.
        var text = Report(["Bat", "BAT"],
        [
            Row("Bat", WordOutcome.NoAnalysis), Row("BAT", WordOutcome.NoAnalysis),
            Row("bat", WordOutcome.Analysed, "Bat"),
        ], word => word.ToLowerInvariant());

        Assert.Contains("(2 of 2 completed searches)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AWordListThatDoesNotMatchItsStoredWordsIsRefusedByName()
    {
        var refusal = Assert.Throws<ReportRefusalException>(() => Report(["bat", "cat"],
        [
            Row("bat", WordOutcome.Analysed), Row("dog", WordOutcome.Analysed),
        ]));

        Assert.Contains("word list", refusal.Message, StringComparison.Ordinal);
    }

    private static AssessedWord Row(string word, WordOutcome outcome, string? lowercaseOf = null) =>
        new(word, outcome.ToStoredOutcome(), []) { LowercaseOf = lowercaseOf };

    private static string Report(string[] given, AssessedWord[] rows, Func<string, string?>? lowercaseOf = null)
    {
        var selection = Selection.Create("listed", given);
        var scope = ScopeCodec.Write(new StoredScope.Trial("words", given, [AssessmentKind.Coverage], null,
            new ParserWorkLimit(1000)));
        var assessment = new ReportableAssessment("a-1", "pangloss", AssessmentKind.Coverage.ToStoredKind(), scope,
            selection.Name, selection.Words, selection.Sha256, "sha256:" + new string('a', 64), rows)
        { LowercaseOf = lowercaseOf };
        return new CoverageReportProducer().Produce(assessment, new ReportQuery(), null!).Text;
    }
}
