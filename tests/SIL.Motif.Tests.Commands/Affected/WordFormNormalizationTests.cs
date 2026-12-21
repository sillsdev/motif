using System.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Review;
using Xunit;

namespace SIL.Motif.Tests.Commands.Affected;

/// <summary>A word is one key, digest and parse-join whether the caller wrote it precomposed or decomposed (ADR 0024: stored forms are NFD).</summary>
public sealed class WordFormNormalizationTests : IDisposable
{
    // North Sami "cahci" with c-caron and a-acute.
    private const string Nfc = "\u010d\u00e1hci", Nfd = "c\u030ca\u0301hci";

    private readonly string _folder = Directory.CreateTempSubdirectory("word-form").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void TheFixtureWordsDifferOnlyInNormalization()
    {
        Assert.NotEqual(Nfc, Nfd);
        Assert.True(Nfc.IsNormalized(NormalizationForm.FormC));
        Assert.True(Nfd.IsNormalized(NormalizationForm.FormD));
    }

    [Fact]
    public void EveryCallerDigestsTheSameSetToTheSameValue()
    {
        var composed = AffectedSet.Digest([Nfc, "baha"]);
        Assert.Equal(composed, AffectedSet.Digest(["baha", Nfd]));
        Assert.Equal(composed, DeclaredWordSet.Of("id", "kind", [Nfd, "baha", Nfc]).Sha256);
        Assert.Equal(AffectedSet.Normalize(" " + Nfc + " "), WordTypeKey.Of(Nfd));
    }

    [Fact]
    public void AParsedLineJoinsTheWordSentToTheParserWhateverNormalizationItEchoes()
    {
        var path = Path.Combine(_folder, "analyses.jsonl");
        File.WriteAllLines(path, [Line(Nfc)]);
        var index = RealizesParseIndex.FromBatch(path, [Nfd]);
        Assert.Equal(IndexedStatus.Unsegmentable, index.Words[Nfd].Status);
        Assert.Equal(IndexedStatus.Unsegmentable, index.Get(Nfc)!.Status);
        Assert.Single(index.Words);

        File.WriteAllLines(path, [Line(Nfd)]);
        Assert.Equal(IndexedStatus.Unsegmentable, RealizesParseIndex.FromBatch(path, [Nfc]).Words[Nfd].Status);
    }

    [Fact]
    public void CollectLooksUpAnNfcCorpusWordInTheNfdKeyedIndex()
    {
        var path = Path.Combine(_folder, "analyses.jsonl");
        File.WriteAllLines(path, [Line(Nfd)]);
        var index = RealizesParseIndex.FromBatch(path, [Nfd]);

        var (_, report) = RealizesCorpusSource.Collect(index, (false, 0), new RealizesTarget(null, "m", null), [(Nfc, 1)], CancellationToken.None);

        Assert.Equal(1, report.Unsegmentable);
        Assert.Equal(0, report.Failed);
    }

    [Fact]
    public void AnAfterTrialExcuseWrittenNfcIsFoundByTheNfdKeyOfTheExpectedLoss()
    {
        Assert.Contains(WordTypeKey.Of(Nfd), AutonomousTrialGate.ExcusedKeys([Nfc]));
        Assert.Contains(WordTypeKey.Of(Nfc), AutonomousTrialGate.ExcusedKeys([Nfd]));
    }

    private static string Line(string word) =>
        $"{{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"word\":\"{word}\",\"invalidShape\":true}}";
}
