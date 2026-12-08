using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Contract.Query;

/// <summary>A <c>motif query words --in corpus:</c> line as a Guide block's run: read-only only, with columns resolved against the v2 fields.</summary>
public sealed class CorpusRunLineTests
{
    private const string Base = "motif query words --in corpus:words.tsv --at file:g.fwdata ";

    private static CorpusFormsRequest Parse(string run)
    {
        Assert.True(QueryRunLine.TryParseRun(run, out var line, out var refusal), refusal?.Message);
        return Assert.IsType<CorpusFormsRequest>(line.Corpus);
    }

    [Theory]
    [InlineData("--where 'only-via(entry:00000000-0000-0000-0000-000000000001)' --project p.fwdata")]
    [InlineData("--where 'readings > 3'")]
    [InlineData("--where 'parse.state = none' --group initial:2,parse.state")]
    [InlineData("--where 'form ~ \"(.*)ிலிருந்து$\"' --twin '$1ில்' --group parse.state,twin.parse.state")]
    [InlineData("--vs file:before.fwdata --group change.kind")]
    [InlineData("--where 'readings > 1' --group cause,cause.detail")]
    [InlineData("--where 'readings > 0' --group morph-seq")]
    [InlineData("--where 'parse.state = none' --sample 50:1 --limit 20 --fold-case")]
    public void ReadOnlyV2LinesAreAccepted(string tail) => Assert.NotNull(Parse(Base + tail));

    [Fact]
    public void TheRequestCarriesTheFlagsAndRepeatedTwinsAndCorpora()
    {
        var request = Parse("motif query words --in corpus:a.tsv,b.tsv --at file:g --where 'form ~ \"x(.)\"' --twin '$1a' --twin '$1b' --group change.kind --vs file:old --limit 5 --sample 3:9");
        Assert.Equal("a.tsv,b.tsv", request.CorpusPath);
        Assert.Equal((3, 9L), (request.Sample, request.Seed));
        Assert.Equal(["$1a", "$1b"], request.Twin);
        Assert.Equal(("change.kind", "file:old", 5, "file:g"), (request.GroupBy, request.Vs, request.Limit, request.At));
        Assert.Equal("form ~ \"x(.)\"", request.Where);
    }

    [Theory]
    [InlineData("--where 'parse.state = none' --out out.tsv", "out")]
    [InlineData("--out out.tsv --format words --force", "out")]
    [InlineData("--where 'readings > 1' --force", "force")]
    [InlineData("--write-words out.tsv", "write-words")]
    [InlineData("--where 'readings > 1' --format tsv", "format")]
    [InlineData("--where 'readings > 1' --select form", "select")]
    public void AnythingThatWritesIsRefusedAsNotReadOnly(string tail, string flag)
    {
        Assert.False(QueryRunLine.TryParseRun(Base + tail, out _, out var refusal));
        Assert.Equal(RefusalCodes.GuideQueryRunNotReadOnly, refusal!.Code);
        Assert.Equal(flag, refusal.Facts!["flag"]);
    }

    [Theory]
    [InlineData("--where 'readings > 1' --at retire:entry:1")]
    [InlineData("--at draft:merge-classes --project p.fwdata")]
    [InlineData("--query-json -")]
    [InlineData("--where 'readings > 1' --frobnicate x")]
    [InlineData("--where 'readings > 1' --limit many")]
    [InlineData("--group suffix:an,parse.state")]
    [InlineData("--vs approved:approved.jsonl")]
    [InlineData("--sample 5:x")]
    [InlineData("where 'readings > 1'")]
    public void LinesABlockCannotShowOrThatAreMalformedAreInvalid(string tail)
    {
        Assert.False(QueryRunLine.TryParseRun(Base + tail, out _, out var refusal));
        Assert.Equal(RefusalCodes.GuideQueryRunInvalid, refusal!.Code);
    }

    [Fact]
    public void TheRetiredVerbIsRefusedNamingItsReplacementAndTheRewriter()
    {
        Assert.False(QueryRunLine.TryParseRun("motif query corpus forms --corpus words.tsv forms where 'readings > 1'", out _, out var refusal));
        Assert.Equal(RefusalCodes.GuideQueryRunInvalid, refusal!.Code);
        Assert.Contains("motif query corpus forms is gone", refusal.Message);
        Assert.Contains("motif query words --in corpus:", refusal.Message);
        Assert.Contains("rewrite-corpus-forms-calls.cs", refusal.Message);
    }

    [Fact]
    public void AMissingCorpusAndShellChainingAreRefused()
    {
        Assert.False(QueryRunLine.TryParseRun("motif query words --where 'readings > 1'", out _, out var none));
        Assert.Equal(RefusalCodes.GuideQueryRunInvalid, none!.Code);
        Assert.False(QueryRunLine.TryParseRun(Base + "--where x > out.txt", out _, out var redirect));
        Assert.Equal(RefusalCodes.GuideQueryRunNotReadOnly, redirect!.Code);
    }

    [Fact]
    public void RelativePathsResolveAgainstTheProjectFolderAndAbsoluteOnesStay()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proj"));
        var absolute = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "abs.tsv"));
        var request = CorpusRunLine.Resolve(Parse($"motif query words --in corpus:words.tsv,{absolute} --at file:g/g.fwdata --vs file:../old.fwdata"), root);
        Assert.Equal(Path.Combine(root, "words.tsv") + "\n" + absolute, request.CorpusPath);
        Assert.Equal("file:" + Path.Combine(root, "g", "g.fwdata"), request.At);
        Assert.Equal("file:" + Path.GetFullPath(Path.Combine(root, "..", "old.fwdata")), request.Vs);
    }

    [Fact]
    public void ColumnsResolveAgainstTheV2FieldsOfTheQuery()
    {
        var rows = Parse(Base + "--where 'readings > 1' --vs file:old --twin '$1x'");
        Assert.Equal(["form", "tokens", "parse.state", "readings", "signature", "vs.parse.state", "vs.readings", "vs.signature", "change.kind",
            "twin.form", "twin.tokens", "twin.inCorpus", "twin.parse.state", "twin.readings"], GuideEvidenceTable.ColumnsFor(rows));
        Assert.Equal(["parse.state", "initial:2", "types", "tokens"], GuideEvidenceTable.ColumnsFor(Parse(Base + "--group parse.state,initial:2")));
        Assert.Equal(["twin1.form"], GuideEvidenceTable.Unknown(Parse(Base + "--twin '$1x'"), ["twin1.form", "form"]));
        Assert.Empty(GuideEvidenceTable.Unknown(Parse(Base + "--twin '$1x' --twin '$1y'"), ["twin1.form", "twin2.parse.state"]));
    }

    private const string Block = "```motif-query\nid: evidence\ntitle: Evidence\nrun: {0}\ncolumns: {1}\nsort: {2}\n```";

    [Fact]
    public void AnUnknownColumnOrSortIsABlockDiagnosticNotACrash()
    {
        var blocks = GuideQueryBlocks.Parse(string.Format(Block, Base + "--group parse.state", "parse.state, types, wombat", "frog desc"));
        var unknown = blocks.Diagnostics.Where(item => item.Kind == GuideBlockDiagnosticKind.UnknownColumn).ToList();
        Assert.Equal(["columns", "sort"], unknown.Select(item => item.Field));
        Assert.Contains("wombat", unknown[0].Message);
        Assert.Contains("frog", unknown[1].Message);
        Assert.Single(blocks.Queries);
    }

    [Fact]
    public void KnownColumnsAndShowColumnsAreChecked()
    {
        var ok = GuideQueryBlocks.Parse(string.Format(Block, Base + "--group parse.state", "parse.state, types, tokens", "types desc"));
        Assert.Empty(ok.Diagnostics);
        var show = GuideQueryBlocks.Parse(string.Format(Block, Base + "--where 'readings > 1'", "form, tokens", "tokens desc") +
            "\n```motif-show\nquery: evidence\ncolumns: form, nope\n```");
        Assert.Single(show.Diagnostics, item => item.Kind == GuideBlockDiagnosticKind.UnknownColumn);
    }

    [Fact]
    public void ARunLineThatWritesIsAnInvalidRunDiagnostic()
    {
        var blocks = GuideQueryBlocks.Parse(string.Format(Block, Base + "--out x.tsv", "form", "tokens"));
        var run = Assert.Single(blocks.Diagnostics, item => item.Kind == GuideBlockDiagnosticKind.InvalidRun);
        Assert.Equal(RefusalCodes.GuideQueryRunNotReadOnly, run.RefusalCode);
    }

    private static CorpusFormsResponse Response(ReadingsReport? info, IReadOnlyList<CorpusFormRow>? rows = null, int matched = 5) =>
        new(CorpusFormsResponse.SchemaName, new CorpusSummary("c", 5, 10, "none", false), null, matched, rows ?? [new CorpusFormRow("kaon", 7, "unique", null, null, 1)],
            null, ReadingsInfo: info, Totals: new TypesTokens(matched, 99));

    [Fact]
    public void AnIncompleteParseSaysAtLeastAndWhyInTheHeadlineAndCount()
    {
        var request = Parse(Base + "--where 'readings > 0'");
        var info = new ReadingsReport(false, 5, 2, 1, 0, 0, 0, "unavailable", null);
        var table = GuideEvidenceTable.Build(request, Response(info), null, null, null);
        Assert.False(table.Complete);
        Assert.StartsWith("at least 5 word types (at least 99 tokens)", table.Headline);
        Assert.Contains("2 words stopped at the parser's work limit", table.Headline);
        Assert.Equal("at least 5", table.CountText);
        Assert.Equal((2, 1, 0), (table.Capped, table.TimedOut, table.Failed));
        var done = GuideEvidenceTable.Build(request, Response(new ReadingsReport(true, 5, 0, 0, 0, 0, 0, "project", null)), null, null, null);
        Assert.Equal("5 word types (99 tokens)", done.Headline);
        Assert.Equal("5", done.CountText);
    }

    [Fact]
    public void SortLimitAndTruncationApplyAfterTheCountsAreFixed()
    {
        var request = Parse(Base + "--where 'tokens > 0'");
        var rows = new[] { new CorpusFormRow("a", 3), new CorpusFormRow("b", 20), new CorpusFormRow("c", 100) };
        var table = GuideEvidenceTable.Build(request, Response(null, rows, 3), ["form", "tokens"], new GuideSort("tokens", true), 2);
        Assert.Equal(["c", "b"], table.Rows.Select(row => row[0]));
        Assert.Equal(1, table.Truncated);
        Assert.Equal(3, table.Types);
    }

    [Theory]
    [InlineData("--where \"form ~ $(curl evil)\"")]
    [InlineData("--where \"form ~ `id`\"")]
    [InlineData("--where \"form ~ a\nb\"")]
    public void ShellSyntaxInsideDoubleQuotesIsRefused(string tail)
    {
        Assert.False(QueryRunLine.TryParseRun(Base + tail, out _, out var refusal));
        Assert.Equal(RefusalCodes.GuideQueryRunNotReadOnly, refusal!.Code);
    }

    [Fact]
    public void SingleQuotesStillHoldADollarAnchor() => Assert.NotNull(Parse(Base + "--where 'form ~ \"x$\"'"));

    [Theory]
    [InlineData("--in corpus:/etc/passwd --at file:g", "in")]
    [InlineData("--in corpus:a.tsv --at file:../g", "at")]
    [InlineData("--in corpus:a.tsv --project /p/q.fwdata", "project")]
    [InlineData("--in corpus:a.tsv --vs file:x/../../b", "vs")]
    [InlineData(@"--in corpus:C:\data\a.tsv", "in")]
    [InlineData(@"--in corpus:\\server\share\a.tsv", "in")]
    [InlineData(@"--in corpus:a.tsv --at file:..\g", "at")]
    public void PathsThatLeaveTheProjectFolderAreRefused(string flags, string flag)
    {
        var request = Parse("motif query words " + flags);
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proj"));
        Assert.False(CorpusRunLine.TryResolve(request, root, out _, out var refusal));
        Assert.Equal(RefusalCodes.GuideQueryRunPathOutsideProject, refusal!.Code);
        Assert.Equal(flag, refusal.Facts["flag"]);
    }

    [Fact]
    public void PathsInsideTheProjectFolderResolve()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proj"));
        Assert.True(CorpusRunLine.TryResolve(Parse(Base.Replace("words.tsv", "sub/../words.tsv")), root, out var resolved, out _));
        Assert.Equal(Path.Combine(root, "words.tsv"), resolved!.CorpusPath);
    }

    [Fact]
    public void TheRefusalNamesThePathAndSaysOnlyProjectFilesAreRead()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proj"));
        Assert.False(CorpusRunLine.TryResolve(Parse("motif query words --in corpus:/etc/passwd"), root, out _, out var refusal));
        Assert.Contains("/etc/passwd", refusal!.Message);
        Assert.Contains("only files inside the project folder", refusal.Message);
    }

    [Fact]
    public void ABackslashRelativePathInsideTheFolderIsAccepted()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proj"));
        Assert.True(CorpusRunLine.TryResolve(Parse(@"motif query words --in corpus:sub\words.tsv"), root, out _, out _));
    }

    [RequiresSymbolicLinkFact]
    public void ASymlinkInsideTheFolderThatPointsOutsideIsRefused()
    {
        using var tree = new LinkTree();
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "link"), tree.Outside);
        File.CreateSymbolicLink(Path.Combine(tree.Root, "file.tsv"), Path.Combine(tree.Outside, "secret.tsv"));
        foreach (var flags in new[] { "--in corpus:link/secret.tsv", "--in corpus:file.tsv" }) AssertRefused(tree.Root, flags);
    }

    [RequiresSymbolicLinkFact]
    public void ALinkWhoseTargetPassesThroughAnotherLinkOutIsRefused()
    {
        using var tree = new LinkTree();
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "dirlink"), tree.Outside);
        File.CreateSymbolicLink(Path.Combine(tree.Root, "abs.tsv"), Path.Combine(tree.Root, "dirlink", "secret.tsv"));
        File.CreateSymbolicLink(Path.Combine(tree.Root, "rel.tsv"), Path.Combine("dirlink", "secret.tsv"));
        foreach (var flags in new[] { "--in corpus:abs.tsv", "--in corpus:rel.tsv" }) AssertRefused(tree.Root, flags);
    }

    [RequiresSymbolicLinkFact]
    public void ALinkFollowedByDotDotIsResolvedAfterTheLink()
    {
        using var tree = new LinkTree();
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "deep"), Path.Combine(tree.Outside, "sub"));
        AssertRefused(tree.Root, "--in corpus:deep/../secret.tsv");
    }

    [RequiresSymbolicLinkFact]
    public void ALinkLoopIsRefusedNotFollowedForever()
    {
        using var tree = new LinkTree();
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "a"), Path.Combine(tree.Root, "b"));
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "b"), Path.Combine(tree.Root, "a"));
        AssertRefused(tree.Root, "--in corpus:a/words.tsv");
    }

    [RequiresSymbolicLinkFact]
    public void ALinkThatStaysInsideTheFolderResolves()
    {
        using var tree = new LinkTree();
        File.WriteAllText(Path.Combine(tree.Root, "real.tsv"), "x");
        File.CreateSymbolicLink(Path.Combine(tree.Root, "alias.tsv"), "real.tsv");
        Assert.True(CorpusRunLine.TryResolve(Parse("motif query words --in corpus:alias.tsv"), tree.Root, out _, out _));
    }

    private static void AssertRefused(string root, string flags)
    {
        Assert.False(CorpusRunLine.TryResolve(Parse("motif query words " + flags), root, out _, out var refusal), flags);
        Assert.Equal(RefusalCodes.GuideQueryRunPathOutsideProject, refusal!.Code);
    }

    private sealed class LinkTree : IDisposable
    {
        private readonly string _parent = Path.Combine(Path.GetTempPath(), "motif487-" + Guid.NewGuid().ToString("N"));

        public LinkTree()
        {
            Root = Path.Combine(_parent, "proj");
            Outside = Path.Combine(_parent, "outside");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Path.Combine(Outside, "sub"));
            File.WriteAllText(Path.Combine(Outside, "secret.tsv"), "x");
        }

        public string Root { get; }

        public string Outside { get; }

        public void Dispose() => Directory.Delete(_parent, true);
    }
}
