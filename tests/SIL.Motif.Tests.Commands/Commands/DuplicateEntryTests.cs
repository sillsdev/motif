using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class DuplicateEntryTests(PristineProjectFixture pristine)
{
    private const string Verb = "compose-author-lexical-entry";

    private string NewProject(out string vernacular)
    {
        using var cache = pristine.NewScratch();
        vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        return cache.ProjectId.Path;
    }

    private static string Entry(string vernacular, string form, string gloss) => JsonSerializer.Serialize(new
    {
        form, formWs = vernacular, morphType = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value, gloss, analysisWs = "en",
        msa = new { kind = "stem", category = "lookup:category:SeededNoun" },
    });

    [Fact]
    public void AnEntryAnotherDraftWouldAddIsRefusedAndNamesThatDraft()
    {
        var path = NewProject(out var vern);
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A")).Succeeded);
        Assert.True(ProposalCommands.New(new(path, "1.0", "b", "B")).Succeeded);
        var first = ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "twice", "again")));
        Assert.True(first.Succeeded, first.Refusal?.Message);

        var second = ProposalCommands.ComposeIntent(new(path, "1.0", "b", Verb, Entry(vern, "twice", "again")));

        Assert.False(second.Succeeded);
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, second.Refusal!.Code);
        Assert.Equal("Draft 'a'", second.Refusal.Facts["origin"]);
        Assert.True(second.Refusal.Facts.ContainsKey("existingEntry"));
    }

    [Fact]
    public void ADifferentGlossIsAnotherEntry()
    {
        var path = NewProject(out var vern);
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A")).Succeeded);
        Assert.True(ProposalCommands.New(new(path, "1.0", "b", "B")).Succeeded);
        Assert.True(ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "twice", "again"))).Succeeded);

        var other = ProposalCommands.ComposeIntent(new(path, "1.0", "b", Verb, Entry(vern, "twice", "other")));

        Assert.True(other.Succeeded, other.Refusal?.Message);
    }

    [Fact]
    public void AnEntryTheSameDraftAlreadyAddedIsRefused()
    {
        var path = NewProject(out var vern);
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A")).Succeeded);
        Assert.True(ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "twice", "again"))).Succeeded);

        var again = ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb, Entry(vern, "twice", "again")));

        Assert.False(again.Succeeded);
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, again.Refusal!.Code);
        Assert.Equal("Draft 'a'", again.Refusal.Facts["origin"]);
    }

    [Fact]
    public void AnEntryTheProjectAlreadyHasIsRefusedAndNamesTheProject()
    {
        var path = NewProject(out var vern);
        Assert.True(ProposalCommands.New(new(path, "1.0", "a", "A")).Succeeded);

        var again = ProposalCommands.ComposeIntent(new(path, "1.0", "a", Verb,
            Entry(vern, SeededProject.FirstForm, SeededProject.FirstGloss)));

        Assert.False(again.Succeeded);
        Assert.Equal(RefusalCodes.AuthorLexicalEntryDuplicate, again.Refusal!.Code);
        Assert.Equal("the project", again.Refusal.Facts["origin"]);
    }
}
