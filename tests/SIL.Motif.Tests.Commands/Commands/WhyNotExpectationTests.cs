using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>--expect names morphemes by Motif ids and readable names, and maps them to the identities the parser takes.</summary>
public sealed class WhyNotExpectationTests
{
    private static readonly string KibEntry = "11111111-1111-1111-1111-111111111111";
    private static readonly string KibMsa = "21111111-1111-1111-1111-111111111111";
    private static readonly string KibSense = "31111111-1111-1111-1111-111111111111";
    private static readonly string KibForm = "41111111-1111-1111-1111-111111111111";
    private static readonly string AkEntry = "12222222-2222-2222-2222-222222222222";
    private static readonly string AkMsaPl = "22222222-2222-2222-2222-222222222221";
    private static readonly string AkMsaSg = "22222222-2222-2222-2222-222222222222";
    private static readonly string AkForm = "42222222-2222-2222-2222-222222222222";
    private static readonly string EkEntry = "13333333-3333-3333-3333-333333333333";
    private static readonly string EkMsa = "23333333-3333-3333-3333-333333333333";
    private static readonly string Ek2Entry = "14444444-4444-4444-4444-444444444444";
    private static readonly string Ek2Msa = "24444444-4444-4444-4444-444444444444";

    private static string Canon(string guid) => CanonicalId.FromGuid(Guid.Parse(guid)).ToString();

    private static LexiconForms Forms() => new(
        [
            new LexiconEntry(KibEntry, "kib", ["kib"], [(KibMsa, "MoStemMsa")], [(KibSense, KibMsa)], [KibForm]),
            new LexiconEntry(AkEntry, "-ak", ["-ak"], [(AkMsaPl, "MoInflAffMsa"), (AkMsaSg, "MoInflAffMsa")], [], [AkForm]),
            new LexiconEntry(EkEntry, "-ek", ["-ek"], [(EkMsa, "MoInflAffMsa")], [], []),
            new LexiconEntry(Ek2Entry, "-ek", ["-ek"], [(Ek2Msa, "MoInflAffMsa")], [], []),
        ], _ => true);

    private static LexiconAnalysis Row(string msa, string entry, string kind, string gloss) =>
        new(msa, entry, kind, entry, null, [new LexiconSense(msa + "-s", new Dictionary<string, string?> { ["en"] = gloss })]);

    private static IEnumerable<LexiconAnalysis> Analyses() =>
    [
        Row(KibMsa, KibEntry, "stem", "book"), Row(AkMsaPl, AkEntry, "suffix", "PL"), Row(AkMsaSg, AkEntry, "suffix", "SG"),
        Row(EkMsa, EkEntry, "suffix", "ERG"), Row(Ek2Msa, Ek2Entry, "suffix", "ABS"),
    ];

    private static (IReadOnlyList<WhyNotCandidate>? Candidates, Refusal? Refusal) Resolve(string spec)
    {
        Assert.True(WhyNotExpectation.TryParse(spec, out var sequence, out var error), error);
        return WhyNotExpectation.Resolve([sequence!], Forms(), Analyses(), "en");
    }

    private static WhyNotChoice Only(string spec)
    {
        var (candidates, refusal) = Resolve(spec);
        Assert.Null(refusal);
        return Assert.Single(Assert.Single(candidates!.Single().Positions));
    }

    [Theory]
    [InlineData("msa")]
    [InlineData("sense")]
    [InlineData("entry")]
    [InlineData("allomorph")]
    [InlineData("pair")]
    public void AMotifIdOfAnyKindMapsToTheEntryAndAnalysisGuids(string kind)
    {
        var token = kind switch
        {
            "msa" => Canon(KibMsa), "sense" => Canon(KibSense), "entry" => Canon(KibEntry), "allomorph" => Canon(KibForm),
            _ => Canon(KibEntry) + ":" + Canon(KibMsa),
        };
        var choice = Only(token);
        Assert.Null(choice.Morpheme);
        Assert.Equal(KibEntry, choice.EntryGuid);
        Assert.Equal(KibMsa, choice.MsaGuid);
    }

    [Fact]
    public void AFormNamesTheMorphemeAndAGlossPicksBetweenItsAnalyses()
    {
        Assert.Equal(KibMsa, Only("kib").MsaGuid);
        Assert.Equal(AkMsaPl, Only("ak:PL").MsaGuid);
        Assert.Equal(EkMsa, Only("-ek:ERG").MsaGuid);
    }

    [Fact]
    public void AnAllomorphPinIsRefusedWithACodeAndANext()
    {
        var outcome = WhyNotQuery.Explain(new WhyNotRequest("never-opened.fwdata", "kibak", [$"{Canon(KibEntry)}:{Canon(KibMsa)}@{Canon(KibForm)}"]), parserPath: null);
        Assert.Equal(RefusalCodes.ExplainAllomorphPinUnsupported, outcome.Refusal!.Code);
        Assert.Contains("allomorph GUIDs", outcome.Refusal.Facts["next"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ak")]
    [InlineData("ek")]
    public void AnAmbiguousNameRefusesWithCandidatesAndHowToChoose(string name)
    {
        var refusal = Resolve(name).Refusal!;
        Assert.Equal(RefusalCodes.ExplainMorphemeAmbiguous, refusal.Code);
        Assert.Contains(Canon(name == "ak" ? AkMsaPl : EkMsa), refusal.Message, StringComparison.Ordinal);
        Assert.Contains("ERG", Resolve("ek").Refusal!.Message, StringComparison.Ordinal);
        Assert.True(refusal.Facts!.ContainsKey("next"));
    }

    [Theory]
    [InlineData("zzz")]
    [InlineData("kib:nonsense")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA")]
    public void AnUnknownMorphemeRefusesWithTheWayToFindIds(string spec)
    {
        var refusal = Resolve(spec).Refusal!;
        Assert.Equal(RefusalCodes.ExplainMorphemeUnresolved, refusal.Code);
        Assert.Contains("motif query entries", refusal.Facts!["next"], StringComparison.Ordinal);
    }

    [Fact]
    public void AGrammarXmlIdIsNoLongerAMorpheme()
    {
        Assert.Equal(RefusalCodes.ExplainMorphemeUnresolved, Resolve("kib-1").Refusal!.Code);
    }

    [Fact]
    public void AVariantWithoutItsOwnAnalysisUsesItsMainEntryOrSense()
    {
        const string varEntry = "15555555-5555-5555-5555-555555555555";
        const string varForm = "45555555-5555-5555-5555-555555555555";
        const string senseVar = "16666666-6666-6666-6666-666666666666";
        const string cycleA = "17777777-7777-7777-7777-777777777777";
        const string cycleB = "18888888-8888-8888-8888-888888888888";
        var forms = new LexiconForms(
        [
            new LexiconEntry(KibEntry, "kib", ["kib"], [(KibMsa, "MoStemMsa")], [(KibSense, KibMsa)], [KibForm]),
            new LexiconEntry(varEntry, "kibv", ["kibv"], [], [], [varForm], [KibEntry]),
            new LexiconEntry(senseVar, "kibs", ["kibs"], [], [], [], [KibSense]),
            new LexiconEntry(cycleA, "cyca", ["cyca"], [], [], [], [cycleB]),
            new LexiconEntry(cycleB, "cycb", ["cycb"], [], [], [], [cycleA]),
        ], _ => true);

        WhyNotChoice Pick(string spec)
        {
            Assert.True(WhyNotExpectation.TryParse(spec, out var sequence, out var error), error);
            var (candidates, refusal) = WhyNotExpectation.Resolve([sequence!], forms, Analyses(), "en");
            Assert.Null(refusal);
            return Assert.Single(Assert.Single(candidates!.Single().Positions));
        }

        foreach (var token in new[] { "kibv", "kibv:book", Canon(varEntry), Canon(varForm), "kibs", Canon(senseVar) })
        {
            var choice = Pick(token);
            Assert.Equal(KibEntry, choice.EntryGuid);
            Assert.Equal(KibMsa, choice.MsaGuid);
        }

        Assert.True(WhyNotExpectation.TryParse("cyca", out var cycSeq, out _));
        Assert.Equal(RefusalCodes.ExplainMorphemeUnresolved,
            WhyNotExpectation.Resolve([cycSeq!], forms, Analyses(), "en").Refusal!.Code);
    }
}
