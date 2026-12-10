using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Projects;
using SIL.Motif.Projection;
using SIL.Motif.Projection.Rendering;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Projection;

/// <summary>
/// The one read surface whose projection needs a live cache — <see cref="ProjectSummaryReader"/>
/// reads <c>ILexEntryRepository</c> directly, so it is proved against a real seeded project rather
/// than a hand-built record like the other surfaces in <see cref="ProjectionRenderingTests"/>.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ProjectSummaryReaderTests
{
    private readonly PristineProjectFixture _pristine;

    public ProjectSummaryReaderTests(PristineProjectFixture pristine) => _pristine = pristine;

    [Fact]
    public void Read_ReportsTheProjectNameAndLexicalEntryCount()
    {
        using var cache = _pristine.NewScratch();

        var projection = ProjectSummaryReader.Read(cache);

        Assert.Equal(cache.ProjectId.Name, projection.ProjectName);
        Assert.Equal(2, projection.LexicalEntryCount); // SeededProject writes exactly two entries.
    }

    [Fact]
    public void Render_And_Json_CarryTheSameFigures()
    {
        using var cache = _pristine.NewScratch();
        var projection = ProjectSummaryReader.Read(cache);

        var text = CommandTextRenderer.Render(projection);
        var json = ProjectionJson.Serialize(projection);

        Assert.Contains(projection.ProjectName, text);
        Assert.Contains(projection.LexicalEntryCount.ToString(), text);
        Assert.Contains(projection.ProjectName, json);
        Assert.Contains(projection.LexicalEntryCount.ToString(), json);
    }

    [Fact]
    public void TheStreamedIdentityEqualsTheLoadedCacheForNameEntryCountAndWritingSystems()
    {
        using var cache = _pristine.NewScratch();
        var container = cache.ServiceLocator.WritingSystems;
        var expected = container.CurrentVernacularWritingSystems
            .Select((ws, i) => new ProjectWritingSystem(ws.Id, WritingSystemKind.Vernacular, i, i == 0))
            .Concat(container.CurrentAnalysisWritingSystems
                .Select((ws, i) => new ProjectWritingSystem(ws.Id, WritingSystemKind.Analysis, i, i == 0)))
            .ToArray();

        var identity = FwDataIdentityReader.Read(cache.ProjectId.Path);

        var loaded = ProjectSummaryReader.Read(cache);
        Assert.Equal(loaded.ProjectName, identity.Name);
        Assert.Equal(loaded.LexicalEntryCount, identity.LexicalEntryCount);
        Assert.True(expected.Count(w => w.Kind == WritingSystemKind.Vernacular) >= 2, "fixture needs 2+ vernacular writing systems");
        Assert.True(expected.Count(w => w.Kind == WritingSystemKind.Analysis) >= 1, "fixture needs an analysis writing system");
        Assert.Equal(expected, identity.WritingSystems);
    }

    [Fact]
    public void TheStreamedIdentityReadsEveryListedTagAndCountsOnlyLexicalEntries()
    {
        var path = Path.Combine(Path.GetTempPath(), "identity-" + Guid.NewGuid().ToString("N") + ".fwdata");
        try
        {
            File.WriteAllText(path, """
                <?xml version="1.0" encoding="utf-8"?>
                <languageproject version="7000072">
                <rt class="LexEntry" guid="a"><LexemeForm><AUni ws="sw">a</AUni></LexemeForm></rt>
                <rt class="LexSense" guid="b" />
                <rt class="LangProject" guid="c">
                <CurAnalysisWss><Uni>en fr</Uni></CurAnalysisWss>
                <CurVernWss><Uni>sw en</Uni></CurVernWss>
                </rt>
                <rt class="LexEntry" guid="d" />
                </languageproject>
                """);

            var identity = FwDataIdentityReader.Read(path);

            Assert.Equal(2, identity.LexicalEntryCount);
            Assert.Equal(
                [new ProjectWritingSystem("sw", WritingSystemKind.Vernacular, 0, true),
                 new ProjectWritingSystem("en", WritingSystemKind.Vernacular, 1, false),
                 new ProjectWritingSystem("en", WritingSystemKind.Analysis, 0, true),
                 new ProjectWritingSystem("fr", WritingSystemKind.Analysis, 1, false)],
                identity.WritingSystems);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("<?xml version=\"1.0\"?><other />")]
    [InlineData("<languageproject><rt class=\"LexEntry\" guid=\"a\" /></languageproject>")]
    public void AFileThatIsNotAFieldWorksProjectIsRefusedNotCountedAsEmpty(string xml)
    {
        var path = Path.Combine(Path.GetTempPath(), "identity-bad-" + Guid.NewGuid().ToString("N") + ".fwdata");
        try
        {
            File.WriteAllText(path, xml);
            Assert.ThrowsAny<System.Xml.XmlException>(() => FwDataIdentityReader.Read(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AControlCharacterReferenceInTextDoesNotRefuseTheFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "identity-ctl-" + Guid.NewGuid().ToString("N") + ".fwdata");
        try
        {
            File.WriteAllText(path, "<languageproject><rt class=\"LexEntry\" guid=\"a\"><Note>x&#x1;y</Note></rt>" +
                "<rt class=\"LangProject\" guid=\"c\"><CurVernWss><Uni>sw</Uni></CurVernWss></rt></languageproject>");
            Assert.Equal(1, FwDataIdentityReader.Read(path).LexicalEntryCount);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheStreamedGrammarCountsNameEachKindAndNeverSumThem()
    {
        var path = Path.Combine(Path.GetTempPath(), "counts-" + Guid.NewGuid().ToString("N") + ".fwdata");
        try
        {
            File.WriteAllText(path, """
                <?xml version="1.0" encoding="utf-8"?>
                <languageproject version="7000072">
                <rt class="MoAffixAllomorph" guid="a" />
                <rt class="MoAffixAllomorph" guid="b" />
                <rt class="MoStemAllomorph" guid="c" />
                <rt class="MoEndoCompound" guid="d" />
                <rt class="MoExoCompound" guid="e" />
                <rt class="PhRegularRule" guid="f" />
                <rt class="PhMetathesisRule" guid="g" />
                <rt class="PhReduplicationRule" guid="h" />
                <rt class="PhPhoneme" guid="i" />
                </languageproject>
                """);

            Assert.Equal(new OverviewGrammarCounts(2, 2, 3), FwDataGrammarCountsReader.Read(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheStreamedGrammarCountsEqualTheLoadedProjectsInventory()
    {
        using var cache = _pristine.NewScratch();
        var inventory = SIL.Motif.Host.Texts.ProjectGrammarInventoryReader.Read(cache);

        var streamed = FwDataGrammarCountsReader.Read(cache.ProjectId.Path);

        Assert.Equal(new OverviewGrammarCounts(inventory.AffixFormCount, inventory.CompoundRuleCount, inventory.PhonologicalRuleCount), streamed);
    }
}
