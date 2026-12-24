using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>The real parser answers the same from a copy of the project as from the snapshot <c>pangloss import</c> wrote of it.</summary>
[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ParseIndexInPlaceTests : IDisposable
{
    private readonly LcmCache _cache;

    public ParseIndexInPlaceTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        RealParserProject.PrepareForParsing(_cache, "s", "i", "t", "a", "k", "u");
        new FwDataProjectLoader().SavePrivate(_cache);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [RealParserFact]
    public async Task TheIndexOfAProjectEqualsTheIndexOfItsSnapshot()
    {
        var builder = Builder();
        var root = MachineScope.UniqueScratch("motif-in-place-");
        var snapshot = Path.Combine(Directory.CreateDirectory(root).FullName, "grammar.json");
        Assert.IsType<PanGlossOutcome.Completed>(await Import(_cache.ProjectId.Path, snapshot));
        ParseIndexAt Build(string grammar, string cache) =>
            RealizesParseIndexCache.GetOrBuild(Path.Combine(root, cache), grammar, ["sita", "kitu"], builder, _ => { }, default);
        static byte[] Bytes(ParseIndexAt at)
        {
            using var stream = new MemoryStream();
            at.Index.Write(stream);
            return stream.ToArray();
        }

        var exported = Build(snapshot, "of-snapshot");
        var direct = Build(_cache.ProjectId.Path, "of-project");

        Assert.True(direct.Built);
        Assert.Equal(exported.GrammarDigest, direct.GrammarDigest);
        Assert.Equal(Bytes(exported), Bytes(direct));
        using var prepared = builder.Prepare(_cache.ProjectId.Path, Path.Combine(root, "of-project"), default);
        Assert.EndsWith(".fwdata", prepared.Path);
    }

    [RealParserFact]
    public void AGrammarChangeGivesANewStateWithItsOwnDigest()
    {
        var builder = Builder();
        var cache = Path.Combine(MachineScope.UniqueScratch("motif-digest-states-"), "cache");
        string Digest()
        {
            using var prepared = builder.Prepare(_cache.ProjectId.Path, cache, default);
            return prepared.Digest;
        }
        var before = Digest();
        Assert.Equal(before, Digest());

        RealParserProject.PrepareForParsing(_cache, "o");

        Assert.NotEqual(before, Digest());
    }

    [RealParserFact]
    public async Task AProjectTheExportRefusesIsRefusedWhenReadDirectly()
    {
        var project = _cache.ProjectId.Path;
        _cache.Dispose();
        // Two records with one guid are corrupt input, which is fatal.
        var text = await File.ReadAllTextAsync(project);
        var start = text.IndexOf("<rt class=\"LexEntry\"", StringComparison.Ordinal);
        var end = text.IndexOf("</rt>", start, StringComparison.Ordinal) + "</rt>".Length;
        await File.WriteAllTextAsync(project, text.Insert(end, "\n" + text[start..end]));
        var builder = Builder();
        var root = MachineScope.UniqueScratch("motif-refused-");
        var snapshot = Path.Combine(Directory.CreateDirectory(root).FullName, "grammar.json");

        Assert.IsType<PanGlossOutcome.Refused>(await Import(project, snapshot));
        var refusal = Assert.Throws<RealizesIndexException>(() => builder.Build(project, ["sita"], null, default));
        Assert.Contains("pangloss batch exited", refusal.Message, StringComparison.Ordinal);
        var digest = Assert.Throws<RealizesIndexException>(() => builder.Prepare(project, root, default));
        Assert.Contains("pangloss import exited 1 and wrote no grammar digest.", digest.Message, StringComparison.Ordinal);
    }

    private static PanGlossIndexBuilder Builder() =>
        new(PanGlossExecutable.TryLocate()!, new ParseLimitsUsed(ParserWorkLimit.Default, 180_000, "test"));

    private static Task<PanGlossOutcome> Import(string project, string snapshot) =>
        PanGlossInvoker.RunUnadmittedAsync(PanGlossExecutable.TryLocate()!, new PanGlossRequest.Import(project, snapshot),
            "test:import", CancellationToken.None, TimeSpan.FromMinutes(5));
}
