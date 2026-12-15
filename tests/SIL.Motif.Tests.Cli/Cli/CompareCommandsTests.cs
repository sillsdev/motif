using SIL.Motif.Host.Assess;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Checks comparison handlers over a paired store, including refusal and persisted Difference Assessments.</summary>
public sealed class CompareCommandsTests : IDisposable
{
    private const string ProductVersion = "1.0";
    private const string GrammarSha = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-compare-cmd-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public CompareCommandsTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "sample.fwdata");
        File.WriteAllText(_project, "<languageproject/>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void DifferentWordSets_CompareOnTheIntersection_AndReportEachSidesCount()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", ("alpha", true), ("beta", true));
        var toId = RecordAssessment("pangloss", "ParseTime", "none", "1", ("beta", true), ("gamma", true));

        var result = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId));

        Assert.True(result.Succeeded);
        var response = result.Value!;
        Assert.Equal(2, response.FromWordCount);
        Assert.Equal(2, response.ToWordCount);
        Assert.Equal(1, response.SharedWordCount);
    }

    [Fact]
    public void DifferingTokenisers_StillCompare_AndTheResponseCarriesTheWarning()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "whitespace", "1", ("alpha", true));
        var toId = RecordAssessment("pangloss", "ParseTime", "icu", "74", ("alpha", true));

        var result = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId));

        Assert.True(result.Succeeded);
        var response = result.Value!;
        Assert.True(response.TokeniserMismatch);
        Assert.NotNull(response.TokeniserWarning);
        Assert.Contains("whitespace", response.TokeniserWarning, StringComparison.Ordinal);
        Assert.Contains("icu", response.TokeniserWarning, StringComparison.Ordinal);
        Assert.Contains("WARNING", response.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoAssessmentsMadeByDifferentParsers_ComparesAndWarnsNamingBoth()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", true)], Parser("0.8.6", 'd'));
        var toId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", false)], Parser("0.8.8", 'e'));

        var result = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId));

        Assert.True(result.Succeeded);
        var response = result.Value!;
        Assert.NotNull(response.ParserWarning);
        Assert.Contains("0.8.6", response.ParserWarning, StringComparison.Ordinal);
        Assert.Contains("0.8.8", response.ParserWarning, StringComparison.Ordinal);
        Assert.Contains("WARNING: " + response.ParserWarning, response.Text, StringComparison.Ordinal);
        Assert.False(response.TokeniserMismatch);
    }

    [Fact]
    public void TwoBuildsOfOneParserVersionWithDifferentBytes_AlsoWarn()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", true)], Parser("0.8.8", 'd'));
        var toId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", true)], Parser("0.8.8", 'e'));

        var response = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId))
            .Value!;

        Assert.NotNull(response.ParserWarning);
    }

    [Fact]
    public void TwoAssessmentsWithOneParserHashAreTheSameParserWhateverVersionTheyReport()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", true)], Parser("0.8.8", 'd'));
        var toId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", false)], Parser("0.8.9", 'd'));

        var response = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId))
            .Value!;

        Assert.Null(response.ParserWarning);
    }

    [Fact]
    public void TwoAssessmentsMadeByOneParser_DoNotWarn()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", true)], Parser("0.8.8", 'd'));
        var toId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", false)], Parser("0.8.8", 'd'));

        var response = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId))
            .Value!;

        Assert.Null(response.ParserWarning);
        Assert.DoesNotContain("WARNING", response.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAssessmentRecordedBeforeParsersWereRecorded_ComparesWithoutAWarning()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", true)], null);
        var toId = RecordAssessment("pangloss", "ParseTime", "none", "1", [("alpha", false)], Parser("0.8.8", 'e'));

        var response = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId))
            .Value!;

        Assert.Null(response.ParserWarning);
    }

    [Fact]
    public void DifferentKinds_Refuses_NamingBoth()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", ("alpha", true));
        var toId = RecordAssessment("pangloss", "Correctness", "none", "1", ("alpha", true));

        var result = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId));

        Assert.False(result.Succeeded);
        Assert.Equal("comparison.refused", result.Refusal!.Code);
        Assert.Contains("ParseTime", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Correctness", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DifferentAssessors_Refuses_NamingBoth()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", ("alpha", true));
        var toId = RecordAssessment("hermit-crab", "ParseTime", "none", "1", ("alpha", true));

        var result = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId));

        Assert.False(result.Succeeded);
        Assert.Equal("comparison.refused", result.Refusal!.Code);
        Assert.Contains("pangloss", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("hermit-crab", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDifference_IsRecordedAsAnAssessment_AndReadableAfterwardsLikeAnyOther()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", ("alpha", true), ("beta", true));
        var toId = RecordAssessment("pangloss", "ParseTime", "none", "1", ("alpha", false), ("beta", true));

        var result = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId));
        Assert.True(result.Succeeded);
        var response = result.Value!;

        AssessmentRecord stored = null!;
        var readResult = ProjectStoreCommand.Run<string>(_project, ProductVersion, (database, _) =>
        {
            stored = new AssessmentRepository(database).Get(response.AssessmentId);
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(readResult.Succeeded);
        Assert.Equal("Difference", stored.Kind);
        Assert.Equal("pangloss", stored.Assessor);
    }

    [Fact]
    public void AWordThatParsedInOneAndNotTheOther_AppearsInTheDifference_AWordThatBehavedIdenticallyDoesNot()
    {
        var fromId = RecordAssessment("pangloss", "ParseTime", "none", "1", ("alpha", true), ("beta", true));
        var toId = RecordAssessment("pangloss", "ParseTime", "none", "1", ("alpha", false), ("beta", true));

        var result = CompareCommands.Produce(new ProduceComparisonRequest(_project, ProductVersion, fromId, toId));
        Assert.True(result.Succeeded);
        var response = result.Value!;

        AssessmentRecord stored = null!;
        ProjectStoreCommand.Run<string>(_project, ProductVersion, (database, _) =>
        {
            stored = new AssessmentRepository(database).Get(response.AssessmentId);
            return CommandOutcome<string>.Success(string.Empty);
        });

        var changedWords = stored.Words!.Select(w => w.Word).ToArray();
        Assert.Contains("alpha", changedWords);
        Assert.DoesNotContain(changedWords, item => item == "beta");
    }

    private static BatchInvocationEvidence Parser(string version, char digit) => new(
        "invocation/" + version + digit, "source", "sha256:" + new string('1', 64),
        "sha256:" + new string(digit, 64), "words", "sha256:" + new string('2', 64), "tsv",
        "sha256:" + new string('3', 64), "stderr", "sha256:" + new string('4', 64), 1000,
        SIL.Motif.Contract.Assess.ParserWorkLimit.Default, 1, false)
    {
        ExecutableVersion = version,
        ExecutablePath = "/parsers/" + version + "/pangloss",
    };

    private string RecordAssessment(string assessor, string kind, string tokeniserName, string tokeniserVersion,
        params (string Word, bool Analysed)[] words) =>
        RecordAssessment(assessor, kind, tokeniserName, tokeniserVersion, words, null);

    private string RecordAssessment(string assessor, string kind, string tokeniserName, string tokeniserVersion,
        (string Word, bool Analysed)[] words, BatchInvocationEvidence? invocation)
    {
        var selection = Selection.Create("test", words.Select(w => w.Word));
        var assessmentId = CanonicalId.Mint("assessment/").Value;
        var assessedWords = words
            .Select(w => new AssessedWord(
                w.Word, w.Analysed ? "analysed" : "no-analysis",
                w.Analysed
                    ? new[] { new ParsedAnalysis(null, Array.Empty<string>(), 0, "digest") }
                    : Array.Empty<ParsedAnalysis>()))
            .ToArray();

        var result = ProjectStoreCommand.Run<string>(_project, ProductVersion, (database, _) =>
        {
            new AssessmentRepository(database).Record(new NewAssessmentRecord(
                AssessmentId: assessmentId,
                ProposalId: null,
                ProposalIntentDigest: null,
                Assessor: assessor,
                Kind: kind,
                ScopeJson: """{"words":[],"collect":[],"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                ScopeDigest: "sha256:" + new string('a', 64),
                Subject: new AssessmentSubject.Words(selection, tokeniserName, tokeniserVersion),
                BaselineToken: "{}",
                OutcomeDigest: "sha256:" + new string('b', 64),
                SemanticDigest: "sha256:" + new string('c', 64),
                GrammarSourceSha256: GrammarSha,
                ModelFingerprint: "model",
                Pipeline: "pipeline",
                DiagnosticCount: 0,
                Material: new AssessmentRecordMaterial.Words(assessedWords, null, null, []) { Invocation = invocation }));
            return CommandOutcome<string>.Success(string.Empty);
        });
        Assert.True(result.Succeeded);
        return assessmentId;
    }
}
