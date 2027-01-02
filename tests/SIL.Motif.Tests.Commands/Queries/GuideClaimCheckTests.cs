using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Tests.TestFixtures;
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

    private const string WordsLine = "motif query words --in corpus:words.tsv --at file:grammar.json --project p.fwdata --where 'form ~ \"(?<stem>.+)s$\"'";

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
            var outcome = CorpusQueryCommand.Forms(request, TestActors.Person, null, token, builder, cache, catalog: Catalog());
            if (incompleteSmallParse && request.Limit == 500 && request.Where?.StartsWith("not (", StringComparison.Ordinal) == true && outcome.Refusal is not null)
                return CommandOutcome<CorpusFormsResponse>.Refused(MorphSeqRefusals.NegationIncomplete(new ReadingsReport(false, 1, 1, 0, 0, 0, 0, "project", null)).Refusal);
            return incompleteSmallParse && request.Limit == 500 && outcome.Value is { ReadingsInfo: { } info } response
                ? CommandOutcome<CorpusFormsResponse>.Success(response with { ReadingsInfo = info with { Complete = false } }) : outcome;
        });
        return GuideClaimCheck.Check(sources, Path.Combine(_folder, "p.fwdata"), run, TimeSpan.FromSeconds(60), TestActors.Person, null, file, false, seams, projectApproved, atGrammar);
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
    public void TheApprovedRunOfAClaimAsksForEveryWordToBeParsed()
    {
        var seen = new List<CorpusFormsRequest>();
        Check(Source("morph(PL)"), seen: seen);
        Assert.True(seen[0] is { Approved: not null, ParseAllWords: true });
    }

    // A verdict over the first words of a block would be read as a verdict over all of them.
    [Fact]
    public void AClaimIsJudgedOnEveryWordWhenTheProjectWouldCutItsBlock()
    {
        File.WriteAllText(Path.Combine(_folder, "p.fwdata"), "grammar");
        File.WriteAllText(Path.Combine(_folder, "p.motif.toml"), "[parser]\nmax-words = 2\n");

        var (runs, _) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]));

        var claim = Assert.Single(runs);
        Assert.True(claim.Status == GdrQueryBlockStatus.Ok, claim.Message);
        Assert.Equal((1L, 2L, 2L, 1L, 1L), (claim.Fits, claim.FitsUnverified, claim.DoesNotFit, claim.UnknownPredicted, claim.Unknown));
    }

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
            _folder, true, TimeSpan.FromSeconds(5), TestActors.Person, null, null);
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
        var tamilLine = "motif query words --in corpus:words.tsv --at file:grammar.json --project p.fwdata --where 'form ~ \"ு[யவ]$\"'";
        var recording = string.Join("\n",
            Line(noun1, [Root(noun1[..^2]), Pl(noun1[^2..])]),
            Line(noun2, [Root(noun2[..^2]), Pl(noun2[^2..])]),
            Line(verb, [Root(verb)])) + "\n";
        File.WriteAllText(Path.Combine(_folder, "approved.jsonl"), string.Join("\n",
            Oracle(noun1, $"{noun1[..^2]}/thing + {noun1[^2..]}/PL"), Oracle(noun2, $"{noun2[..^2]}/thing + {noun2[^2..]}/PL"), Oracle(verb, $"{verb}/thing")) + "\n");
        File.WriteAllText(Path.Combine(_folder, "words.tsv"), $"{noun1}\t9\n{noun2}\t5\n{verb}\t4\n");
        File.WriteAllText(Path.Combine(_folder, "grammar.json"), "grammar");
        var builder = new Recorded(recording);
        var seams = new GuideClaimCheck.Seams(Catalog: Catalog(), Forms: (request, token) => CorpusQueryCommand.Forms(request, TestActors.Person, null, token, builder, Path.Combine(_folder, "cache"), catalog: Catalog()));

        var (runs, findings) = GuideClaimCheck.Check([Source("morph(PL)", support: 2, wordsLine: tamilLine)], Path.Combine(_folder, "p.fwdata"), true,
            TimeSpan.FromSeconds(60), TestActors.Person, null, Path.Combine(_folder, "approved.jsonl"), false, seams);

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
        File.WriteAllText(at, "grammar");
        var (runs, _) = Check(Source("morph(PL)", exceptions: ["gas", "bus"]), atGrammar: at, seen: seen);
        Assert.Equal(GdrQueryBlockStatus.Ok, Assert.Single(runs).Status);
        Assert.NotEmpty(seen);
        Assert.All(seen, request => Assert.Equal("file:" + at, request.At));
        Assert.All(seen, request => Assert.Equal(at, request.ProjectPath));
    }

    [Fact]
    public void WithoutAtTheBlocksOwnGrammarIsRead()
    {
        var seen = new List<CorpusFormsRequest>();
        Check(Source("morph(PL)", exceptions: ["gas", "bus"]), seen: seen);
        Assert.All(seen, request => Assert.EndsWith("grammar.json", request.At, StringComparison.Ordinal));
    }

    private const string CorpusWords = "cats\t9\ndogs\t5\ngas\t4\nbus\t3\nbats\t2\nzebs\t1\nbat\t8\nboxs\t1\n";

    private GuideClaimCheck.Seams CoverageSeams()
    {
        File.WriteAllText(Path.Combine(_folder, "words.tsv"), CorpusWords);
        File.WriteAllText(Path.Combine(_folder, "other.tsv"), "dogs\t5\n");
        File.WriteAllText(Path.Combine(_folder, "grammar.json"), "grammar");
        File.WriteAllText(Path.Combine(_folder, "approved.jsonl"), string.Join("\n", Oracle("cats", "cat/thing + s/PL"), Oracle("gas", "gas/thing"), Oracle("bus", "bus/thing")) + "\n");
        var builder = new Recorded(Recording);
        return new GuideClaimCheck.Seams(Catalog: Catalog(), Forms: (request, token) => CorpusQueryCommand.Forms(request, TestActors.Person, null, token, builder, Path.Combine(_folder, "cache"), catalog: Catalog()));
    }

    private (GdrClaimSource[] Sources, IReadOnlyList<GdrClaimRun> Runs, GuideClaimCheck.Seams Seams) RunTwoSections(bool run = true, string? secondLine = null)
    {
        var first = Source("morph(PL)", exceptions: ["gas", "bus"]);
        var second = Source("morph(PL)", wordsLine: secondLine ?? WordsLine) with { Gdr = "GDR-2" };
        var seams = CoverageSeams();
        var sources = new[] { first, second };
        var (runs, _) = GuideClaimCheck.Check(sources, Path.Combine(_folder, "p.fwdata"), run, TimeSpan.FromSeconds(60), TestActors.Person, null, Path.Combine(_folder, "approved.jsonl"), false, seams);
        return (sources, runs, seams);
    }

    [Fact]
    public void ASectionRollsUpItsClaimsClassesTypesAndTokensAndASectionWithoutClaimsIsUnclaimed()
    {
        var (sources, runs, _) = RunTwoSections();
        var stale = new GdrSyncFinding(GdrSyncCodes.ClaimDoesNotFit, "x", "GDR-2", "Plural", null, 1, ["bus"]);
        var sections = GuideClaimCheck.Sections([("GDR-1", "Plurals"), ("GDR-2", "Plurals again"), ("GDR-3", "Verbs")], sources, runs, [stale]);

        Assert.Equal(["GDR-1", "GDR-2", "GDR-3"], sections.Select(section => section.Gdr));
        var one = sections[0];
        Assert.Equal((1, 1, 0, 7L, 25L), (one.Claims, one.ClaimsRun, one.ClaimsNotRun, one.Words, one.Tokens));
        Assert.Equal((1L, 2L, 2L, 1L, 1L), (one.Fits, one.FitsUnverified, one.DoesNotFit, one.UnknownPredicted, one.Unknown));
        Assert.Equal(GdrSectionStatus.Current, one.Status);
        Assert.Equal(GdrSectionStatus.Stale, sections[1].Status);
        Assert.Equal(1, sections[1].Findings);
        Assert.Equal((0, GdrSectionStatus.Unclaimed, 0L), (sections[2].Claims, sections[2].Status, sections[2].Words));
    }

    [Fact]
    public void ASectionCarriesItsRecordedAndStagedDecisionsAndOneWithoutAnEntryHasNone()
    {
        var (sources, runs, _) = RunTwoSections();
        var sections = GuideClaimCheck.Sections([("GDR-1", "Plurals"), ("GDR-2", "Plurals again"), ("GDR-3", "Verbs")], sources, runs, [],
            new Dictionary<string, (int, int)> { ["GDR-1"] = (2, 0), ["GDR-2"] = (1, 3) });

        Assert.Equal([(GdrSectionDecision.Recorded, 2, 0), (GdrSectionDecision.Staged, 1, 3), (GdrSectionDecision.None, 0, 0)],
            sections.Select(section => (section.Decision, section.Decisions, section.DecisionsStaged)));
    }

    [Fact]
    public void DecisionsAreTheNonBlankParagraphsUnderADecisionsHeadingUntilTheNextHeadingOfItsLevel()
    {
        (string?, string)[] body =
        [
            ("Heading 2", "Plurals"), ("Normal", "prose"), ("Heading 3", "Decisions:"), ("Bulleted List", "- a or b, I am choosing a, because c."),
            ("Bulleted List", "  "), ("Bulleted List", "- d or e, I am choosing d, because f."), ("Heading 3", "Examples"), ("Normal", "not a decision"),
            ("Heading 3", "decisions"), ("Normal", "one more"),
        ];

        Assert.Equal(3, GuideDecisions.Count(body));
        Assert.Equal(0, GuideDecisions.Count([("Heading 3", "Decisions"), ("Normal", "")]));
        Assert.Equal(0, GuideDecisions.Count([("Normal", "no heading")]));
    }

    [Fact]
    public void AClaimThatDidNotRunLeavesItsSectionNotRunWithNoWordsCounted()
    {
        var (sources, runs, _) = RunTwoSections(run: false);
        var sections = GuideClaimCheck.Sections([("GDR-1", "Plurals"), ("GDR-2", "Plurals again")], sources, runs, []);
        Assert.All(sections, section => Assert.Equal((1, 0, 1, 0L, GdrSectionStatus.NotRun), (section.Claims, section.ClaimsRun, section.ClaimsNotRun, section.Words, section.Status)));
    }

    [Fact]
    public void TheRemainderIsTheCorpusWordsNoWordsBlockReturnsReadAsOneQueryWithNoWordsHeld()
    {
        var (sources, runs, seams) = RunTwoSections();
        var seen = new List<CorpusFormsRequest>();
        var recording = seams with { Forms = (request, token) => { seen.Add(request); return seams.Forms(request, token); } };

        var remainder = GuideClaimCheck.Remainder(sources, runs, Path.Combine(_folder, "p.fwdata"), TimeSpan.FromSeconds(60), TestActors.Person, null, false, null, recording);

        Assert.Null(remainder.NotChecked);
        Assert.Equal((8L, 33L, 1L, 8L), (remainder.CorpusTypes, remainder.CorpusTokens, remainder.Types, remainder.Tokens));
        Assert.Equal((2, 0), (remainder.ClaimsCounted, remainder.ClaimsNotCounted));
        Assert.All(seen, request => Assert.Equal(1, request.Limit));
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void TheRemainderNamesWhyItIsNotCheckedWhenNoClaimRanOrTheClaimsReadDifferentCorpora()
    {
        var (sources, skipped, seams) = RunTwoSections(run: false);
        var none = GuideClaimCheck.Remainder(sources, skipped, Path.Combine(_folder, "p.fwdata"), TimeSpan.FromSeconds(60), TestActors.Person, null, false, null, seams);
        Assert.Null(none.Types);
        Assert.Contains("no claim ran", none.NotChecked, StringComparison.Ordinal);

        var (mixed, runs, mixedSeams) = RunTwoSections(secondLine: WordsLine.Replace("corpus:words.tsv", "corpus:other.tsv", StringComparison.Ordinal));
        var different = GuideClaimCheck.Remainder(mixed, runs, Path.Combine(_folder, "p.fwdata"), TimeSpan.FromSeconds(60), TestActors.Person, null, false, null, mixedSeams);
        Assert.Null(different.Types);
        Assert.Contains("2 different corpora", different.NotChecked, StringComparison.Ordinal);
    }

    [Fact]
    public void AGuideOfManySectionsPagesWithinTheReadBudgetAndEveryPageEndsAtTheLastSection()
    {
        var sections = Enumerable.Range(1, 400).Select(n => new GdrSectionCoverage($"GDR-{n}", $"Section {n}", 2, 2, 0, 1234, 56789, 100, 20, 3, 4, 5, 0, GdrSectionStatus.Current)).ToArray();
        var claims = sections.SelectMany(section => new[] { new GdrClaimRun("a", section.Gdr, "S", "ok", null, "m", 1, true, 1, 0, 0, 0, 0, 1, true, 0, [], 1.0) }).ToArray();
        var whole = new GdrCheckResponse(true, true, [], [], new GdrSyncCounts(400, 400, 0, 0, 0, [])) { Sections = sections, Claims = claims };

        var seen = 0;
        string? cursor = null;
        do
        {
            var outcome = SIL.Motif.Commands.ReadPaging.Page(whole, sections.Length, null, cursor, null, false, null, TestActors.Person, (all, offset, rows) => all.Window(offset, rows), (page, step) => page.WithNextStep(step),
                (page, receipt) => page with { Out = receipt }, null);
            var page = outcome.Value!;
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(SIL.Motif.Contract.Responses.ProjectionJson.Serialize(page)) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
            Assert.Equal(400, page.SectionsTotal);
            Assert.Equal(page.Sections!.Select(section => section.Gdr), page.Claims!.Select(claim => claim.Gdr));
            seen += page.Sections!.Count;
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        Assert.Equal(400, seen);
    }

    private static GdrCheckResponse Heavy(int sections, int findings, int subjects = 10)
    {
        var rows = Enumerable.Range(1, sections).Select(n => new GdrSectionCoverage($"GDR-{n}", $"Section {n}", 2, 2, 0, 1234, 56789, 100, 20, 3, 4, 5, 0, GdrSectionStatus.Current)).ToArray();
        var heavy = Enumerable.Range(1, findings).Select(n => new GdrSyncFinding("guide.claim-does-not-fit", new string('m', 250), $"GDR-{(n % sections) + 1}", "S", "word", subjects,
            Enumerable.Range(1, subjects).Select(k => $"subject{n}-{k}").ToArray())).ToArray();
        return new GdrCheckResponse(true, false, [], heavy, new GdrSyncCounts(sections, sections, 0, 0, 0, [])) { Sections = rows, Claims = [] };
    }

    private static int Emitted(GdrCheckResponse page) => System.Text.Encoding.UTF8.GetByteCount(SIL.Motif.Contract.Responses.ProjectionJson.Serialize(page)) + Environment.NewLine.Length;

    [Fact]
    public void ManyHeavyFindingsAreCappedPerPageAndCountedSoEveryPageStaysWithinTheBudget()
    {
        var whole = Heavy(sections: 6, findings: 60);
        var outcome = GdrQuery.PageCheck(whole, null, null, null, false, null, TestActors.Person, step => "guide check --claims --cursor " + step);
        var page = outcome.Value!;
        Assert.True(Emitted(page) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
        Assert.True(page.Findings.Count < 60);
        Assert.Equal(60 - page.Findings.Count, page.FindingsOmitted);
        Assert.Equal(60, whole.Findings.Count);
    }

    [Fact]
    public void AnExplicitLimitStillAnswersWithinTheBudgetWhenFindingsAreHeavy()
    {
        var outcome = GdrQuery.PageCheck(Heavy(sections: 40, findings: 80), 4, null, null, false, null, TestActors.Person, null);
        Assert.True(outcome.Succeeded);
        Assert.True(Emitted(outcome.Value!) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
        Assert.True(outcome.Value!.FindingsOmitted > 0);
    }

    [Fact]
    public void APageThatCannotFitIsRefusedWithGuideCheckOverBudgetAndNeverCut()
    {
        var outcome = GdrQuery.PageCheck(Heavy(sections: 200, findings: 0), 200, null, null, false, null, TestActors.Person, null);
        Assert.False(outcome.Succeeded);
        Assert.Equal("guide.check-over-budget", outcome.Refusal!.Code);
        Assert.Contains("--out", outcome.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOutFileKeepsEveryFindingWhileTheReplyIsCapped()
    {
        var file = Path.Combine(_folder, "check.json");
        var outcome = GdrQuery.PageCheck(Heavy(sections: 6, findings: 60), null, null, file, false, null, TestActors.Person, null);
        Assert.True(outcome.Succeeded);
        Assert.True(outcome.Value!.FindingsOmitted > 0);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(60, document.RootElement.GetProperty("findings").GetArrayLength());
    }

    [Fact]
    public void GuideClaimChecksLendStampedScratchFoldersAndRemoveThemOnReturn()
    {
        var tempRoot = Path.Combine(_folder, "scoped-temp");
        Directory.CreateDirectory(tempRoot);
        using var scope = SIL.Motif.Host.MachineScope.UseTempRoot(tempRoot);
        var observed = new List<(string FileName, string Folder, bool OwnerExists)>();
        var approvedFile = Path.Combine(_folder, "approved-outside.jsonl");
        File.WriteAllText(approvedFile, string.Join("\n",
            Oracle("cats", "cat/thing + s/PL"), Oracle("extra", "extra/thing")) + "\n");
        var wordsFile = Path.Combine(_folder, "words-lend.tsv");
        File.WriteAllText(wordsFile, "cats\t1\n");
        File.WriteAllText(Path.Combine(_folder, "grammar-lend.json"), "grammar");
        var builder = new Recorded(Line("cats", [Root("cat"), Pl()]) + "\n" + Line("extra", [Root("extra")]) + "\n");
        var cache = Path.Combine(_folder, "cache-lend");
        var seams = new GuideClaimCheck.Seams(Catalog: Catalog(), Forms: (request, token) =>
        {
            var fileName = Path.GetFileName(request.CorpusPath ?? string.Empty);
            if (fileName is "forms.tsv" or "outside.tsv")
            {
                var lentFolder = Path.GetDirectoryName(request.CorpusPath)!;
                observed.Add((fileName, lentFolder, File.Exists(lentFolder + ".owner")));
            }
            return CorpusQueryCommand.Forms(request, TestActors.Person, null, token, builder, cache, catalog: Catalog());
        });
        var source = Source("morph(PL)", examples: ["cats"], wordsLine:
            "motif query words --in corpus:words-lend.tsv --at file:grammar-lend.json --project p.fwdata --where 'form ~ \"(?<stem>.+)s$\"'");

        GuideClaimCheck.Check([source], Path.Combine(_folder, "p.fwdata"), run: true, TimeSpan.FromSeconds(60),
            TestActors.Person, null, approvedFile, buildIndex: false, seams);

        Assert.Contains(observed, entry => entry.FileName == "forms.tsv" && entry.OwnerExists);
        Assert.Contains(observed, entry => entry.FileName == "outside.tsv" && entry.OwnerExists);
        foreach (var (_, lentFolder, _) in observed)
        {
            Assert.StartsWith(tempRoot + Path.DirectorySeparatorChar, lentFolder, StringComparison.Ordinal);
            Assert.False(Directory.Exists(lentFolder));
            Assert.False(File.Exists(lentFolder + ".owner"));
        }
    }

    [Fact]
    public void ClaimsWithApprovedFileKeepFitWhenASenseOrSubSenseIsAddedOrKeyed()
    {
        var verbMsa = Id(1);
        var plMsa = Id(2);
        var stemEntry = Guid.Parse("00000000-0000-0000-0000-0000000000f1").ToString("D");
        var plEntry = Guid.Parse("00000000-0000-0000-0000-0000000000f2").ToString("D");
        var catalog = MorphCatalog.From(
        [
            new LexiconAnalysis(verbMsa, stemEntry, MorphKinds.Stem, "cat", "stem",
                [
                    new LexiconSense("00000000-0000-0000-0000-0000000000s1", new Dictionary<string, string?> { ["en"] = "see" }, "1"),
                    new LexiconSense("00000000-0000-0000-0000-0000000000s2", new Dictionary<string, string?> { ["en"] = "notice" }, "1.1"),
                    new LexiconSense("00000000-0000-0000-0000-0000000000s3", new Dictionary<string, string?> { ["en"] = "meet" }, "2"),
                ], Category: "V"),
            new LexiconAnalysis(plMsa, plEntry, MorphKinds.Inflectional, "s", "suffix",
                [new LexiconSense("00000000-0000-0000-0000-0000000000s4", new Dictionary<string, string?> { ["en"] = "PL" }, "1")],
                Category: "PL"),
        ], "en");
        var approvedFile = Path.Combine(_folder, "approved-subsenses.jsonl");
        File.WriteAllText(approvedFile, string.Join("\n",
            Oracle("cats", "cat/meet + s/PL"),
            Oracle("bats", "bat/notice + s/PL"),
            $$"""{"type": "dogs", "readings": [{"key": "x|{{verbMsa}} + x|{{plMsa}}", "class": "correct"}]}""") + "\n");
        var wordsFile = Path.Combine(_folder, "words-subsenses.tsv");
        File.WriteAllText(wordsFile, "cats\t5\nbats\t3\ndogs\t2\n");
        File.WriteAllText(Path.Combine(_folder, "grammar-subsenses.json"), "grammar");
        var builder = new Recorded(string.Join("\n",
            Line("cats", [Root("cat"), Pl()]),
            Line("bats", [Root("bat"), Pl()]),
            Line("dogs", [Root("dog"), Pl()])) + "\n");
        var cache = Path.Combine(_folder, "cache-subsenses");
        var seams = new GuideClaimCheck.Seams(Catalog: catalog, Forms: (request, token) =>
            CorpusQueryCommand.Forms(request, TestActors.Person, null, token, builder, cache, catalog: catalog));
        var source = Source("morph(notice) and morph(PL)", wordsLine:
            "motif query words --in corpus:words-subsenses.tsv --at file:grammar-subsenses.json --project p.fwdata --where 'form ~ \"(?<stem>.+)s$\"'");

        var (runs, findings) = GuideClaimCheck.Check([source], Path.Combine(_folder, "p.fwdata"), run: true,
            TimeSpan.FromSeconds(60), TestActors.Person, null, approvedFile, buildIndex: false, seams);

        var claim = Assert.Single(runs);
        Assert.Equal(GdrQueryBlockStatus.Ok, claim.Status);
        Assert.Equal(3L, claim.Fits);
        Assert.Equal(0L, claim.DoesNotFit);
        Assert.Equal(0L, claim.FitsUnverified);
        Assert.Empty(findings);
    }
}
