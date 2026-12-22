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
    public void TheIndexOfAProjectAlreadyDigestedEqualsTheIndexOfItsSnapshot()
    {
        var builder = new PanGlossIndexBuilder(PanGlossExecutable.TryLocate()!,
            new ParseLimitsUsed(ParserWorkLimit.Default, 180_000, "test"));
        var root = MachineScope.UniqueScratch("motif-in-place-");
        ParseIndexAt Build() => RealizesParseIndexCache.GetOrBuild(root, _cache.ProjectId.Path, ["sita", "kitu"], builder, _ => { }, default);
        static byte[] Bytes(ParseIndexAt at)
        {
            using var stream = new MemoryStream();
            at.Index.Write(stream);
            return stream.ToArray();
        }

        var exported = Build();
        foreach (var index in Directory.GetFiles(root, "*.gz")) File.Delete(index);
        var unexported = Build();

        Assert.True(unexported.Built);
        Assert.Equal(exported.GrammarDigest, unexported.GrammarDigest);
        Assert.Equal(Bytes(exported), Bytes(unexported));
        using var prepared = builder.Prepare(_cache.ProjectId.Path, root, default);
        Assert.EndsWith(".fwdata", prepared.Path);
    }
}
