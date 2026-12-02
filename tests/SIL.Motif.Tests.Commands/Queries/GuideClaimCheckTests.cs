using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// <c>guide check --claims</c>: a <c>motif-claim</c> block's words fall into fits, fits unverified, does not fit, unknown predicted and unknown over a
/// recorded parse index, with approved readings from a file; the Examples, Exceptions and never forms are tested against the same predicate.
/// </summary>
public sealed class GuideClaimCheckTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("guide-claim-check").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Id(int n) => Guid.Parse($"00000000-0000-0000-0000-0000000000b{n}").ToString("D");

    private static readonly string Stem = Id(1);
    private static readonly string Plural = Id(2);
    private static readonly string Diminutive = Id(3);

    private static MorphCatalog Catalog() => MorphCatalog.From(new (string, string, string, string?)[]
    {
        (Stem, Guid.Parse("00000000-0000-0000-0000-0000000000f1").ToString("D"), MorphKinds.Stem, "thing"),
        (Plural, Guid.Parse("00000000-0000-0000-0000-0000000000f2").ToString("D"), MorphKinds.Inflectional, "PL"),
        (Diminutive, Guid.Parse("00000000-0000-0000-0000-0000000000f3").ToString("D"), MorphKinds.Inflectional, "DIM"),
    });

    // One recorded analysis line: each reading is a list of (msa, text) morphs.
    private static string Line(string word, params (string Msa, string Text)[][] readings)
    {
        var analyses = new JsonArray();
        foreach (var reading in readings)
        {
            var morphs = new JsonArray();
            var spans = new JsonArray();
            var at = 0;
            for (var item = 0; item < reading.Length; item++)
            {
                morphs.Add(new JsonObject { ["form"] = "x", ["msa"] = reading[item].Msa, ["inflType"] = null, ["guessedString"] = null });
                var end = at + System.Text.Encoding.UTF8.GetByteCount(reading[item].Text);
                spans.Add(new JsonObject
                {
                    ["item"] = item, ["reason"] = null, ["rule"] = null,
                    ["spans"] = new JsonArray(new JsonObject { ["offsets"] = new JsonArray(at, end), ["segments"] = new JsonArray(at, end), ["text"] = reading[item].Text }),
                });
                at = end;
            }
            analyses.Add(new JsonObject
            {
                ["morphs"] = morphs,
                ["morphSpans"] = new JsonObject { ["morphemes"] = spans, ["segmentCount"] = at + 1, ["surface"] = word, ["unattributed"] = new JsonArray() },
            });
        }
        return new JsonObject
        {
            ["schema"] = "pangloss.parse-analysis", ["schemaVersion"] = 1, ["index"] = 0, ["word"] = word, ["elapsedMs"] = 0, ["capped"] = false, ["timedOut"] = false,
            ["invalidShape"] = false, ["analyses"] = analyses, ["unavailable"] = new JsonArray(),
        }.ToJsonString();
    }

    private static (string, string) Root(string text) => (Stem, text);

    private static (string, string) Pl(string text = "s") => (Plural, text);

    private sealed class Recorded(string recording) : IRealizesIndexBuilder
    {
        public string Identity { get; } = "guide-claims".PadRight(16, '0');

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken)
        {
            var path = Path.Combine(Directory.CreateTempSubdirectory("recorded-claims").FullName, "analyses.jsonl");
            File.WriteAllText(path, recording);
            return path;
        }
    }

    private const string WordsLine = "motif query corpus forms --corpus words.tsv --grammar grammar.json --project p.fwdata forms where 'form ~ \"(?<stem>.+)s$\"'";

    private static GdrClaimSource Source(string expect, string[]? never = null, string[]? examples = null, string[]? exceptions = null, int support = 1,
        string wordsLine = WordsLine)
    {
        var text = $"```motif-query\nid: pl-words\ntitle: Plural words\nrun: {wordsLine}\n```\n\n" +
            $"```motif-claim\nid: pl-s\nsays: Plural words take s.\nwords: pl-words\nexpect: {expect}\nnever: {string.Join(", ", never ?? [])}\nsupport: {support}\n```";
        var blocks = GuideQueryBlocks.Parse(text);
        Assert.Empty(blocks.Diagnostics);
        return new GdrClaimSource("GDR-1", "Plural", Assert.Single(blocks.Claims), blocks.Queries.Single(), [], examples ?? [], exceptions ?? []);
    }

    // cats and dogs fit; gas and bus parse without PL; bats and zebs have no reading; boxs would fit a never form.
    private (IReadOnlyList<GdrClaimRun> Runs, IReadOnlyList<GdrSyncFinding> Findings) Check(GdrClaimSource source, bool approved = true, bool run = true,
        string words = "cats\t9\ndogs\t5\ngas\t4\nbus\t3\nbats\t2\nzebs\t1\nbat\t8\nboxs\t1\n", string? recording = null, bool incompleteSmallParse = false,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectApproved = null, string? atGrammar = null, string? extraApproved = null,
        List<CorpusFormsRequest>? seen = null, bool failOutside = false) =>
        CheckMany([source], approved, run, words, recording, incompleteSmallParse, projectApproved, atGrammar, extraApproved, seen, failOutside);

    private (IReadOnlyList<GdrClaimRun> Runs, IReadOnlyList<GdrSyncFinding> Findings) CheckMany(GdrClaimSource[] sources, bool approved = true, bool run = true,
        string words = "cats\t9\ndogs\t5\ngas\t4\nbus\t3\nbats\t2\nzebs\t1\nbat\t8\nboxs\t1\n", string? recording = null, bool incompleteSmallParse = false,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? projectApproved = null, string? atGrammar = null, string? extraApproved = null,
        List<CorpusFormsRequest>? seen = null, bool failOutside = false)
    {
        File.WriteAllText(Path.Combine(_folder, "words.tsv"), words);
        File.WriteAllText(Path.Combine(_folder, "grammar.json"), "grammar");
        var file = approved ? Path.Combine(_folder, "approved.jsonl") : null;
        if (file is not null)
            File.WriteAllText(file, string.Join("\n",
                Oracle("cats", "cat/thing + s/PL"), Oracle("gas", "gas/thing"), Oracle("bus", "bus/thing")) + "\n" + extraApproved);
        var builder = new Recorded(recording ?? Recording);
        var cache = Path.Combine(_folder, "cache");
        var seams = new GuideClaimCheck.Seams(Catalog: Catalog(), Forms: (request, token) =>
        {
            seen?.Add(request);
            if (failOutside && request.CorpusPath?.EndsWith("outside.tsv", StringComparison.Ordinal) == true) throw new InvalidOperationException("boom");
            var outcome = CorpusQueryCommand.Forms(atGrammar is null ? request : request with { GrammarPath = Path.Combine(_folder, "grammar.json") }, null, token, builder, cache, catalog: Catalog());
            if (incompleteSmallParse && request.Limit == 500 && request.Where?.StartsWith("not (", StringComparison.Ordinal) == true && outcome.Refusal is not null)
                return CommandOutcome<CorpusFormsResponse>.Refused(MorphSeqRefusals.NegationIncomplete(new ReadingsReport(false, 1, 1, 0, 0, 0, 0, "project", null)).Refusal);
            return incompleteSmallParse && request.Limit == 500 && outcome.Value is { ReadingsInfo: { } info } response
                ? CommandOutcome<CorpusFormsResponse>.Success(response with { ReadingsInfo = info with { Complete = false } }) : outcome;
        });
        return GuideClaimCheck.Check(sources, Path.Combine(_folder, "p.fwdata"), run, TimeSpan.FromSeconds(60), null, file, false, seams, projectApproved, atGrammar);
    }

    // One key per approved analysis: each morph as form|msa|infl (the recording's forms are all "x").
    private static string Key(params string[] msas) => string.Join(" + ", msas.Select(msa => $"x|{msa}|"));

    private static Dictionary<string, IReadOnlyList<string>> Held() => new(StringComparer.Ordinal)
    {
        ["cats"] = [Key(Stem, Plural)], ["gas"] = [Key(Stem)], ["bus"] = [Key(Stem)],
    };

    private static string Oracle(string word, string gloss) => "{\"type\": \"" + word + "\", \"readings\": [{\"gloss\": \"" + gloss + "\", \"class\": \"correct\"}]}";

    private static readonly string Recording = string.Join("\n",
        Line("cats", [Root("cat"), Pl()]),
        Line("dogs", [Root("dog"), Pl()]),
        Line("gas", [Root("gas")]),
        Line("bus", [Root("bus")]),
        Line("boxs", [Root("box"), Pl()]),
        Line("bat", [Root("bat")]),
        Line("dims", [Root("dim"), (Diminutive, "s")])) + "\n";

    [Fact]
    public void EveryWordOfTheWordsBlockFallsInOneOfTheFiveClasses()
    {
        var (runs, findings) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]));
        var claim = Assert.Single(runs);
        Assert.True(claim.Status == GdrQueryBlockStatus.Ok, claim.Message);
        Assert.Equal(7, claim.Words);
        Assert.Equal((1L, 2L, 2L, 1L, 1L), (claim.Fits, claim.FitsUnverified, claim.DoesNotFit, claim.UnknownPredicted, claim.Unknown));
        Assert.Equal(claim.Words, claim.Fits + claim.FitsUnverified + claim.DoesNotFit + claim.UnknownPredicted + claim.Unknown);
        Assert.Equal(true, claim.Supported);
        Assert.Empty(findings);
    }

    [Fact]
    public void FitsUnverifiedWordsNeverCountTowardSupportAndWithoutApprovalsNothingFits()
    {
        var (runs, _) = Check(Source("morph(PL)", support: 1), approved: false);
        var claim = Assert.Single(runs);
        Assert.Equal((0L, 3L, 0L), (claim.Fits, claim.FitsUnverified, claim.DoesNotFit));
        Assert.Equal(false, claim.Supported);
    }

    [Fact]
    public void AnApprovedWordThatDoesNotFitAndIsNotListedUnderExceptionsIsAFinding()
    {
        var (_, findings) = Check(Source("morph(PL)", exceptions: ["gas"]));
        var finding = Assert.Single(findings);
        Assert.Equal(GdrSyncCodes.ClaimDoesNotFit, finding.Code);
        Assert.Equal(["bus"], finding.Subjects);
    }

    [Fact]
    public void ExamplesMustFitAndExceptionsMustNot()
    {
        var (_, findings) = Check(Source("morph(PL)", examples: ["cats", "gas"], exceptions: ["gas", "bus", "dogs"]));
        var mismatches = findings.Where(f => f.Code == GdrSyncCodes.ClaimExampleMismatch).ToArray();
        Assert.Equal(2, mismatches.Length);
        Assert.Contains(mismatches, f => f.Message.Contains("under Examples", StringComparison.Ordinal) && f.Subjects.SequenceEqual(["gas"]));
        Assert.Contains(mismatches, f => f.Message.Contains("under Exceptions", StringComparison.Ordinal) && f.Subjects.SequenceEqual(["dogs"]));
    }

    [Fact]
    public void ANegatedPredicateWithAMorphMissingFromTheExamplesIsNotAMismatch()
    {
        var (runs, findings) = Check(Source("morph(PL) and not morph(DIM)", examples: ["cats", "dogs"], never: ["gas"]), words: "cats\t9\ndogs\t5\ngas\t4\ndims\t1\n");
        Assert.Equal(GdrQueryBlockStatus.Ok, Assert.Single(runs).Status);
        Assert.DoesNotContain(findings, f => f.Code == GdrSyncCodes.ClaimExampleMismatch || f.Code == GdrSyncCodes.ClaimNeverAccepted);
        Assert.Contains(findings, f => f.Code == GdrSyncCodes.ClaimNotRun);
    }

    [Fact]
    public void ANeverFormOverAnIncompleteParseIsUnverifiableNotAPass()
    {
        var (runs, findings) = Check(Source("morph(PL)", examples: ["gas"], never: ["boxs"]), incompleteSmallParse: true);
        Assert.Equal(0, Assert.Single(runs).NeverChecked);
        Assert.DoesNotContain(findings, f => f.Code == GdrSyncCodes.ClaimExampleMismatch || f.Code == GdrSyncCodes.ClaimNeverAccepted);
        Assert.Contains(findings, f => f.Code == GdrSyncCodes.ClaimNotRun && f.Message.Contains("incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public void AMisspeltMorphRefusesTheClaimWhileAGrammarMorphNoWordCarriesMeansNoneFit()
    {
        var (typoRuns, typoFindings) = Check(Source("morph(PLL)"));
        Assert.Equal(GdrQueryBlockStatus.Refused, Assert.Single(typoRuns).Status);
        Assert.Contains(typoFindings, f => f.Code == GdrSyncCodes.ClaimNotRun && f.Message.Contains("matches no morph", StringComparison.Ordinal));
        Assert.DoesNotContain(typoFindings, f => f.Code == GdrSyncCodes.ClaimDoesNotFit);

        var (runs, _) = Check(Source("morph(DIM)"), words: "cats\t9\ngas\t4\n");
        Assert.Equal(GdrQueryBlockStatus.Ok, Assert.Single(runs).Status);
    }

    [Fact]
    public void ExamplesOverAnIncompleteParseWhenTheMorphIsAbsentAreUnverifiableNotMismatches()
    {
        var (_, findings) = Check(Source("morph(DIM)", examples: ["gas"]), incompleteSmallParse: true);
        Assert.DoesNotContain(findings, f => f.Code == GdrSyncCodes.ClaimExampleMismatch);
        Assert.Contains(findings, f => f.Code == GdrSyncCodes.ClaimNotRun && f.Message.Contains("incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public void TwoClaimsInOneSectionTestOnlyTheirOwnWordsAndNoteItOnce()
    {
        var one = Source("morph(PL)", never: ["bat"], exceptions: ["gas", "bus"]);
        var two = one with { Claim = one.Claim with { Id = "pl-second" }, Examples = [], Exceptions = [], SharedAmong = 2 };
        one = one with { Examples = [], Exceptions = [], SharedAmong = 2 };
        var checkedBoth = CheckMany([one, two], words: "cats\t9\n");
        Assert.Equal(2, checkedBoth.Runs.Count);
        Assert.Single(checkedBoth.Findings, f => f.Message.Contains("Examples not tested: 2 claims; list words in each claim", StringComparison.Ordinal));
        Assert.DoesNotContain(checkedBoth.Findings, f => f.Code == GdrSyncCodes.ClaimExampleMismatch);
    }

    [Fact]
    public void ANeverFormThatFitsIsAnOvergeneration()
    {
        var (runs, findings) = Check(Source("morph(PL)", never: ["boxs", "bat"], exceptions: ["gas", "bus"]));
        var claim = Assert.Single(runs);
        Assert.Equal(2, claim.NeverChecked);
        Assert.Equal(["boxs"], claim.NeverAccepted);
        var finding = Assert.Single(findings);
        Assert.Equal(GdrSyncCodes.ClaimNeverAccepted, finding.Code);
    }

    [Fact]
    public void ANonAllowedStemIsOnlyPredictedWhenTheStemIsAWordOfTheCorpus()
    {
        var (runs, _) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), words: "bats\t2\nzebs\t1\nbat\t8\n");
        var claim = Assert.Single(runs);
        Assert.Equal((1L, 1L), (claim.UnknownPredicted, claim.Unknown));
    }

    [Fact]
    public void AMissingParseIndexIsNotRunAndTheNoRunCheckListsTheClaimSkipped()
    {
        var skipped = Check(Source("morph(PL)"), run: false);
        Assert.Equal(GdrQueryBlockStatus.Skipped, Assert.Single(skipped.Runs).Status);
        Assert.Empty(skipped.Findings);
    }

    [Fact]
    public void ABlockWhoseWordsBlockIsNotACorpusLineIsAnInvalidClaimFinding()
    {
        var blocks = GuideQueryBlocks.Parse("```motif-query\nid: pl-words\ntitle: t\nrun: motif query forms --where kind=alternate\n```\n```motif-claim\nid: a\nsays: s\nwords: pl-words\nexpect: morph(PL)\n```");
        var (runs, findings) = GuideClaimCheck.Check([new GdrClaimSource("GDR-1", "Plural", blocks.Claims.Single(), blocks.Queries.Single(), blocks.Diagnostics, [], [])],
            _folder, true, TimeSpan.FromSeconds(5), null, null);
        Assert.Equal(GdrQueryBlockStatus.Refused, Assert.Single(runs).Status);
        Assert.All(findings, f => Assert.Equal(GdrSyncCodes.ClaimInvalid, f.Code));
        Assert.NotEmpty(findings);
    }

    // A noun-glide claim in Tamil script: the verb with the same ending must not count as evidence.
    [Fact]
    public void TheTamilGdr7ClaimCountsOnlyNounGlidesAndNamesTheVerbThatBreaksIt()
    {
        var noun1 = "காடுவ";
        var noun2 = "நாடுய";
        var verb = "ஓடுவ";
        var tamilLine = "motif query corpus forms --corpus words.tsv --grammar grammar.json --project p.fwdata forms where 'form ~ \"ு[யவ]$\"'";
        var recording = string.Join("\n",
            Line(noun1, [Root(noun1[..^2]), Pl(noun1[^2..])]),
            Line(noun2, [Root(noun2[..^2]), Pl(noun2[^2..])]),
            Line(verb, [Root(verb)])) + "\n";
        File.WriteAllText(Path.Combine(_folder, "approved.jsonl"), string.Join("\n",
            Oracle(noun1, $"{noun1[..^2]}/thing + {noun1[^2..]}/PL"), Oracle(noun2, $"{noun2[..^2]}/thing + {noun2[^2..]}/PL"), Oracle(verb, $"{verb}/thing")) + "\n");
        File.WriteAllText(Path.Combine(_folder, "words.tsv"), $"{noun1}\t9\n{noun2}\t5\n{verb}\t4\n");
        File.WriteAllText(Path.Combine(_folder, "grammar.json"), "grammar");
        var builder = new Recorded(recording);
        var seams = new GuideClaimCheck.Seams(Catalog: Catalog(), Forms: (request, token) => CorpusQueryCommand.Forms(request, null, token, builder, Path.Combine(_folder, "cache"), catalog: Catalog()));

        var (runs, findings) = GuideClaimCheck.Check([Source("morph(PL)", support: 2, wordsLine: tamilLine)], Path.Combine(_folder, "p.fwdata"), true,
            TimeSpan.FromSeconds(60), null, Path.Combine(_folder, "approved.jsonl"), false, seams);

        var claim = Assert.Single(runs);
        Assert.Equal((3L, 2L, 0L, 1L), (claim.Words, claim.Fits, claim.FitsUnverified, claim.DoesNotFit));
        Assert.Equal(true, claim.Supported);
        var finding = Assert.Single(findings);
        Assert.Equal(GdrSyncCodes.ClaimDoesNotFit, finding.Code);
        Assert.Equal([verb], finding.Subjects);
    }

    [Fact]
    public void ApprovedAnalysesTheProjectHoldsSettleWhichWordsFitWithNoFile()
    {
        var (runs, findings) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), approved: false, projectApproved: Held());
        var claim = Assert.Single(runs);
        Assert.True(claim.Status == GdrQueryBlockStatus.Ok, claim.Message);
        Assert.Equal((1L, 2L, 2L, 1L, 1L), (claim.Fits, claim.FitsUnverified, claim.DoesNotFit, claim.UnknownPredicted, claim.Unknown));
        Assert.Equal("project", claim.Approvals);
        Assert.Contains("approvals: project", claim.Message, StringComparison.Ordinal);
        Assert.Equal(true, claim.Supported);
        Assert.Empty(findings);
    }

    [Fact]
    public void AnApprovedAnalysisThatDiffersFromTheParseLeavesTheWordUnverifiedAndNoApprovalsIsNamed()
    {
        var held = Held();
        held["cats"] = [Key(Stem, Diminutive)];
        var (runs, _) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), approved: false, projectApproved: held);
        var claim = Assert.Single(runs);
        Assert.Equal((0L, 3L), (claim.Fits, claim.FitsUnverified));
        Assert.Equal("none", Assert.Single(Check(Source("morph(PL)"), approved: false).Runs).Approvals);
    }

    [Fact]
    public void TheApprovedFileReplacesTheProjectsApprovalsWhenBothExist()
    {
        var (runs, _) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), approved: true, projectApproved: new Dictionary<string, IReadOnlyList<string>>());
        var claim = Assert.Single(runs);
        Assert.Equal("file", claim.Approvals);
        Assert.Equal(1L, claim.Fits);
    }

    private const string MiceApproved = "{\"type\": \"mice\", \"readings\": [{\"gloss\": \"m/thing + ice/PL\", \"class\": \"correct\"}]}\n";

    private static readonly string OutsideRecording = Recording + Line("mice", [Root("m"), Pl("ice")]) + "\n";

    [Fact]
    public void AnApprovedWordTheWordsPatternLeavesOutButTheClaimFitsIsReportedAsOutsideAndIsNotAFinding()
    {
        var (runs, findings) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), recording: OutsideRecording, extraApproved: MiceApproved);
        var claim = Assert.Single(runs);
        Assert.Equal(1L, claim.Outside);
        Assert.Equal(["mice"], claim.OutsideExamples);
        // Two words of the block have no recorded analysis, so the parse is incomplete.
        Assert.Equal(false, claim.OutsideComplete);
        Assert.Contains("outside: at least 1 approved word(s) not in pl-words fit (mice)", claim.Message, StringComparison.Ordinal);
        Assert.Empty(findings);
    }

    [Fact]
    public void TheOutsideCheckCountsProjectApprovalsTooAndIgnoresApprovedWordsInTheWordsBlock()
    {
        var held = Held();
        held["mice"] = [Key(Stem, Plural)];
        var (runs, _) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), approved: false, recording: OutsideRecording, projectApproved: held);
        var claim = Assert.Single(runs);
        Assert.Equal(1L, claim.Outside);
        Assert.Equal(["mice"], claim.OutsideExamples);
    }

    [Fact]
    public void AnOutsideWordWhoseReadingDoesNotMeetTheClaimIsNotCountedAndWithoutApprovalsTheCheckDoesNotRun()
    {
        var (runs, _) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), recording: OutsideRecording, extraApproved: "{\"type\": \"bat\", \"readings\": [{\"gloss\": \"bat/thing\", \"class\": \"correct\"}]}\n");
        Assert.Equal(0L, Assert.Single(runs).Outside);
        Assert.Null(Assert.Single(Check(Source("morph(PL)"), approved: false).Runs).Outside);
    }

    [Fact]
    public void WhenTheOutsideRunFailsTheClaimSaysItWasNotCheckedAndKeepsItsCounts()
    {
        var (runs, findings) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), recording: OutsideRecording, extraApproved: MiceApproved, failOutside: true);
        var claim = Assert.Single(runs);
        Assert.Equal(GdrQueryBlockStatus.Ok, claim.Status);
        Assert.Contains("outside: not checked (", claim.Message, StringComparison.Ordinal);
        Assert.Contains("boom", claim.OutsideNotChecked, StringComparison.Ordinal);
        Assert.Null(claim.Outside);
        Assert.Empty(findings);
    }

    [Fact]
    public void AtReadsTheGrammarItNamesInsteadOfTheBlocksOwnAndNeverBuildsAnIndexUnasked()
    {
        var seen = new List<CorpusFormsRequest>();
        var at = Path.Combine(_folder, "stored-baseline.fwdata");
        var (runs, _) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), atGrammar: at, seen: seen);
        Assert.Equal(GdrQueryBlockStatus.Ok, Assert.Single(runs).Status);
        Assert.NotEmpty(seen);
        Assert.All(seen, request => Assert.Equal(at, request.GrammarPath));
        Assert.All(seen, request => Assert.Equal(at, request.ProjectPath));
    }

    [Fact]
    public void WithoutAtTheBlocksOwnGrammarIsRead()
    {
        var seen = new List<CorpusFormsRequest>();
        Check(Source("morph(PL)", exceptions: ["gas", "bus"]), seen: seen);
        Assert.All(seen, request => Assert.EndsWith("grammar.json", request.GrammarPath, StringComparison.Ordinal));
    }
}
