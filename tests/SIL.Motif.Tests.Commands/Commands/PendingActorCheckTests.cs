using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>What an agent may do to a pending edit a person made, and to its own.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class PendingActorCheckTests(PristineProjectFixture pristine)
{
    private const string Version = "1.0";

    [Fact]
    public void AnAgentComposingTheOriginalValueBackIsRefused()
    {
        var (path, classId, a, b) = ProjectWithAClass();
        Assert.True(EditClass(path, classId, [a, b], [a], TestActors.Person).Succeeded);
        var before = DraftJson(path);

        var undone = EditClass(path, classId, [a], [a, b], TestActors.Agent);

        Assert.Equal(RefusalCodes.AgentHumanOnly, undone.Refusal?.Code);
        Assert.Contains("Ask the person", undone.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(before, DraftJson(path));
    }

    [Fact]
    public void AnAgentSetGlossOverAPersonsPendingGlossIsRefusedAndOneBesideItIsNot()
    {
        var path = Project();
        var first = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
        var mine = SetGloss(path, first, "a person's", TestActors.Person);
        Assert.True(mine.Succeeded, mine.Refusal?.Message);
        var before = DraftJson(path);

        var over = SetGloss(path, first, "an agent's", TestActors.Agent);

        Assert.Equal(RefusalCodes.AgentHumanOnly, over.Refusal?.Code);
        Assert.Equal(before, DraftJson(path));
        Assert.True(SetGloss(path, first, "a person's", TestActors.Agent).Succeeded);
        Assert.Equal(RefusalCodes.AgentHumanOnly, Remove(path, [mine.Value!.OperationId], TestActors.Agent).Refusal?.Code);
        var beside = SetGloss(path, CanonicalId.FromGuid(pristine.Seed.SecondSenseId).Value, "beside", TestActors.Agent);
        Assert.True(beside.Succeeded, beside.Refusal?.Message);
    }

    [Fact]
    public void AClassAPersonTookAMemberOutOfStaysWithThatRemoval()
    {
        var (path, _, a, b) = ProjectWithAClass();
        var created = Compose(path, "compose-author-natural-class",
            new { name = "others", abbreviation = "O", members = new[] { a, b } }, TestActors.Agent);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var create = created.Value!.Operations.Single(o => o.Kind.EndsWith("/createNaturalClasses", StringComparison.Ordinal));
        Assert.True(EditClass(path, create.EntityId!, [a, b], [a], TestActors.Person).Succeeded);
        var before = DraftJson(path);

        var removed = Remove(path, [create.OperationId], TestActors.Agent, force: true);
        var readded = EditClass(path, create.EntityId!, [a], [a, b], TestActors.Agent);

        Assert.Equal(RefusalCodes.AgentHumanOnly, removed.Refusal?.Code);
        Assert.Equal(RefusalCodes.AgentHumanOnly, readded.Refusal?.Code);
        Assert.Equal(before, DraftJson(path));
    }

    [Fact]
    public void AnAgentTakesBackItsOwnSetGlossAndDeleteLexemeForm()
    {
        var path = Project();
        var gloss = SetGloss(path, CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "mine", TestActors.Agent);
        Assert.True(gloss.Succeeded, gloss.Refusal?.Message);
        var delete = Cited(() => ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(path, Version,
            PendingChanges.DraftName, CanonicalId.FromGuid(pristine.Seed.SecondEntryId).Value), TestActors.Agent));
        Assert.True(delete.Succeeded, delete.Refusal?.Message);

        var removed = Remove(path, [gloss.Value!.OperationId], TestActors.Agent);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        // A cascading delete is refused for everyone; what matters is that it records its stager.
        Assert.True(StagedByAgent(path, delete.Value!.OperationId));
    }

    [Fact]
    public void RemovingAnOperationWithNoRecordedAuthorNeedsTheProjectsSetting()
    {
        var path = Project();
        var gloss = SetGloss(path, CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value, "older", TestActors.Person);
        Assert.True(gloss.Succeeded, gloss.Refusal?.Message);
        ForgetAuthors(path);
        string[] ids = [gloss.Value!.OperationId];

        var refused = Remove(path, ids, TestActors.Agent);

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Contains("[agents] may-remove-unknown-author = true", refused.Refusal!.Message, StringComparison.Ordinal);
        File.WriteAllText(Path.ChangeExtension(path, ".motif.toml"), "[agents]\nmay-remove-unknown-author = true\n");

        var removed = Remove(path, ids, TestActors.Agent);

        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Equal(ids, removed.Value!.RemovedUnknownAuthorOperationIds);
        using var database = ProjectMotifDatabase.Open(path);
        var proposalId = new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalId;
        var note = Assert.Single(new ProposalDiscussionRepository(database).ListComments(proposalId));
        Assert.Contains("[agents] may-remove-unknown-author = true", note.Text, StringComparison.Ordinal);
        Assert.Contains(ids[0], note.Text, StringComparison.Ordinal);
    }

    private static T Cited<T>(Func<T> call)
    {
        using var guide = GuideCitation.Enter(["GDR-1"]);
        return call();
    }

    private static CommandOutcome<SetGlossAddedResponse> SetGloss(string path, string sense, string text, Actor actor) =>
        Cited(() => ProposalCommands.AddSetGloss(
            new AddSetGlossRequest(path, Version, PendingChanges.DraftName, sense, "en", text), actor));

    private static CommandOutcome<ComposedOperationsResponse> Compose(string path, string verb, object intent, Actor actor) =>
        Cited(() => ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName, verb,
            JsonSerializer.Serialize(intent)), actor));

    private static CommandOutcome<ComposedOperationsResponse> EditClass(
        string path, string target, string[] expectedMembers, string[] members, Actor actor) =>
        Compose(path, "compose-edit-natural-class", new { target, expectedMembers, members }, actor);

    private static CommandOutcome<OperationsRemovedResponse> Remove(string path, string[] ids, Actor actor, bool force = false) =>
        ProposalCommands.RemoveOperations(new RemoveOperationsRequest(path, Version, PendingChanges.DraftName, ids, force), actor);

    private static string DraftJson(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        return new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!;
    }

    private static bool StagedByAgent(string path, string operationId) =>
        ProposalCommands.DeserializeDraft(DraftJson(path)).ComposerProvenance.Any(entry =>
            entry.TryGetProperty("operationIds", out var ids) &&
            ids.EnumerateArray().Any(id => id.GetString() == operationId) &&
            entry.TryGetProperty("stagedByAgent", out var flag) && flag.ValueKind == JsonValueKind.True);

    // Stands in for a Draft written before a stager was recorded.
    private static void ForgetAuthors(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var current = repository.GetDraft(PendingChanges.DraftName).ProposalJson!;
        var older = current.Replace("\"stagedByAgent\"", "\"unrecorded\"", StringComparison.Ordinal);
        Assert.True(repository.TrySaveDraft(PendingChanges.DraftName, current, older));
    }

    private string Project() => Project(_ => { });

    private string Project(Action<LcmCache> seed)
    {
        using var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        seed(cache);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().SavePrivate(cache);
        using var database = ProjectMotifDatabase.Open(path);
        PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), TestActors.Person);
        return path;
    }

    private (string Path, string ClassId, string A, string B) ProjectWithAClass()
    {
        Guid classId = default, a = default, b = default;
        var path = Project(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            if (data.PhonemeSetsOS.Count == 0)
                data.PhonemeSetsOS.Add(cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create());
            var phonemes = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>();
            var first = phonemes.Create();
            var second = phonemes.Create();
            data.PhonemeSetsOS[0].PhonemesOC.Add(first);
            data.PhonemeSetsOS[0].PhonemesOC.Add(second);
            foreach (var (phoneme, spelling) in new[] { (first, "qa"), (second, "qe") })
            {
                var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(code);
                code.Representation.set_String(cache.DefaultVernWs, spelling);
            }
            var naturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
            data.NaturalClassesOS.Add(naturalClass);
            naturalClass.Name.set_String(cache.DefaultAnalWs, "seeded");
            naturalClass.SegmentsRC.Add(first);
            naturalClass.SegmentsRC.Add(second);
            (classId, a, b) = (naturalClass.Guid, first.Guid, second.Guid);
        }));
        return (path, CanonicalId.FromGuid(classId).Value, CanonicalId.FromGuid(a).Value, CanonicalId.FromGuid(b).Value);
    }
}
