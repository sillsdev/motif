using System.Runtime.Versioning;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>A project that did not change keys its parse index without another <c>pangloss import</c>; the fake parser logs each child.</summary>
[UnsupportedOSPlatform("windows")]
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

    // The grammar is the first line and the writing system; a marker file makes one import edit the project.
    private string FakeParser(string name = "fake-pangloss.sh", string comment = "")
    {
        var exe = Path.Combine(_folder, name);
        File.WriteAllText(exe, "#!/bin/sh\n# " + comment + "\n" +
            "if [ \"$1\" = \"--version\" ]; then echo 'pangloss 0.41.0'; exit 0; fi\n" +
            "echo \"$1\" >> \"" + _folder + "/calls.txt\"\n" +
            "if [ \"$1\" = import ]; then\n" +
            "  form=$(head -n1 \"$2\")\n  ldml=$(tr -d '\"\\n' < \"$(dirname \"$2\")/WritingSystemStore/se.ldml\")\n" +
            "  printf '{\"schema\":\"pangloss.snapshot\",\"project\":{\"name\":\"p\",\"exemplars\":\"%s\"},\"lexicon\":{\"form\":\"%s\"}}' \"$ldml\" \"$form\" > \"$4\"\n" +
            "  if [ -e \"" + _folder + "/edit-during-import\" ]; then rm \"" + _folder + "/edit-during-import\"; echo edited >> \"$2\"; fi\n" +
            "  exit 0\nfi\n" +
            "words=\"$3\"\nwhile [ $# -gt 0 ]; do case \"$1\" in --analyses) out=\"$2\";; esac; shift; done\n: > \"$out\"\n" +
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

    [RequiresNonWindowsFact]
    public void AnotherParserBuildImportsAgain()
    {
        Project();
        Query();
        Query(FakeParser("newer.sh", "a newer build"));
        Assert.Equal(2, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void AnotherParserSettingImportsAgain()
    {
        Project();
        Query();
        using (TestProcessEnvironment.Set("HC_RSL", "off")) Query();
        Assert.Equal(2, Runs("import"));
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
    public void AProjectEditedDuringTheImportStoresNothing()
    {
        Project();
        File.WriteAllText(Path.Combine(_folder, "edit-during-import"), "");
        Query();
        Assert.Empty(Entries());
        Query();
        Assert.Equal(2, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void AnUnindexedWordListImportsBecauseItMustBeParsed()
    {
        Project();
        Query();
        Assert.True(Query(words: ["itkas"]).Built);
        Assert.Equal(2, Runs("import"));
    }

    [RequiresNonWindowsFact]
    public void AnEntryThatNamesAnotherGrammarIsReplacedByWhatTheImportHolds()
    {
        Project();
        var first = Query();
        var entry = Assert.Single(Entries());
        var right = File.ReadAllText(entry);
        File.WriteAllText(entry, "sha256:" + new string('0', 64));
        var second = Query(words: ["itkas"]);
        Assert.Equal(first.GrammarDigest, second.GrammarDigest);
        Assert.Equal(right, File.ReadAllText(entry));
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

    [Fact]
    public void AChangedDigestRuleNeedsANewRuleVersion()
    {
        var digest = GrammarContentDigest.OfSnapshot("""{"schema":"pangloss.snapshot","project":{"name":"p","a":1},"conversionProvenance":[1],"lexicon":{}}"""u8.ToArray());
        Assert.Equal((1, "c24fcd49ed07967aea37b56c8cdac7b0df367ca3b78d8b2be6d7c1f1eeb25955"), (GrammarContentDigest.RuleVersion, digest));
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
