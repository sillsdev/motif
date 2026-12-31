using SIL.Motif.Commands;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A test double parser told a grammar digest is never answered with the digest another copy was told.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class FakeParserDigestMemoTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-fake-digest-");

    [Fact]
    public void TwoCopiesToldDifferentDigestsEachGetTheirOwnForTheSameProject()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        scratch.Dispose();

        Assert.Equal("sha256:" + new string('d', 64), DigestFrom("first", new string('d', 64), path));
        Assert.Equal("sha256:" + new string('b', 64), DigestFrom("second", new string('b', 64), path));
    }

    private string? DigestFrom(string folder, string digest, string path)
    {
        var parser = FakeParser.Copy(Path.Combine(_root, folder));
        FakeParser.WriteGrammarDigest(parser, digest);
        return ProposalCommands.ReadAppliedDigest(parser, path, "fake-digest", CancellationToken.None);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
