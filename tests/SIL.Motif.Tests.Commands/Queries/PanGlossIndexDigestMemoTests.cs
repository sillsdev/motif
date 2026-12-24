using System.Runtime.Versioning;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>A project that did not change keys and parses without another <c>pangloss import</c>; the fake parser logs each child.</summary>
[UnsupportedOSPlatform("windows")]
// Both classes read and set HC_RSL, which is process-wide and part of the memo's key.
[Collection("parse-setting-environment")]
public sealed class PanGlossIndexDigestMemoTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("digest-memo-").FullName;

    private static readonly ParseLimitsUsed Limits = new(ParserWorkLimit.Default, 180_000, "test");

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private string Cache => Path.Combine(_folder, "cache");
    private string Fwdata => Path.Combine(_folder, "proj", "proj.fwdata");
    private string Ldml => Path.Combine(_folder, "proj", "WritingSystemStore", "se.ldml");

    // The grammar is the first line and the writing system; a marker file makes one digest run edit the project.
    private string FakeParser(string name = "fake-pangloss.sh", string comment = "")
    {
        var exe = Path.Combine(_folder, name);
        File.WriteAllText(exe, "#!/bin/sh\n# " + comment + "\n" +
            "if [ \"$1\" = \"--version\" ]; then echo 'pangloss 0.50.0'; exit 0; fi\n" +
            "echo \"$1\" >> \"" + _folder + "/calls.txt\"\n" +
            "if [ \"$1\" = import ]; then\n" +
            "  echo \"$*\" >> \"" + _folder + "/imports.txt\"\n" +
            "  if [ -e \"" + _folder + "/digest-fails\" ]; then echo 'fatal import issue' >&2; exit 1; fi\n" +
            "  form=$(head -n1 \"$2\")\n  ldml=$(tr -d '\"\\n' < \"$(dirname \"$2\")/WritingSystemStore/se.ldml\")\n" +
            "  whole=true\n" +
            "  if [ -e \"" + _folder + "/warn\" ]; then whole=false; echo \"  Writing-system data for FieldWorks project 'proj' could not be read.\" >&2; fi\n" +
            "  semantics=snapshot-grammar-sha256-v1\n" +
            "  if [ -e \"" + _folder + "/other-semantics\" ]; then semantics=snapshot-grammar-sha256-v2; fi\n" +
            "  printf '{\"grammarDigest\":\"sha256:%s\",\"grammarDigestSemantics\":\"%s\",\"complete\":%s}\\n' \"$(printf '%s|%s' \"$form\" \"$ldml\" | sha256sum | cut -c1-64)\" $semantics $whole\n" +
            "  if [ -e \"" + _folder + "/change-and-back\" ]; then f=$(cat \"" + _folder + "/change-and-back\"); rm \"" + _folder + "/change-and-back\"; cp \"$f\" \"$f.was\"; echo other >> \"$f\"; cat \"$f.was\" > \"$f\"; rm \"$f.was\"; fi\n" +
            "  if [ -e \"" + _folder + "/edit-during-import\" ]; then rm \"" + _folder + "/edit-during-import\"; echo edited >> \"$2\"; fi\n" +
            "  exit 0\nfi\n" +
            "if [ -e \"" + _folder + "/save-during-batch\" ]; then printf 'tiki\\n<texts/>\\n' > \"$(cat \"" + _folder + "/save-during-batch\")\"; rm \"" + _folder + "/save-during-batch\"; fi\n" +
            "echo \"$2\" >> \"" + _folder + "/batched.txt\"\ncat \"$2\" > \"" + _folder + "/parsed.txt\"\n" +
            "if [ -e \"" + _folder + "/warn-batch\" ]; then echo \"warning: Writing-system data for FieldWorks project 'proj' could not be read.\" >&2; fi\n" +
            "words=\"$3\"\nwhile [ $# -gt 0 ]; do case \"$1\" in --analyses) out=\"$2\";; esac; shift; done\n: > \"$out\"\n" +
            // The failures a parse meets, in memory or on disk, each after a partial line.
            "case \"$out\" in */memory/*) at=memory;; *) at=disk;; esac\n" +
            "if [ -e \"" + _folder + "/$at-full\" ]; then printf partial >> \"$out\"; echo 'Error: No space left on device (os error 28)' >&2; exit 1; fi\n" +
            "if [ -e \"" + _folder + "/$at-killed\" ]; then printf partial >> \"$out\"; kill -9 $$; fi\n" +
            "if [ -e \"" + _folder + "/$at-refuses\" ]; then echo 'bad grammar' >&2; exit 1; fi\n" +
            "while read -r w; do\n" +
            "  printf '{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"%s\",\"elapsedMs\":0,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[],\"unavailable\":[]}\\n' \"$w\" >> \"$out\"\n" +
            "done < \"$words\"\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return exe;
    }

    private void Project(string form = "tika", string exemplars = "[a i k t]")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Ldml)!);
        File.WriteAllText(Fwdata, form + "\n<texts/>\n");
        File.WriteAllText(Ldml, exemplars);
    }

    private ParseIndexAt Query(string? exe = null, string[]? words = null) =>
        RealizesParseIndexCache.GetOrBuild(Cache, Fwdata, words ?? ["tikas"], new PanGlossIndexBuilder(exe ?? FakeParser(), Limits), _ => { }, default);

    private int Runs(string command) => File.ReadAllLines(Path.Combine(_folder, "calls.txt")).Count(line => line == command);

    private static byte[] Bytes(ParseIndexAt at)
    {
        using var stream = new MemoryStream();
        at.Index.Write(stream);
        return stream.ToArray();
    }

    private string[] Entries() => Directory.GetFiles(Cache, "*.grammar-digest");

    [RequiresNonWindowsFact]
    public void ASecondIdenticalQueryImportsNothingAndAnswersTheSame()
    {
        Project();
        var first = Query();
        var second = Query();
        Assert.Equal(1, Runs("import"));
        Assert.Equal(1, Runs("batch"));
        Assert.False(second.Built);
        Assert.Equal(first.GrammarDigest, second.GrammarDigest);
        Assert.Equal(Bytes(first), Bytes(second));
    }

    [RequiresNonWindowsFact]
    public void AStoredLookupOfAnUnchangedProjectImportsNothing()
    {
        Project();
        Query();
        Assert.NotNull(RealizesParseIndexCache.TryLoad(Cache, Fwdata, ["tikas"], new PanGlossIndexBuilder(FakeParser(), Limits), default));
        Assert.Equal(1, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void ARewriteOfTheProjectWithTheSameSizeAndTimeImportsAgain()
    {
        Project();
        var first = Query();
        var stamp = File.GetLastWriteTimeUtc(Fwdata);
        Project("tiki");
        File.SetLastWriteTimeUtc(Fwdata, stamp);
        Assert.NotEqual(first.GrammarDigest, Query().GrammarDigest);
        Assert.Equal(2, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void AWritingSystemStoreEditImportsAgain()
    {
        Project();
        var first = Query();
        File.WriteAllText(Ldml, "[a i k t s]");
        Assert.NotEqual(first.GrammarDigest, Query().GrammarDigest);
        Assert.Equal(2, Runs("import"));
    }

    // A render cannot build, so only an identity the memo missed imports before the refusal.
    private void RenderRefusesAfterImporting(string? exe = null)
    {
        var render = new NoBuildIndexBuilder(() => new PanGlossIndexBuilder(exe ?? FakeParser(), Limits));
        Assert.Throws<SIL.Motif.Contract.Query.QueryRefusalException>(() =>
            RealizesParseIndexCache.GetOrBuild(Cache, Fwdata, ["tikas"], render, _ => { }, default));
        Assert.Equal(2, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void AnotherParserBuildImportsAgain()
    {
        Project();
        Query();
        RenderRefusesAfterImporting(FakeParser("newer.sh", "a newer build"));
    }

    [RequiresNonWindowsFact]
    public void AnotherParserSettingImportsAgain()
    {
        Project();
        Query();
        using (TestProcessEnvironment.Set("HC_RSL", "off")) RenderRefusesAfterImporting();
    }

    [Fact]
    public void ABackupAndAProjectOfTheSameBytesHaveDifferentIdentities()
    {
        Project();
        var backup = Path.ChangeExtension(Fwdata, ".fwbackup");
        File.Copy(Fwdata, backup);
        var none = new Dictionary<string, string>();
        Assert.NotEqual(GrammarDigestMemo.IdentityOf(Fwdata, () => "parser", none), GrammarDigestMemo.IdentityOf(backup, () => "parser", none));
    }

    // The second digest run, of a private copy nothing else writes, is the one kept.
    private void AssertTheDisturbedReadWasAskedAgainOfACopy()
    {
        var asked = File.ReadAllLines(Path.Combine(_folder, "imports.txt"));
        Assert.Equal(2, asked.Length);
        Assert.Equal($"import {Fwdata} --digest", asked[0]);
        Assert.NotEqual(asked[0], asked[1]);
    }

    [RequiresNonWindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInputChangedAndPutBackDuringTheDigestIsAskedAgainOfACopy(bool writingSystem)
    {
        Project();
        var input = writingSystem ? Ldml : Fwdata;
        File.SetLastWriteTimeUtc(input, DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(Path.Combine(_folder, "change-and-back"), input);
        Query();
        AssertTheDisturbedReadWasAskedAgainOfACopy();
    }

    [RequiresNonWindowsFact]
    public void AnImportThatCouldNotReadTheWritingSystemsStoresNothing()
    {
        Project();
        File.WriteAllText(Path.Combine(_folder, "warn"), "");
        Query();
        Assert.Empty(Entries());
    }

    [Fact]
    public void HashingTheSourceLetsAnotherHandleWriteIt()
    {
        Project();
        using var fwdata = new FileStream(Fwdata, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        using var ldml = new FileStream(Ldml, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.StartsWith("sha256:", SIL.Motif.Host.PanGloss.BatchInvocationEvidence.DigestSource(Fwdata));
    }

    [RequiresNonWindowsFact]
    public void ADamagedEntryImportsAgainAndAnswersTheSame()
    {
        Project();
        var first = Query();
        File.WriteAllText(Assert.Single(Entries()), "sha256:12");
        var second = Query();
        Assert.Equal(2, Runs("import"));
        Assert.Equal(first.GrammarDigest, second.GrammarDigest);
        Query();
        Assert.Equal(2, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void AProjectEditedDuringTheDigestIsKeyedByTheCopyItIsParsedFrom()
    {
        Project();
        File.WriteAllText(Path.Combine(_folder, "edit-during-import"), "");
        var first = Query();
        AssertTheDisturbedReadWasAskedAgainOfACopy();
        Assert.Equal(first.GrammarDigest, Query().GrammarDigest);
        Assert.Equal(2, Runs("import"));
    }

    private string LastBatched => File.ReadAllLines(Path.Combine(_folder, "batched.txt"))[^1];

    [RequiresNonWindowsFact]
    public void ANewStateAsksOnlyForADigestAndWritesNoGrammar()
    {
        Project();
        Query();
        Assert.Equal($"import {Fwdata} --digest", Assert.Single(File.ReadAllLines(Path.Combine(_folder, "imports.txt"))));
        Assert.Empty(Directory.GetFiles(_folder, "*.json", SearchOption.AllDirectories));
        Assert.EndsWith("proj.fwdata", LastBatched);
        Assert.NotEqual(Fwdata, LastBatched);
        Assert.False(File.Exists(LastBatched));
    }

    [RequiresNonWindowsFact]
    public void AGrammarChangeGivesANewState()
    {
        Project();
        var first = Query();
        Project("tiki");
        var second = Query();
        Assert.NotEqual(first.GrammarDigest, second.GrammarDigest);
        Assert.True(second.Built);
        Assert.Equal(2, Entries().Length);
    }

    [RequiresNonWindowsTheory]
    [InlineData("digest-fails", "pangloss import exited 1 and wrote no grammar digest. fatal import issue")]
    [InlineData("other-semantics", "follows the rule 'snapshot-grammar-sha256-v2'")]
    public void ADigestTheParserCannotGiveIsARefusalAndNothingIsParsed(string marker, string expected)
    {
        Project();
        File.WriteAllText(Path.Combine(_folder, marker), "");
        var refusal = Assert.ThrowsAny<Exception>(() => Query());
        Assert.Contains(expected, refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, File.ReadAllLines(Path.Combine(_folder, "calls.txt")).Count(line => line == "batch"));
    }

    [RequiresNonWindowsFact]
    public void AProjectCopyThatCanShareItsBlocksOnDiskStaysOutOfMemory()
    {
        var memory = Path.Combine(_folder, "memory");
        using var lent = RamScratch.Use(memory, diskShares: true);
        Project();
        Query();
        Assert.DoesNotContain("/memory/", LastBatched);
    }

    [RequiresNonWindowsFact]
    public void AQueryMakesItsProjectCopyOnlyAfterTheWaitForAnotherBuild()
    {
        Project();
        Query();
        var words = new[] { "itkas" };
        var builder = new CountsTakes(new PanGlossIndexBuilder(FakeParser(), Limits));
        using var keyed = builder.Inner.Prepare(Fwdata, Cache, default);
        var path = Path.Combine(Cache, RealizesParseIndexCache.KeyFor(keyed.Digest, words, builder.Identity));
        var held = BuildLock.Acquire(path, Fwdata, null, 1, _ => { }, BuildWaiting.Default, default);
        int? takenWhileWaiting = null;
        var built = RealizesParseIndexCache.GetOrBuild(Cache, Fwdata, words, builder, notice =>
        {
            if (takenWhileWaiting is not null || !notice.Contains("waiting", StringComparison.Ordinal)) return;
            takenWhileWaiting = builder.Takes;
            held!.Dispose();
        }, default);
        Assert.Equal(0, takenWhileWaiting);
        Assert.Equal(1, builder.Takes);
        Assert.True(built.Built);
    }

    private sealed class CountsTakes(PanGlossIndexBuilder inner) : IRealizesIndexBuilder
    {
        public PanGlossIndexBuilder Inner => inner;
        public int Takes { get; private set; }
        public string Identity => ((IRealizesIndexBuilder)inner).Identity;

        public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken)
        {
            var real = inner.Prepare(grammarPath, cacheRoot, cancellationToken);
            return new PreparedGrammar(real.Digest, () =>
            {
                Takes++;
                real.Take();
                return real;
            });
        }

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
            inner.Build(grammarPath, words, progress, cancellationToken);
    }

    [RequiresNonWindowsFact]
    public void AProjectReadInPartIsParsedFromACopyAndItsDigestIsNotRemembered()
    {
        Project();
        File.WriteAllText(Path.Combine(_folder, "warn"), "");
        File.WriteAllText(Path.Combine(_folder, "warn-batch"), "");
        Assert.True(Query().Built);
        Assert.NotEqual(Fwdata, LastBatched);
        Assert.False(File.Exists(LastBatched));
        Assert.Empty(Entries());
    }

    [RequiresNonWindowsFact]
    public void AProjectWithAWritingSystemThatCannotBeOpenedIsStillParsedAndTheAnswerNamesTheFile()
    {
        Project();
        File.SetUnixFileMode(Ldml, UnixFileMode.None);
        var answered = Query();
        Assert.True(answered.Built);
        Assert.NotEqual(Fwdata, LastBatched);
        Assert.Contains("WritingSystemStore/se.ldml could not be opened, so the grammar was read without it and words may parse differently.",
            answered.Note);
        Assert.Contains("run the query again", answered.Note);
    }

    [RequiresNonWindowsFact]
    public void NeitherTheDigestNorTheIndexOfAParseWithoutAWritingSystemIsRemembered()
    {
        Project();
        File.SetUnixFileMode(Ldml, UnixFileMode.None);
        var without = Query();
        Assert.True(Query().Built);
        Assert.False(Directory.Exists(Cache) && Directory.EnumerateFiles(Cache, "*", SearchOption.AllDirectories)
            .Any(file => file.EndsWith(".gz", StringComparison.Ordinal) || file.EndsWith(".grammar-digest", StringComparison.Ordinal)));

        File.SetUnixFileMode(Ldml, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var readable = Query();
        Assert.True(readable.Built);
        Assert.Null(readable.Note);
        Assert.NotEqual(without.GrammarDigest, readable.GrammarDigest);
    }

    [RequiresNonWindowsFact]
    public void AWritingSystemAnotherProgramKeepsHeldIsLeftOutWithANote()
    {
        Project();
        using var held = new FileStream(Ldml, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Contains("se.ldml", Query().Note);
    }

    [RequiresNonWindowsFact]
    public void AWritingSystemAnotherProgramHoldsForAMomentIsReadOnceItIsLetGo()
    {
        Project();
        var held = new FileStream(Ldml, FileMode.Open, FileAccess.Read, FileShare.None);
        using var release = new Timer(_ => held.Dispose(), null, TimeSpan.FromMilliseconds(700), Timeout.InfiniteTimeSpan);
        Assert.Null(Query().Note);
    }

    [RequiresNonWindowsFact]
    public void ABuildParsesInMemoryWhereThereIsRoomAndDiscardingItLeavesNothingThere()
    {
        Project();
        var memory = Path.Combine(_folder, "memory");
        using var lent = RamScratch.Use(memory);
        using var ceiling = Ceiling("8GiB");
        var builder = new PanGlossIndexBuilder(FakeParser(), Limits);
        using var prepared = builder.Prepare(Fwdata, Cache, default);
        var analyses = builder.Build(prepared.Path, ["tikas"], null, default);
        Assert.StartsWith(memory, analyses);
        PanGlossIndexBuilder.DiscardBatch(analyses);
        Assert.False(Directory.Exists(Path.GetDirectoryName(analyses)));
        Assert.False(File.Exists(Path.GetDirectoryName(analyses) + ScratchCopies.OwnerSuffix));
    }

    private static IDisposable Ceiling(string limit) => MotifSettings.Push((MotifSettings.ParserMemoryLimit, limit));

    private string Memory => Path.Combine(_folder, "memory");

    private (ParseIndexAt Answer, List<string> Notices) QueryInMemory(string ceiling, params string[] failures)
    {
        Project();
        foreach (var failure in failures) File.WriteAllText(Path.Combine(_folder, failure), "");
        using var lent = RamScratch.Use(Memory);
        using var limit = Ceiling(ceiling);
        var notices = new List<string>();
        var answer = RealizesParseIndexCache.GetOrBuild(Cache, Fwdata, ["tikas"], new PanGlossIndexBuilder(FakeParser(), Limits), notices.Add, default);
        return (answer, notices);
    }

    private void AssertNoParseFilesStayInMemory() =>
        Assert.Empty(Directory.Exists(Memory) ? Directory.GetFiles(Memory, "analyses.jsonl", SearchOption.AllDirectories) : []);

    [RequiresNonWindowsTheory]
    [InlineData("memory-full", "Memory ran out of room")]
    [InlineData("memory-killed", "The parser was stopped for memory")]
    public void AParseThatMemoryCannotHoldIsRunOnceMoreOnDiskAndSaysWhy(string failure, string why)
    {
        var (answer, notices) = QueryInMemory("8GiB", failure);
        Assert.Equal(IndexedStatus.Ok, answer.Index.Get("tikas")!.Status);
        Assert.Equal(2, Runs("batch"));
        Assert.Contains($"{why} while the parse files were held in memory, so the parse starts again on disk.", notices);
        AssertNoParseFilesStayInMemory();
        // The stored index holds the second run's answers alone.
        Assert.Equal(answer.Index.Get("tikas")!.Status, Query().Index.Get("tikas")!.Status);
        Assert.Equal(2, Runs("batch"));
    }

    [RequiresNonWindowsTheory]
    [InlineData("memory-full", "disk-full")]
    [InlineData("memory-killed", "disk-killed")]
    public void AParseThatFailsOnDiskTooFailsAfterTwoRuns(string first, string second)
    {
        Assert.ThrowsAny<Exception>(() => QueryInMemory("8GiB", first, second));
        Assert.Equal(2, Runs("batch"));
        AssertNoParseFilesStayInMemory();
        Assert.False(Directory.Exists(Cache) && Directory.EnumerateFiles(Cache, "*.gz", SearchOption.AllDirectories).Any());
    }

    [RequiresNonWindowsFact]
    public void AnyOtherFailureOfAParseInMemoryIsNotRunAgain()
    {
        Assert.ThrowsAny<Exception>(() => QueryInMemory("8GiB", "memory-refuses"));
        Assert.Equal(1, Runs("batch"));
    }

    [RequiresNonWindowsFact]
    public void AParserMemoryCeilingWithNoRoomForItsFilesKeepsTheParseOnDisk()
    {
        var (_, notices) = QueryInMemory("3GiB", "memory-full");
        Assert.Equal(1, Runs("batch"));
        Assert.DoesNotContain(notices, notice => notice.Contains("starts again", StringComparison.Ordinal));
    }

    [Fact]
    public void AKillAtTheParsersMemoryCeilingIsAShortageOfMemory() =>
        Assert.NotNull(PanGlossIndexBuilder.MemoryShortage(new PanGlossOutcome.MemoryLimit(new PanGlossMemoryKill(4UL << 30, null))));

    [RequiresNonWindowsFact]
    public void ASecondWordListOfAnUnchangedProjectParsesACopyOfTheProjectAndExportsNothing()
    {
        Project();
        Query();
        Assert.True(Query(words: ["itkas"]).Built);
        Assert.Equal(1, Runs("import"));
        Assert.Equal(2, Runs("batch"));
        Assert.EndsWith("proj.fwdata", LastBatched);
        Assert.NotEqual(Fwdata, LastBatched);
        Assert.False(File.Exists(LastBatched));
        Assert.Equal(File.ReadAllText(Fwdata), File.ReadAllText(Path.Combine(_folder, "parsed.txt")));
    }

    [RequiresNonWindowsFact]
    public void ASaveAfterTheCopyDoesNotReachTheParser()
    {
        Project();
        Query();
        var builder = new PanGlossIndexBuilder(FakeParser(), Limits);
        using var prepared = builder.Prepare(Fwdata, Cache, default);
        var keyed = prepared.Digest;
        prepared.Take();
        Project("tiki");
        Assert.Equal(keyed, prepared.Digest);
        Assert.StartsWith("tika", File.ReadAllText(prepared.Path));
        Assert.Equal("[a i k t]", File.ReadAllText(Path.Combine(Path.GetDirectoryName(prepared.Path)!, "WritingSystemStore", "se.ldml")));
    }

    [RequiresNonWindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProjectChangedBetweenKeyAndParseIsStoredUnderTheStateParsedAndExportsNothingKnown(bool writingSystem)
    {
        void Change()
        {
            if (writingSystem) File.WriteAllText(Ldml, "[a i k t s]");
            else Project("tiki");
        }
        Project();
        Query();
        Change();
        var changed = Query(words: ["itkas"]);
        Project();
        var changing = new ChangesAfterKeying(new PanGlossIndexBuilder(FakeParser(), Limits), Change);
        var parsed = RealizesParseIndexCache.GetOrBuild(Cache, Fwdata, ["kitas"], changing, _ => { }, default);
        Assert.Equal(changed.GrammarDigest, parsed.GrammarDigest);
        Assert.Equal(2, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void APublishedBaselineIsParsedWhereItIsAndNoReleaseCanDeleteItMeanwhile()
    {
        var managed = Path.Combine(_folder, "managed");
        using var root = MotifSettings.Push((MotifSettings.WorkerRoot, managed));
        var published = Published(managed);
        var builder = new PanGlossIndexBuilder(FakeParser(), Limits);
        RealizesParseIndexCache.GetOrBuild(Cache, published, ["tikas"], builder, _ => { }, default);

        using var release = AssessmentRunLock.CreateSharedSourceLock(MotifDataPaths.AssessmentSources(managed), exclusive: true);
        using (var prepared = builder.Prepare(published, Cache, default))
        {
            Assert.Equal(published, prepared.Path);
            Assert.False(release.TryAcquire());
        }
        Assert.True(release.TryAcquire());
        Assert.Equal(1, Runs("import"));
    }

    // A copy of the project where a Baseline of the managed root would be.
    private string Published(string root)
    {
        var published = Path.Combine(root, "baselines", "proj", "d1", "proj.fwdata");
        Project();
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(published)!, "WritingSystemStore"));
        File.Copy(Fwdata, published);
        File.Copy(Ldml, Path.Combine(Path.GetDirectoryName(published)!, "WritingSystemStore", "se.ldml"));
        return published;
    }

    [RequiresNonWindowsFact]
    public void AFileInAUsersOwnBaselinesFolderIsParsedFromACopy()
    {
        using var root = MotifSettings.Push((MotifSettings.WorkerRoot, Path.Combine(_folder, "managed")));
        var users = Published(Path.Combine(_folder, "mine"));
        var builder = new PanGlossIndexBuilder(FakeParser(), Limits);
        RealizesParseIndexCache.GetOrBuild(Cache, users, ["tikas"], builder, _ => { }, default);

        File.WriteAllText(Path.Combine(_folder, "save-during-batch"), users);
        RealizesParseIndexCache.GetOrBuild(Cache, users, ["itkas"], builder, _ => { }, default);

        Assert.NotEqual(users, LastBatched);
        Assert.StartsWith("tika", File.ReadAllText(Path.Combine(_folder, "parsed.txt")));
    }

    [RequiresNonWindowsFact]
    public void ABaselineThatChangesDuringItsParseIsNotStoredAndIsParsedAgain()
    {
        var managed = Path.Combine(_folder, "managed");
        using var root = MotifSettings.Push((MotifSettings.WorkerRoot, managed));
        var published = Published(managed);
        var builder = new PanGlossIndexBuilder(FakeParser(), Limits);
        var first = RealizesParseIndexCache.GetOrBuild(Cache, published, ["tikas"], builder, _ => { }, default);
        var stored = Directory.GetFiles(Cache, "*.gz").Length;

        File.WriteAllText(Path.Combine(_folder, "save-during-batch"), published);
        var second = RealizesParseIndexCache.GetOrBuild(Cache, published, ["itkas"], builder, _ => { }, default);

        Assert.NotEqual(first.GrammarDigest, second.GrammarDigest);
        Assert.Equal(stored + 1, Directory.GetFiles(Cache, "*.gz").Length);
        Assert.Equal(3, Runs("batch"));
        Assert.Equal(2, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void AParseThatCouldNotReadTheWritingSystemsIsNotStored()
    {
        Project();
        Query();
        File.WriteAllText(Path.Combine(_folder, "warn-batch"), "");
        Assert.Throws<RealizesIndexException>(() => Query(words: ["itkas"]));
        File.Delete(Path.Combine(_folder, "warn-batch"));
        Assert.True(Query(words: ["itkas"]).Built);
    }

    private sealed class ChangesAfterKeying(PanGlossIndexBuilder inner, Action change) : IRealizesIndexBuilder
    {
        public string Identity => inner.Identity;

        public PreparedGrammar Prepare(string grammarPath, string cacheRoot, CancellationToken cancellationToken)
        {
            var prepared = inner.Prepare(grammarPath, cacheRoot, cancellationToken);
            change();
            return prepared;
        }

        public string Build(string grammarPath, IReadOnlyList<string> words, Action<int, int>? progress, CancellationToken cancellationToken) =>
            inner.Build(grammarPath, words, progress, cancellationToken);
    }

    [RequiresNonWindowsFact]
    public void ARenderRefusesAColdIndexWithoutImportingAnUnchangedProject()
    {
        Project();
        Query();
        var render = new NoBuildIndexBuilder(() => new PanGlossIndexBuilder(FakeParser(), Limits));
        Assert.Throws<SIL.Motif.Contract.Query.QueryRefusalException>(() =>
            RealizesParseIndexCache.GetOrBuild(Cache, Fwdata, ["itkas"], render, _ => { }, default));
        Assert.Equal(1, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void TheOldestEntriesAreSweptWithTheIndexes()
    {
        Project();
        Query();
        var old = Path.Combine(Cache, "old.grammar-digest");
        File.WriteAllText(old, "sha256:" + new string('1', 64));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-30));
        RealizesParseIndexCache.Prune(Cache, "none", keep: 1);
        Assert.False(File.Exists(old));
        Assert.Single(Entries());
    }
}
