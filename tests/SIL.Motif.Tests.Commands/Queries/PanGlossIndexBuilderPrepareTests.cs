using SIL.Motif.Host.Platform;
using System.Text;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Generator;
using SIL.Motif.Host.PanGloss;
using Xunit;
using SIL.Motif.Tests.TestFixtures;
using System.Runtime.Versioning;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The real builder's grammar preparation, run against a fake <c>pangloss import --digest</c> so no real parser is needed.</summary>
// Both classes read and set HC_RSL, which is process-wide and part of the memo's key.
[Collection("parse-setting-environment")]
public sealed class PanGlossIndexBuilderPrepareTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("prepare-grammar-").FullName;

    private static readonly ParseLimitsUsed Limits = new(ParserWorkLimit.Default, 180_000, "test");

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private static string Snapshot(string form) =>
        $$$"""{"schema":"pangloss.snapshot","schemaVersion":3,"project":{"name":"p","vernacularWritingSystems":["se"]},"lexicon":{"entries":[{"guid":"a1","allomorphs":[{"guid":"b1","form":"{{{form}}}"}]}]}}""";

    // import <grammar> --digest: a snapshot is digested whole, a project by its first line and se.ldml.
    private string FakeParser(string body = null!)
    {
        var exe = Path.Combine(_folder, "fake-pangloss.sh");
        File.WriteAllText(exe, "#!/bin/sh\n" + (body ??
            "case \"$2\" in *.json) read=$(cat \"$2\");; *) read=\"$(head -n1 \"$2\")|$(cat \"$(dirname \"$2\")/WritingSystemStore/se.ldml\" 2>/dev/null)\";; esac\n" +
            "printf '{\"grammarDigest\":\"sha256:%s\",\"grammarDigestSemantics\":\"snapshot-grammar-sha256-v2\",\"complete\":true}\\n' \"$(printf '%s' \"$read\" | sha256sum | cut -c1-64)\"\n"));
        if (!HostPlatform.IsWindows) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return exe;
    }

    // For a script whose tests are about its batches.
    private static readonly string AnswersADigest = "if [ \"$1\" = import ]; then echo '{\"grammarDigest\":\"sha256:" + new string('a', 64) +
        "\",\"grammarDigestSemantics\":\"snapshot-grammar-sha256-v2\",\"complete\":true}'; exit 0; fi\n";

    private string DigestOf(PanGlossIndexBuilder builder, string grammar)
    {
        using var prepared = builder.Prepare(grammar, Path.Combine(_folder, "cache"), default);
        return prepared.Digest;
    }

    private string Project(string form, string exemplars)
    {
        var project = Directory.CreateDirectory(Path.Combine(_folder, "proj")).FullName;
        var fwdata = Path.Combine(project, "proj.fwdata");
        File.WriteAllText(fwdata, form + "\n<texts/>");
        var store = Directory.CreateDirectory(Path.Combine(project, "WritingSystemStore")).FullName;
        File.WriteAllText(Path.Combine(store, "se.ldml"), exemplars);
        return fwdata;
    }

    [RequiresNonWindowsFact]
    public void ASameSizeSameTimeRewriteOfASnapshotGrammarStillChangesTheDigest()
    {
        var builder = new PanGlossIndexBuilder(FakeParser(), Limits);
        var grammar = Path.Combine(_folder, "g.json");
        File.WriteAllText(grammar, Snapshot("tika"));
        var stamp = File.GetLastWriteTimeUtc(grammar);
        var before = DigestOf(builder, grammar);
        File.WriteAllText(grammar, Snapshot("tiki"));
        File.SetLastWriteTimeUtc(grammar, stamp);
        Assert.NotEqual(before, DigestOf(builder, grammar));
    }

    [RequiresNonWindowsFact]
    public void AWritingSystemStoreEditChangesTheDigestAndATextEditDoesNot()
    {
        var builder = new PanGlossIndexBuilder(FakeParser(), Limits);
        var fwdata = Project("tika", "[a i k t]");
        var before = DigestOf(builder, fwdata);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fwdata)!, "WritingSystemStore", "se.ldml"), "[a i k t s]");
        Assert.NotEqual(before, DigestOf(builder, fwdata));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fwdata)!, "WritingSystemStore", "se.ldml"), "[a i k t]");
        File.WriteAllText(fwdata, "tika\n<texts>another text, another segment guid</texts>");
        Assert.Equal(before, DigestOf(builder, fwdata));
    }

    [RequiresNonWindowsFact]
    public void TheDigestStandsForWhatTheParserIsRunOnEvenIfTheProjectChangesAfterwards()
    {
        var builder = new PanGlossIndexBuilder(FakeParser(), Limits);
        var fwdata = Project("tika", "[a]");
        var cache = Path.Combine(_folder, "cache");
        using var prepared = builder.Prepare(fwdata, cache, default);
        File.WriteAllText(fwdata, "tiki\n<texts/>");
        prepared.Take();
        var parsed = prepared.Path;
        File.WriteAllText(fwdata, "tikk\n<texts/>");
        Assert.StartsWith("tiki", File.ReadAllText(parsed));
        Assert.Equal(DigestOf(builder, parsed), prepared.Digest);
        prepared.Dispose();
        Assert.False(Directory.Exists(Path.GetDirectoryName(parsed)!));
    }

    [RequiresNonWindowsFact]
    public void AFailedImportIsNoStoredParseForALookupAndAnIndexFailureForABuild()
    {
        var builder = new PanGlossIndexBuilder(FakeParser("echo 'fatal import issue' >&2\nexit 1\n"), Limits);
        var fwdata = Project("tika", "[a]");
        var cache = Path.Combine(_folder, "cache");
        Assert.Null(RealizesParseIndexCache.TryLoad(cache, fwdata, ["tikas"], builder, default));
        Assert.Throws<RealizesIndexException>(() => RealizesParseIndexCache.GetOrBuild(cache, fwdata, ["tikas"], builder, _ => { }, default));
    }

    [RequiresNonWindowsFact]
    public void AnIndexRunsOnlyImportAndBatchWithItsOwnOptionsAndSettingsAndQueuesForNoParserSlot()
    {
        var calls = Path.Combine(_folder, "calls.txt");
        var exe = FakeParser("if [ \"$1\" = --version ]; then echo 'pangloss 0.50.0'; exit 0; fi\n" +
            "echo \"$HC_RSL $*\" >> \"" + calls + "\"\n" +
            AnswersADigest +
            "while [ $# -gt 0 ]; do case \"$1\" in --analyses) out=\"$2\";; esac; shift; done\n: > \"$out\"\n");
        using var admissions = PanGlossSlotWait.Collect();
        using (TestProcessEnvironment.Set("HC_RSL", "7"))
        {
            var builder = new PanGlossIndexBuilder(exe, new ParseLimitsUsed(new ParserWorkLimit(500), 7000, "t"));
            using var prepared = builder.Prepare(Project("tika", "a"), Path.Combine(_folder, "cache"), default);
            var analyses = builder.Build(prepared.Path, ["tika"], null, default);
            var work = Path.GetDirectoryName(analyses)!;
            Assert.Equal(["analyses.jsonl", "words.txt"], Directory.GetFiles(work).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Directory.Delete(work, true);
        }

        var lines = File.ReadAllLines(calls);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("7 import ", lines[0]);
        Assert.StartsWith("7 batch ", lines[1]);
        foreach (var option in new[] { "--work-cap 500", "--word-timeout-ms 7000", "--morph-spans", "--rules-fired",
                     $"--threads {Math.Clamp(Environment.ProcessorCount / 2, 1, 4)}" })
            Assert.Contains(option, lines[1]);
        Assert.DoesNotContain("--work-columns", lines[1]);
        Assert.Empty(admissions.Entries);
    }

    [RequiresNonWindowsFact]
    public void TheParserSettingEnvironmentIsPartOfTheParserIdentity()
    {
        var exe = FakeParser();
        var plain = new PanGlossIndexBuilder(exe, Limits).Identity;
        using (TestProcessEnvironment.Set("HC_RSL", "7"))
            Assert.NotEqual(plain, new PanGlossIndexBuilder(exe, Limits).Identity);
        Assert.Equal(plain, new PanGlossIndexBuilder(exe, Limits).Identity);
    }

    [RequiresNonWindowsFact]
    public void TheParseLimitsArePartOfTheParserIdentity()
    {
        var exe = FakeParser();
        var plain = new PanGlossIndexBuilder(exe, Limits).Identity;
        Assert.Equal(plain, new PanGlossIndexBuilder(exe, Limits with { Source = "elsewhere" }).Identity);
        Assert.NotEqual(plain, new PanGlossIndexBuilder(exe, Limits with { Work = 1_000_000 }).Identity);
        // The time net is a safety stop that moves with every Assessment, so it is not part of the identity.
        Assert.Equal(plain, new PanGlossIndexBuilder(exe, Limits with { TimeoutMs = 30_000 }).Identity);
        Assert.Equal(plain, new PanGlossIndexBuilder(exe, Limits with { TimeoutMs = null }).Identity);
        var withSecond = Limits with { SecondPass = new ParsePassLimits(new ParserWorkLimit(200_000_000), 1_800_000) };
        Assert.NotEqual(plain, new PanGlossIndexBuilder(exe, withSecond).Identity);
        Assert.Equal(new PanGlossIndexBuilder(exe, withSecond).Identity,
            new PanGlossIndexBuilder(exe, withSecond with { SecondPass = new ParsePassLimits(new ParserWorkLimit(200_000_000), 5) }).Identity);
        Assert.NotEqual(new PanGlossIndexBuilder(exe, withSecond).Identity,
            new PanGlossIndexBuilder(exe, withSecond with { SecondPass = new ParsePassLimits(new ParserWorkLimit(300_000_000), 1_800_000) }).Identity);
        Assert.NotEqual(plain, new PanGlossIndexBuilder(exe, Limits with { Work = ParserWorkLimit.Unbounded, TimeoutMs = null }).Identity);
    }

    [Fact]
    public void EveryRunThatDidNotCompleteIsRefusedInItsOwnWords()
    {
        var import = new PanGlossRequest.Import("p.fwdata", "out.json");
        var batch = new PanGlossRequest.Batch("g.json", ["a"], null);
        var kill = new PanGlossMemoryKill(1UL << 30, null);
        (PanGlossRequest Request, PanGlossOutcome Outcome, string Expected)[] cases =
        [
            (import, new PanGlossOutcome.Unavailable("Could not start it.") { StartFailure = "no exec bit" },
                "pangloss import did not start: no exec bit"),
            (batch, new PanGlossOutcome.MemoryLimit(kill),
                "pangloss batch was stopped by the memory ceiling and wrote no result. " + kill.Describe()),
            (import, new PanGlossOutcome.Incomplete("nothing written", "why"),
                "pangloss import exited 0 and wrote no grammar. why"),
            (batch, new PanGlossOutcome.Incomplete("raw", "")
                { Cause = PanGlossIncompleteCause.Infrastructure, TerminationUnconfirmed = true },
                "pangloss batch was still running after it was stopped, so the cancel is not complete."),
            (batch, new PanGlossOutcome.Incomplete("Could not retain invocation evidence: disk gone", "")
                { Cause = PanGlossIncompleteCause.Infrastructure },
                "Could not retain invocation evidence: disk gone"),
        ];
        foreach (var (request, outcome, expected) in cases)
            Assert.Equal(expected, PanGlossIndexBuilder.RefusalText(request,
                request is PanGlossRequest.Import ? "grammar" : "analyses", outcome).TrimEnd());
    }

    [Fact]
    public void OnlyTheParseIndexAndDigestReadsRunPanGlossWithoutAMachineSlot()
    {
        var source = Path.Combine(RepoPaths.FindRepoRoot(), "src");
        IEnumerable<string> Naming(string text) => Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(file => Enumerable.Repeat(Path.GetFileName(file), File.ReadAllText(file).Split(text).Length - 1))
            .Order(StringComparer.Ordinal);

        // The declaration and the one call, which serves the parse index and the digest read.
        Assert.Equal(["PanGlossIndexBuilder.cs", "PanGlossInvoker.cs"], Naming("RunUnadmittedAsync"));
        // The digest read's declaration and callers: the parse index, Apply, an earlier save, and check-before cache.
        Assert.Equal(["CheckBeforeCache.cs", "EarlierSave.cs", "PanGlossIndexBuilder.cs", "PanGlossIndexBuilder.cs", "ProposalApplyRunner.cs"],
            Naming("ReadGrammarDigest("));
        Assert.Equal(TimeSpan.FromMinutes(2), PanGlossGrammarDigest.DefaultTimeout);
    }

    [RequiresNonWindowsTheory]
    [InlineData("not json", true)]
    [InlineData("""{"grammarDigestSemantics":"snapshot-grammar-sha256-v2","complete":true}""", true)]
    [InlineData("""{"grammarDigest":"","grammarDigestSemantics":"snapshot-grammar-sha256-v2","complete":true}""", true)]
    [InlineData("""{"grammarDigest":"sha256:0000000000000000000000000000000000000000000000000000000000000000","grammarDigestSemantics":"other-semantics-v9","complete":true}""", true)]
    [InlineData("""{"grammarDigest":"sha256:0000000000000000000000000000000000000000000000000000000000000000","grammarDigestSemantics":"snapshot-grammar-sha256-v2","complete":false}""", false)]
    public void ReadGrammarDigestRejectsMalformedOrEmptyAnswersAndMarksIncompleteOnes(string output, bool throws)
    {
        var exe = FakeParser($"printf '%s\\n' '{output}'\n");
        var fwdata = Project("tika", "[a]");
        if (throws)
            Assert.Throws<RealizesIndexException>(() => PanGlossIndexBuilder.ReadGrammarDigest(exe, fwdata, "test-digest", default));
        else
            Assert.False(PanGlossIndexBuilder.ReadGrammarDigest(exe, fwdata, "test-digest", default).Whole);
    }

    [Fact]
    public void AProjectWithNoStoreReadsUnderTheDefaultLimitsAndSaysSo()
    {
        var limits = ParseReadLimits.For(Path.Combine(_folder, "none.fwdata"), null, null);
        Assert.Equal(ParserWorkLimit.Default, limits.Work);
        Assert.NotNull(limits.TimeoutMs);
        Assert.Contains("default", limits.Source);
    }

    // Records each batch's arguments and caps the word at a --work-cap of 1000 or less.
    private string LimitAwareParser()
    {
        var exe = Path.Combine(_folder, "limit-aware.sh");
        File.WriteAllText(exe, "#!/bin/sh\n" +
            "if [ \"$1\" = \"--version\" ]; then echo 'pangloss 0.50.0'; exit 0; fi\n" + AnswersADigest +
            "echo \"$@\" >> \"" + _folder + "/batch-args.txt\"\n" +
            "cap=''\ntime=''\nwhile [ $# -gt 0 ]; do\n  case \"$1\" in --work-cap) cap=\"$2\";; --word-timeout-ms) time=\"$2\";; --analyses) out=\"$2\";; esac\n  shift\ndone\n" +
            "timed=false\nif [ -n \"$time\" ] && [ \"$time\" -le 1000 ]; then timed=true; fi\ncapped=false\nif [ \"$cap\" != unbounded ] && [ \"$cap\" -le 1000 ]; then capped=true; fi\n" +
            "printf '{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"slowword\",\"elapsedMs\":0,\"capped\":%s,\"timedOut\":%s,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}\\n' \"$capped\" \"$timed\" > \"$out\"\n");
        if (!HostPlatform.IsWindows) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return exe;
    }

    private IndexedStatus? StatusUnder(string exe, ParseLimitsUsed limits)
    {
        var grammar = Path.Combine(_folder, "g.json");
        File.WriteAllText(grammar, Snapshot("tika"));
        var built = RealizesParseIndexCache.GetOrBuild(Path.Combine(_folder, "cache"), grammar, ["slowword"],
            new PanGlossIndexBuilder(exe, limits), _ => { }, default);
        return built.Index.Get("slowword")?.Status;
    }

    [RequiresNonWindowsFact]
    public void ABatchRunsUnderTheLimitsItWasGivenAndASlowWordCapsUnderTheTrialsLimitsOnly()
    {
        var exe = LimitAwareParser();

        // A Trial's frozen limits cap the word; the project default does not, through one cache folder.
        Assert.Equal(IndexedStatus.Capped, StatusUnder(exe, new ParseLimitsUsed(new ParserWorkLimit(500), 7000, "frozen by Trial job j")));
        Assert.Equal(IndexedStatus.Ok, StatusUnder(exe, new ParseLimitsUsed(ParserWorkLimit.Default, 180_000, "current")));

        var batches = File.ReadAllLines(Path.Combine(_folder, "batch-args.txt"));
        Assert.Equal(2, batches.Length);
        Assert.Contains("--work-cap 500 ", batches[0] + " ");
        Assert.Contains("--word-timeout-ms 7000", batches[0]);
        Assert.Contains("--work-cap 20000000", batches[1]);
        Assert.Contains("--word-timeout-ms 180000", batches[1]);
    }

    [RequiresNonWindowsFact]
    public void AnUnboundedLimitPassesUnboundedAndNoWordTimeout()
    {
        var exe = LimitAwareParser();

        Assert.Equal(IndexedStatus.Ok, StatusUnder(exe, new ParseLimitsUsed(ParserWorkLimit.Unbounded, null, "test")));

        var batch = File.ReadAllText(Path.Combine(_folder, "batch-args.txt"));
        Assert.Contains("--work-cap unbounded", batch);
        Assert.DoesNotContain("--word-timeout-ms", batch);
    }

    [RequiresNonWindowsFact]
    public void AWordCappedAtTheFirstLimitsButFinishedAtTheSecondPassesIsParsedNotCapped()
    {
        var exe = LimitAwareParser();
        var twoPass = new ParseLimitsUsed(new ParserWorkLimit(500), 7000, "frozen by Trial job j") { SecondPass = new ParsePassLimits(new ParserWorkLimit(5000), 70_000) };

        Assert.Equal(IndexedStatus.Ok, StatusUnder(exe, twoPass));

        var batches = File.ReadAllLines(Path.Combine(_folder, "batch-args.txt"));
        Assert.Equal(2, batches.Length);
        Assert.Contains("--work-cap 500 ", batches[0] + " ");
        Assert.Contains("--work-cap 5000 ", batches[1] + " ");
        Assert.Contains("--word-timeout-ms 70000", batches[1]);
    }

    [RequiresNonWindowsFact]
    public void AWordStillCappedAtTheSecondPassStaysCappedAndAFinishedWordIsNotParsedTwice()
    {
        var exe = LimitAwareParser();
        var stillCapped = new ParseLimitsUsed(new ParserWorkLimit(500), 7000, "j") { SecondPass = new ParsePassLimits(new ParserWorkLimit(800), 70_000) };
        Assert.Equal(IndexedStatus.Capped, StatusUnder(exe, stillCapped));
        File.Delete(Path.Combine(_folder, "batch-args.txt"));
        Assert.Equal(IndexedStatus.Ok, StatusUnder(exe, new ParseLimitsUsed(new ParserWorkLimit(5_000_000), 7000, "j") { SecondPass = new ParsePassLimits(new ParserWorkLimit(50_000_000), 70_000) }));

        // The word finished at the first limits, so there is nothing to stop and no second batch.
        Assert.Single(File.ReadAllLines(Path.Combine(_folder, "batch-args.txt")));
    }

    [RequiresNonWindowsFact]
    public void ANewTimeNetNeitherRebuildsTheIndexNorServesATimeoutParsedUnderAShorterOne()
    {
        var exe = LimitAwareParser();
        var args = Path.Combine(_folder, "batch-args.txt");

        Assert.Equal(IndexedStatus.TimedOut, StatusUnder(exe, new ParseLimitsUsed(ParserWorkLimit.Default, 500, "a")));
        Assert.Single(File.ReadAllLines(args));

        // A longer net: the same cached index, but its timed-out word is parsed again under the longer net.
        Assert.Equal(IndexedStatus.Ok, StatusUnder(exe, new ParseLimitsUsed(ParserWorkLimit.Default, 5000, "b")));
        var second = File.ReadAllLines(args);
        Assert.Equal(2, second.Length);
        Assert.Contains("--word-timeout-ms 5000", second[1]);

        // A shorter or equal net serves the index as it is.
        Assert.Equal(IndexedStatus.Ok, StatusUnder(exe, new ParseLimitsUsed(ParserWorkLimit.Default, 500, "c")));
        Assert.Equal(IndexedStatus.Ok, StatusUnder(exe, new ParseLimitsUsed(ParserWorkLimit.Default, 5000, "d")));
        Assert.Equal(2, File.ReadAllLines(args).Length);
    }

    [RequiresNonWindowsFact]
    public void ATimeoutUnderTheSameNetIsServedAndParsedAgainOnTheNextHit()
    {
        var exe = LimitAwareParser();
        var limits = new ParseLimitsUsed(ParserWorkLimit.Default, 500, "a");

        Assert.Equal(IndexedStatus.TimedOut, StatusUnder(exe, limits));
        Assert.Equal(IndexedStatus.TimedOut, StatusUnder(exe, limits with { TimeoutMs = 400 }));

        // The second hit parsed the timed-out word again, so the parser ran twice.
        Assert.Equal(2, File.ReadAllLines(Path.Combine(_folder, "batch-args.txt")).Length);
    }

    [UnsupportedOSPlatform("windows")]
    [RequiresNonWindowsFact]
    public void AnUnansweredWordParsedAgainUnderAShorterNetIsNeverServedAsParsedUnderTheLongerOne()
    {
        var exe = Path.Combine(_folder, "lost-word.sh");
        var words = _folder + "/words-seen.txt";
        File.WriteAllText(exe, "#!/bin/sh\n" +
            "if [ \"$1\" = \"--version\" ]; then echo 'pangloss 0.50.0'; exit 0; fi\n" + AnswersADigest +
            "time=''\nwordsfile=\"$3\"\nwhile [ $# -gt 0 ]; do\n  case \"$1\" in --word-timeout-ms) time=\"$2\";; --analyses) out=\"$2\";; esac\n  shift\ndone\n" +
            "timed=false\nif [ -n \"$time\" ] && [ \"$time\" -le 1000 ]; then timed=true; fi\n: > \"$out\"\n" +
            "while read -r w; do\n  if [ \"$w\" = lostword ] && [ ! -e \"" + _folder + "/first-done\" ]; then continue; fi\n" +
            "  printf '{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"%s\",\"elapsedMs\":0,\"capped\":false,\"timedOut\":%s,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}\\n' \"$w\" \"$timed\" >> \"$out\"\ndone < \"$wordsfile\"\n" +
            "touch \"" + _folder + "/first-done\"\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var grammar = Path.Combine(_folder, "g.json");
        File.WriteAllText(grammar, Snapshot("tika"));
        var cache = Path.Combine(_folder, "cache");
        IndexedStatus? Read(int net) => RealizesParseIndexCache.GetOrBuild(cache, grammar, ["slowword", "lostword"],
            new PanGlossIndexBuilder(exe, new ParseLimitsUsed(ParserWorkLimit.Default, net, "t")), _ => { }, default).Index.Get("lostword")?.Status;

        // The lost word gets no answer under 30 s; under 0.5 s it is parsed again and times out.
        Assert.Equal(IndexedStatus.Failed, Read(30_000));
        Assert.Equal(IndexedStatus.TimedOut, Read(500));
        // The index now records 0.5 s, so a 5 s read parses the word again.
        Assert.Equal(IndexedStatus.Ok, Read(5000));
    }

    [RequiresNonWindowsFact]
    public void TheNetRecordIsWrittenThroughATempFileThatIsMovedAndNeverLeftBehind()
    {
        var exe = LimitAwareParser();
        Assert.Equal(IndexedStatus.TimedOut, StatusUnder(exe, new ParseLimitsUsed(ParserWorkLimit.Default, 500, "a")));
        var cache = Path.Combine(_folder, "cache");
        Assert.NotEmpty(Directory.GetFiles(cache, "*.net"));
        Assert.Empty(Directory.GetFiles(cache, "*.tmp"));
    }
}
