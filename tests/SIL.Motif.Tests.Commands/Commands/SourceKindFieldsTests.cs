using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Every Source kind has its fields: a corpus, word list or non-word list names a path, and an optional origin, licence and filter.</summary>
public sealed class SourceKindFieldsTests
{
    private static AddSourceIntent Intent(string kind = "corpus", string path = "stories", string filter = "", string versification = "", string context = "") =>
        new("STORIES", "Stories", versification, context, kind, path, "Folktales", "CC-BY-4.0", filter);

    [Theory]
    [InlineData("corpus")]
    [InlineData("word-list")]
    [InlineData("non-word")]
    public void ASourceThatIsNotParatextNeedsOnlyAPath(string kind) =>
        SourceComposerSupport.RequireCorpusFields(Intent(kind));

    [Fact]
    public void ANonParatextSourceWithNoPathIsRefused()
    {
        var refused = Assert.Throws<SourceRefusalException>(() => SourceComposerSupport.RequireCorpusFields(Intent(path: "")));

        Assert.Equal(RefusalCodes.SourcePathMissing, refused.Code);
    }

    [Fact]
    public void ANonParatextSourceWithAVersificationOrContextIsRefused()
    {
        Assert.Equal(RefusalCodes.SourceKindUnsupported,
            Assert.Throws<SourceRefusalException>(() => SourceComposerSupport.RequireCorpusFields(Intent(versification: "English"))).Code);
        Assert.Equal(RefusalCodes.SourceKindUnsupported,
            Assert.Throws<SourceRefusalException>(() => SourceComposerSupport.RequireCorpusFields(Intent(context: "MAT"))).Code);
    }

    [Fact]
    public void AFilterIsRefusedBecauseReadsDoNotApplyItYet()
    {
        var refused = Assert.Throws<SourceRefusalException>(() => SourceComposerSupport.RequireCorpusFields(Intent(filter: "form ~ \"kaon.*\"")));
        Assert.Equal(RefusalCodes.SourceFilterNotApplied, refused.Code);
    }
}

[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SourceKindOperationTests(PristineProjectFixture pristine)
{
    private static OperationEnvelope Create(LcmCache cache, object after) =>
        new(CanonicalId.Mint(), ScriptureSourceOperationKinds.Create, entityId: CanonicalId.Mint(),
            target: CanonicalId.FromGuid(cache.LangProject.Guid), after: WithList(JsonSerializer.SerializeToElement(after)));

    private static JsonElement WithList(JsonElement after)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(after.GetRawText())!.AsObject();
        node["listEntity"] = CanonicalId.Mint().Value;
        return JsonSerializer.SerializeToElement(node);
    }

    private static void Apply(LcmCache cache, params OperationEnvelope[] operations) =>
        UndoableUnitOfWorkHelper.Do("test", "test", cache.ServiceLocator.GetInstance<SIL.LCModel.Core.KernelInterfaces.IActionHandler>(), () =>
        {
            foreach (var operation in operations)
                OperationHandlerRegistry.Resolve(operation.Kind, "test").ApplyAndCaptureEffect(cache, operation, []);
        });

    [Fact]
    public void ACorpusSourceIsCreatedWithItsFieldsAndReadsBackAndAParatextOneStaysBesideIt()
    {
        using var cache = pristine.NewScratch();

        Apply(cache,
            Create(cache, new { id = "WEB", name = "World English Bible", versification = "English", context = "MAT", kind = "paratext" }),
            Create(cache, new { id = "stories", name = "Folktales", kind = "corpus", path = "stories", origin = "Published", licence = "CC0", filter = "form ~ \"a.*\"" }),
            Create(cache, new { id = "stops", name = "Stop words", kind = "word-list", path = "stops.tsv" }));

        var entries = SourceList.Read(cache);
        Assert.All(entries, entry => Assert.True(entry.IsValid, entry.Error));
        Assert.Equal([SourceKind.Paratext, SourceKind.Corpus, SourceKind.WordList], entries.Select(entry => entry.Kind));
        var corpus = entries[1];
        Assert.Equal(("stories", "Published", "CC0", "form ~ \"a.*\""), (corpus.Path, corpus.Origin, corpus.Licence, corpus.Filter));
        Assert.Equal("", entries[0].Path);
    }

    [Fact]
    public void ANonParatextCreateWithNoPathOrAParatextOneWithNoVersificationIsRefused()
    {
        using var cache = pristine.NewScratch();

        Assert.Throws<InvalidOperationException>(() => Apply(cache, Create(cache, new { id = "X", name = "X", kind = "corpus" })));
        Assert.Throws<InvalidOperationException>(() => Apply(cache, Create(cache, new { id = "Y", name = "Y", context = "MAT", kind = "paratext" })));
    }
}
