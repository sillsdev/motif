using System.Text;
using SIL.Motif.Commands.Queries;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>The real builder's grammar preparation, run against a fake <c>pangloss import</c> so no real parser is needed.</summary>
public sealed class PanGlossIndexBuilderPrepareTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("prepare-grammar-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (IOException) { }
    }

    private static string Snapshot(string form) =>
        $$$"""{"schema":"pangloss.snapshot","schemaVersion":3,"project":{"name":"p","vernacularWritingSystems":["se"]},"lexicon":{"entries":[{"guid":"a1","allomorphs":[{"guid":"b1","form":"{{{form}}}"}]}]}}""";

    // import <fwdata> --out <out>: the snapshot holds the first line as grammar, se.ldml as exemplars.
    private string FakeParser(string body = null!)
    {
        var exe = Path.Combine(_folder, "fake-pangloss.sh");
        File.WriteAllText(exe, "#!/bin/sh\n" + (body ?? "form=$(head -n1 \"$2\")\nldml=$(tr -d '\"\\n' < \"$(dirname \"$2\")/WritingSystemStore/se.ldml\" 2>/dev/null)\n" +
            "printf '{\"schema\":\"pangloss.snapshot\",\"schemaVersion\":3,\"project\":{\"name\":\"%s\",\"exemplars\":\"%s\"},\"lexicon\":{\"form\":\"%s\"}}' \"$(basename \"$2\")\" \"$ldml\" \"$form\" > \"$4\"\n"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return exe;
    }

    private static string DigestOf(PanGlossIndexBuilder builder, string grammar)
    {
        using var prepared = builder.Prepare(grammar, default);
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

    [Fact]
    public void ASameSizeSameTimeRewriteOfASnapshotGrammarStillChangesTheDigest()
    {
        if (OperatingSystem.IsWindows()) return;
        var builder = new PanGlossIndexBuilder(FakeParser());
        var grammar = Path.Combine(_folder, "g.json");
        File.WriteAllText(grammar, Snapshot("tika"));
        var stamp = File.GetLastWriteTimeUtc(grammar);
        var before = DigestOf(builder, grammar);
        File.WriteAllText(grammar, Snapshot("tiki"));
        File.SetLastWriteTimeUtc(grammar, stamp);
        Assert.NotEqual(before, DigestOf(builder, grammar));
    }

    [Fact]
    public void AWritingSystemStoreEditChangesTheDigestAndATextEditDoesNot()
    {
        if (OperatingSystem.IsWindows()) return;
        var builder = new PanGlossIndexBuilder(FakeParser());
        var fwdata = Project("tika", "[a i k t]");
        var before = DigestOf(builder, fwdata);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fwdata)!, "WritingSystemStore", "se.ldml"), "[a i k t s]");
        Assert.NotEqual(before, DigestOf(builder, fwdata));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fwdata)!, "WritingSystemStore", "se.ldml"), "[a i k t]");
        File.WriteAllText(fwdata, "tika\n<texts>another text, another segment guid</texts>");
        Assert.Equal(before, DigestOf(builder, fwdata));
    }

    [Fact]
    public void TheParserIsRunOnTheVeryGrammarThatWasDigestedEvenIfTheProjectChangesAfterwards()
    {
        if (OperatingSystem.IsWindows()) return;
        var builder = new PanGlossIndexBuilder(FakeParser());
        var fwdata = Project("tika", "[a]");
        using var prepared = builder.Prepare(fwdata, default);
        File.WriteAllText(fwdata, "tiki\n<texts/>");
        Assert.Equal("sha256:" + GrammarContentDigest.OfSnapshot(File.ReadAllBytes(prepared.Path)), prepared.Digest);
        Assert.Contains("tika", File.ReadAllText(prepared.Path));
        var folder = Path.GetDirectoryName(prepared.Path)!;
        prepared.Dispose();
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void AFailedImportIsNoStoredParseForALookupAndAnIndexFailureForABuild()
    {
        if (OperatingSystem.IsWindows()) return;
        var builder = new PanGlossIndexBuilder(FakeParser("echo 'fatal import issue' >&2\nexit 1\n"));
        var fwdata = Project("tika", "[a]");
        var cache = Path.Combine(_folder, "cache");
        Assert.Null(RealizesParseIndexCache.TryLoad(cache, fwdata, ["tikas"], builder, default));
        Assert.Throws<RealizesIndexException>(() => RealizesParseIndexCache.GetOrBuild(cache, fwdata, ["tikas"], builder, _ => { }, default));
    }

    [Fact]
    public void TheParserSettingEnvironmentIsPartOfTheParserIdentity()
    {
        if (OperatingSystem.IsWindows()) return;
        var exe = FakeParser();
        var plain = new PanGlossIndexBuilder(exe).Identity;
        Environment.SetEnvironmentVariable("HC_RSL", "7");
        try { Assert.NotEqual(plain, new PanGlossIndexBuilder(exe).Identity); }
        finally { Environment.SetEnvironmentVariable("HC_RSL", null); }
        Assert.Equal(plain, new PanGlossIndexBuilder(exe).Identity);
    }
}
