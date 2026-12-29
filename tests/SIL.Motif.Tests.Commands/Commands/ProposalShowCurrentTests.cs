using SIL.Motif.Worker.Store;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ProposalShowCurrentTests(PristineProjectFixture pristine) : IDisposable
{
    private const string Version = "1.0";
    private readonly WalkthroughProject _project = new(pristine);

    public void Dispose() => _project.Dispose();

    private string GlossDraft(string name, Guid sense)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, Version, name, name), TestActors.Person).Succeeded);
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_project.FwDataPath, Version, name,
            CanonicalId.FromGuid(sense).Value, "en", "changed gloss"), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        return name;
    }

    [Fact]
    public void AGlossChangeCarriesTheProjectsCurrentGlossWithNoTrial()
    {
        var draft = GlossDraft("current", _project.Seed.FirstSenseId);

        var shown = ProposalCommands.Show(new ShowProposalRequest(_project.FwDataPath, Version, draft, WithCurrent: true), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var current = Assert.Single(Assert.Single(shown.Value!.Operations).Current!);
        Assert.Equal("lexical/sense/gloss", current.Field);
        Assert.Equal(CanonicalId.FromGuid(_project.Seed.FirstSenseId).Value, current.Target);
        Assert.Equal(SeededProject.FirstGloss, current.Value["en"]);
        Assert.Null(shown.Value.CurrentUnavailable);
    }

    [Fact]
    public void ThePlainReadCarriesNoCurrentValue()
    {
        var draft = GlossDraft("plain", _project.Seed.FirstSenseId);

        var shown = ProposalCommands.Show(new ShowProposalRequest(_project.FwDataPath, Version, draft), TestActors.Person);

        Assert.Null(Assert.Single(shown.Value!.Operations).Current);
    }

    [Fact]
    public void AnOperationOnATargetTheProjectLacksHasNoCurrentValueAndOthersStillRead()
    {
        var draft = GlossDraft("gone", _project.Seed.FirstSenseId);
        using (var database = ProjectMotifDatabase.Open(_project.FwDataPath))
        {
            var repository = new SIL.Motif.Worker.Store.ProposalRepository(database);
            var loaded = repository.GetDraft(draft).ProposalJson!;
            var doc = ProposalCommands.DeserializeDraft(loaded);
            doc.Operations.Add(new SIL.Motif.Worker.Store.DraftOperation
            {
                OperationId = CanonicalId.Mint().Value,
                Kind = SIL.Motif.Runner.Operations.LexicalSenseOperationKinds.SetGloss,
                Target = CanonicalId.Mint().Value,
                After = new Dictionary<string, System.Text.Json.JsonElement>
                {
                    ["ws"] = System.Text.Json.JsonSerializer.SerializeToElement("en"),
                    ["text"] = System.Text.Json.JsonSerializer.SerializeToElement("elsewhere"),
                },
            });
            Assert.True(repository.TrySaveDraft(draft, loaded, ProposalCommands.SerializeDraft(doc)));
        }

        var shown = ProposalCommands.Show(new ShowProposalRequest(_project.FwDataPath, Version, draft, WithCurrent: true), TestActors.Person);

        var operations = shown.Value!.Operations;
        Assert.Equal(1, operations.Count(operation => operation.Current is { Count: > 0 }));
        Assert.Equal(1, operations.Count(operation => operation.Current is null));
    }

    [Fact]
    public void AnUnreadableProjectStillReturnsTheProposalWithTheReason()
    {
        var draft = GlossDraft("unreadable", _project.Seed.FirstSenseId);
        File.WriteAllText(_project.FwDataPath, "not a project");

        var shown = ProposalCommands.Show(new ShowProposalRequest(_project.FwDataPath, Version, draft, WithCurrent: true), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        Assert.NotNull(shown.Value!.CurrentUnavailable);
        Assert.Single(shown.Value.Operations);
    }

    [Fact]
    public void AMergeOperationNamesBothEntriesWithHeadwordAndMorphTypeAndAGlossOperationNamesNone()
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, Version, "merge", "merge"), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(new(_project.FwDataPath, Version, "merge", "compose-merge-lexical-entries",
            System.Text.Json.JsonSerializer.Serialize(new
            {
                entry = CanonicalId.FromGuid(_project.Seed.FirstEntryId).Value,
                into = CanonicalId.FromGuid(_project.Seed.SecondEntryId).Value,
            })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);

        var shown = ProposalCommands.Show(new ShowProposalRequest(_project.FwDataPath, Version, "merge"), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var entries = Assert.Single(shown.Value!.Operations).Entries!;
        Assert.Equal([CanonicalId.FromGuid(_project.Seed.FirstEntryId).Value, CanonicalId.FromGuid(_project.Seed.SecondEntryId).Value],
            entries.Select(entry => entry.Id));
        Assert.Equal([SeededProject.FirstForm, SeededProject.SecondForm], entries.Select(entry => entry.Headword));
        Assert.All(entries, entry => Assert.False(string.IsNullOrEmpty(entry.MorphType)));
        Assert.Null(Assert.Single(ProposalCommands.Show(new ShowProposalRequest(_project.FwDataPath, Version,
            GlossDraft("gloss", _project.Seed.FirstSenseId)), TestActors.Person).Value!.Operations).Entries);
    }

    private string MergeDraft(string name)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(_project.FwDataPath, Version, name, name), TestActors.Person).Succeeded);
        var composed = ProposalCommands.ComposeIntent(new(_project.FwDataPath, Version, name, "compose-merge-lexical-entries",
            System.Text.Json.JsonSerializer.Serialize(new
            {
                entry = CanonicalId.FromGuid(_project.Seed.FirstEntryId).Value,
                into = CanonicalId.FromGuid(_project.Seed.SecondEntryId).Value,
            })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        return name;
    }

    [Fact]
    public void AnUnreadableProjectSaysWhyAMergeOperationHasNoEntries()
    {
        var draft = MergeDraft("merge-unreadable");
        File.WriteAllText(_project.FwDataPath, "not a project");

        var shown = ProposalCommands.Show(new ShowProposalRequest(_project.FwDataPath, Version, draft), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var operation = Assert.Single(shown.Value!.Operations);
        Assert.Null(operation.Entries);
        Assert.Contains("could not be read", operation.EntriesUnavailable, StringComparison.Ordinal);
    }

    [Fact]
    public void CurrentAndEntriesComeFromOneReadOfTheProject()
    {
        var draft = MergeDraft("merge-current");

        var shown = ProposalCommands.Show(new ShowProposalRequest(_project.FwDataPath, Version, draft, WithCurrent: true), TestActors.Person);

        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var operation = Assert.Single(shown.Value!.Operations);
        Assert.Equal(2, operation.Entries!.Count);
        Assert.Null(operation.EntriesUnavailable);
        Assert.Null(shown.Value.CurrentUnavailable);
    }
}
