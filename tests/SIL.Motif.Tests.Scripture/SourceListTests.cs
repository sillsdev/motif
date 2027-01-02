using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Scripture;

[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class SourceListTests(PristineProjectFixture pristine)
{
    private static readonly SeededSourceList.Item Web = new("WEB", "World English Bible", "GEN-ROM; 1CO 13-15", "Paratext", "English");

    [Fact]
    public void ProjectWithoutTheListReadsAsEmpty()
    {
        using var cache = pristine.NewScratch();

        Assert.Empty(SourceList.Read(cache));
    }

    [Fact]
    public void ReadsNameKindContextAndVersificationInListOrder()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, Web, new SeededSourceList.Item("CEB", "Cebuano", "NT", null, "Original"));

        var sources = SourceList.Read(cache);

        Assert.Collection(sources,
            first =>
            {
                Assert.True(first.IsValid, first.Error);
                Assert.Equal("WEB", first.Id);
                Assert.Equal("World English Bible", first.Name);
                Assert.Equal(SourceKind.Paratext, first.Kind);
                Assert.Equal("GEN-ROM; 1CO 13-15", first.ContextText);
                Assert.Equal("English", first.VersificationName);
                Assert.True(first.Context!.Contains("1CO", 14));
                Assert.False(first.Context.Contains("1CO", 12));
            },
            second =>
            {
                Assert.True(second.IsValid, second.Error);
                Assert.Equal(SourceKind.Paratext, second.Kind);
                Assert.True(second.Context!.Contains("MAT", 1));
            });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PrefersDefaultAnalysisTextAndFallsBackToAnotherAlternative(bool hasDefaultText)
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, Web);
        cache.ServiceLocator.WritingSystemManager.GetOrSet("fr", out var french);
        var item = cache.LangProject.CheckListsOC
            .Single(list => list.Name.get_String(cache.DefaultAnalWs).Text == SourceListFormat.ListName)
            .PossibilitiesOS.Single();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.Insert(0, french);
            if (!hasDefaultText) return;
            item.Name.set_String(french.Handle, "Bible anglaise");
            item.Abbreviation.set_String(french.Handle, "BIB");
            item.Description.set_String(french.Handle, TsStringUtils.MakeString("MAT-JHN", french.Handle));
        });
        Assert.Equal(french.Handle, cache.DefaultAnalWs);
        Assert.NotEqual(cache.DefaultAnalWs, item.Name.AvailableWritingSystemIds.First());

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.True(entry.IsValid, entry.Error);
        Assert.Equal(hasDefaultText ? "Bible anglaise" : Web.Name, entry.Name);
        Assert.Equal(hasDefaultText ? "BIB" : Web.Id, entry.Id);
        Assert.Equal(hasDefaultText ? "MAT-JHN" : Web.Context, entry.ContextText);
    }

    [Fact]
    public void FallsBackToAnotherAlternativeWhenDefaultAnalysisWritingSystemIsZero()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, Web with { Status = "Active" });
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.Clear());
        Assert.Equal(0, cache.DefaultAnalWs);

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.True(entry.IsValid, entry.Error);
        Assert.Equal(Web.Name, entry.Name);
        Assert.Equal(Web.Id, entry.Id);
        Assert.Equal(Web.Context, entry.ContextText);
    }

    [Fact]
    public void ListMadeByHandWithoutTheCustomFieldsReadsAsParatextButNeedsAVersification()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddListWithoutFields(cache, Web);

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.Equal(SourceKind.Paratext, entry.Kind);
        Assert.Contains("has no versification", entry.Error);
    }

    [Fact]
    public void MalformedContextComesBackAsAnErrorNotAnException()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, Web, new SeededSourceList.Item("BAD", "Bad", "1COR 3", "Paratext", "English"));

        var sources = SourceList.Read(cache);

        Assert.True(sources[0].IsValid);
        Assert.False(sources[1].IsValid);
        Assert.Null(sources[1].Context);
        Assert.Contains("1COR", sources[1].Error);
    }

    [Theory]
    [InlineData("Paratext", "", "has no versification")]
    [InlineData("Paratext", "Klingon", "not known")]
    [InlineData("Alien", "English", "kind 'Alien'")]
    [InlineData("Corpus", "English", "has no path")]
    public void UnusableItemsAreReportedWithAReason(string kind, string versification, string fragment)
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("X", "X", "NT", kind, versification));

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.False(entry.IsValid);
        Assert.Contains(fragment, entry.Error);
    }

    [Theory]
    [InlineData("corpus", SourceKind.Corpus)]
    [InlineData("Word-List", SourceKind.WordList)]
    [InlineData("non-word", SourceKind.NonWord)]
    public void ANonParatextKindIsReadWithItsPathOriginLicenceAndFilter(string kind, SourceKind expected)
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("NOTES", "Notes", "", kind, null, null, "notes", "Field notes", "CC0", "form ~ \"a.*\""));

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.True(entry.IsValid, entry.Error);
        Assert.Equal(expected, entry.Kind);
        Assert.Equal(("notes", "Field notes", "CC0", "form ~ \"a.*\""), (entry.Path, entry.Origin, entry.Licence, entry.Filter));
    }

    [Fact]
    public void ANonParatextItemWithNoPathIsUnusableAndSaysSo()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("NOTES", "Notes", "", "corpus", null));

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.False(entry.IsValid);
        Assert.Contains("has no path", entry.Error);
    }

    [Fact]
    public void ItemWithNoIdIsUnusableAndRepeatedIdsAreBothUnusable()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("", "Nameless", "NT", "Paratext", "English"), Web with { Name = "One" },
            Web with { Name = "Two", Id = "web" });

        var sources = SourceList.Read(cache);

        Assert.Contains("no id", sources[0].Error);
        Assert.Contains("more than one", sources[1].Error);
        Assert.Contains("more than one", sources[2].Error);
    }

    [Fact]
    public void TwoListsWithTheNameAreReadMergedCanonicalFirst()
    {
        using var cache = pristine.NewScratch();
        var early = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SeededSourceList.AddNamedList(cache, SourceListFormat.ListName + "1", early.AddDays(1), Web with { Id = "BSB" });
        SeededSourceList.AddNamedList(cache, SourceListFormat.ListName, early, Web);

        Assert.Equal(["WEB", "BSB"], SourceList.Read(cache).Select(entry => entry.Id));
    }

    [Fact]
    public void OnlyTheBaseNameFollowedByDigitsIsTheSameList()
    {
        using var cache = pristine.NewScratch();
        var early = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SeededSourceList.AddNamedList(cache, SourceListFormat.ListName, early, Web);
        SeededSourceList.AddNamedList(cache, SourceListFormat.ListName + " 2", early, Web with { Id = "A" });
        SeededSourceList.AddNamedList(cache, SourceListFormat.ListName + "book", early, Web with { Id = "B" });
        SeededSourceList.AddNamedList(cache, SourceListFormat.ListName + "12", early.AddDays(1), Web with { Id = "C" });

        Assert.Equal(["WEB", "C"], SourceList.Read(cache).Select(entry => entry.Id));
    }

    [Fact]
    public void AnIdHeldByBothListsMarksBothItemsUnusable()
    {
        using var cache = pristine.NewScratch();
        var early = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SeededSourceList.AddNamedList(cache, SourceListFormat.ListName, early, Web);
        SeededSourceList.AddNamedList(cache, SourceListFormat.ListName + "1", early.AddDays(1), Web);

        Assert.All(SourceList.Read(cache), entry => Assert.Contains("more than one", entry.Error));
    }

    [Fact]
    public void ItemWithNoStatusIsActive()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, Web, Web with { Id = "BSB", Status = "" });

        Assert.All(SourceList.Read(cache), entry =>
        {
            Assert.True(entry.IsValid, entry.Error);
            Assert.Equal(SourceStatus.Active, entry.Status);
        });
    }

    [Fact]
    public void ListMadeByHandWithoutTheStatusFieldReadsAsActive()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddListWithoutFields(cache, Web);

        Assert.Equal(SourceStatus.Active, Assert.Single(SourceList.Read(cache)).Status);
    }

    [Fact]
    public void RemovedSourceIsReturnedMarkedWithItsIdAndContext()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, Web with { Status = "Removed" }, new SeededSourceList.Item("CEB", "Cebuano", "NT", "Paratext", "Original", "Active"));

        var sources = SourceList.Read(cache);

        Assert.Equal(2, sources.Count);
        Assert.Equal("WEB", sources[0].Id);
        Assert.Equal(SourceStatus.Removed, sources[0].Status);
        Assert.True(sources[0].IsValid, sources[0].Error);
        Assert.Equal("GEN-ROM; 1CO 13-15", sources[0].ContextText);
        Assert.Equal(SourceStatus.Active, sources[1].Status);
    }

    [Fact]
    public void StatusIsMatchedIgnoringCase()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, Web with { Status = "removed" });

        Assert.Equal(SourceStatus.Removed, Assert.Single(SourceList.Read(cache)).Status);
    }

    [Fact]
    public void UnknownStatusIsAnErrorEntryAndTheOthersStillRead()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, Web with { Status = "Archived" }, new SeededSourceList.Item("CEB", "Cebuano", "NT", "Paratext", "Original"));

        var sources = SourceList.Read(cache);

        Assert.False(sources[0].IsValid);
        Assert.Contains("'Archived'", sources[0].Error);
        Assert.Contains("Active or Removed", sources[0].Error);
        Assert.True(sources[1].IsValid, sources[1].Error);
    }

    [Theory]
    [InlineData("corpus", SourceKind.Corpus, "stories")]
    [InlineData("word-list", SourceKind.WordList, "words.tsv")]
    [InlineData("non-word", SourceKind.NonWord, "")]
    public void CorpusSourceWithUnknownStatusKeepsItsKindPathAndItemGuid(string kind, SourceKind expected, string sourcePath)
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("CRP", "Corpus", "", kind, null, "Archived", sourcePath));

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.False(entry.IsValid);
        Assert.Equal(expected, entry.Kind);
        Assert.Equal("", entry.RawKind);
        Assert.Equal(SourceStatus.Active, entry.Status);
        Assert.Equal(sourcePath, entry.Path);
        Assert.NotEqual(Guid.Empty, entry.ItemGuid);
        Assert.Contains("'Archived'", entry.Error);
    }

    [Fact]
    public void NumericUnknownStatusKeepsActiveStatusInsteadOfOutOfRangeEnumValue()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("CRP", "Corpus", "", "corpus", null, "99", "stories"));

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.False(entry.IsValid);
        Assert.Equal(SourceKind.Corpus, entry.Kind);
        Assert.Equal(SourceStatus.Active, entry.Status);
        Assert.Contains("'99'", entry.Error);
    }

    [Fact]
    public void UnknownKindPreservesRawKindPathAndItemGuid()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("BAD", "Bad", "", "Alien", null, null, "old.tsv"));

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.False(entry.IsValid);
        Assert.Equal("Alien", entry.RawKind);
        Assert.Equal("old.tsv", entry.Path);
        Assert.NotEqual(Guid.Empty, entry.ItemGuid);
        Assert.Contains("kind 'Alien'", entry.Error);
    }

    [Fact]
    public void MissingIdStillCarriesItemGuid()
    {
        using var cache = pristine.NewScratch();
        SeededSourceList.AddList(cache, new SeededSourceList.Item("", "Nameless", "", "corpus", null, null, "old.tsv"));

        var entry = Assert.Single(SourceList.Read(cache));

        Assert.False(entry.IsValid);
        Assert.Equal(SourceKind.Corpus, entry.Kind);
        Assert.NotEqual(Guid.Empty, entry.ItemGuid);
        Assert.Contains("no id", entry.Error);
    }

}
