using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class TrialExampleEvidenceTests
{
    private const string Default = "qaa-x-one";
    private const string Other = "qaa-x-two";

    [Fact]
    public void EachWritingSystemsWordIsReadFromItsOwnList()
    {
        var evidence = Evidence(null,
            new TrialExampleRows(null, "default", [Row("zzsame", "no-analysis")]),
            new TrialExampleRows(Other, "other", [Row("zzsame", "analysed")]));

        Assert.False(evidence.Read(["zzsame"], Default)["zzsame"].Parsed);
        Assert.Equal("other", evidence.Read(["zzsame"], Other)["zzsame"].AssessmentId);
    }

    [Fact]
    public void SeveralListsOfOneWritingSystemEachAnswerTheirWords()
    {
        var evidence = Evidence(null,
            new TrialExampleRows(null, "first", [Row("zzfirst", "analysed")]),
            new TrialExampleRows(Default, "second", [Row("zzsecond", "no-analysis")]));

        var found = evidence.Read(["zzfirst", "zzsecond"], Default);

        Assert.Equal("first", found["zzfirst"].AssessmentId);
        Assert.Equal("second", found["zzsecond"].AssessmentId);
    }

    [Fact]
    public void AWordTheCandidateDidNotParseKeepsItsBaselineAnswerAndAStoppedOneDoesNot()
    {
        var baseline = Evidence(null, new TrialExampleRows(null, "before",
            [Row("zzkept", "analysed"), Row("zzstopped", "analysed")]));
        var evidence = Evidence(baseline, new TrialExampleRows(null, "after", [Row("zzstopped", "timed-out")]));

        var found = evidence.Read(["zzkept", "zzstopped"], Default);

        Assert.Equal("before", found["zzkept"].AssessmentId);
        Assert.False(found.ContainsKey("zzstopped"));
    }

    [Fact]
    public void AnUnsegmentableCandidateWordIsAnsweredAsNotParsing()
    {
        var skipped = Row("zzunsound", "skipped") with
        {
            Morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, "zzunsound", 0, false, false, true, [], []),
        };
        var evidence = Evidence(null, new TrialExampleRows(null, "after", [skipped]));

        var reading = evidence.Read(["zzunsound"], Default)["zzunsound"];

        Assert.False(reading.Parsed);
        Assert.True(reading.Conclusive);
    }

    private static TrialExampleEvidence Evidence(IGdrExampleEvidence? inherited, params TrialExampleRows[] candidate) =>
        new(candidate, Default, inherited);

    private static AssessedWord Row(string word, string outcome) => new(word, outcome, []);
}
