using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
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
    public void AgentCanTakeBackItsOwnNaturalClassMemberAfterPersonAddsAnother()
    {
        var (path, classId, a, b, c, d) = ProjectWithAClassAndExtras();
        Assert.True(EditClass(path, classId, [a, b], [a, b, c], TestActors.Agent).Succeeded);
        Assert.True(EditClass(path, classId, [a, b, c], [a, b, c, d], TestActors.Person).Succeeded);

        var merged = EditClassProvenance(path);
        Assert.False(merged.GetProperty("stagedByAgent").GetBoolean());
        Assert.True(MemberAuthorFlag(merged, c));
        Assert.False(MemberAuthorFlag(merged, d));

        var tookBack = EditClass(path, classId, [a, b, c, d], [a, b, d], TestActors.Agent);
        Assert.True(tookBack.Succeeded, tookBack.Refusal?.Message);

        var afterTakeBack = EditClassProvenance(path);
        Assert.False(afterTakeBack.GetProperty("stagedByAgent").GetBoolean());
        Assert.False(afterTakeBack.GetProperty("memberAuthors").TryGetProperty(MemberGuid(c), out _));
        Assert.False(MemberAuthorFlag(afterTakeBack, d));

        var beforeRefusal = DraftJson(path);
        var removePersons = EditClass(path, classId, [a, b, d], [a, b], TestActors.Agent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, removePersons.Refusal?.Code);
        Assert.Contains("Staged by a person", removePersons.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(beforeRefusal, DraftJson(path));

        Assert.True(EditClass(path, classId, [a, b, d], [a, b], TestActors.Person).Succeeded);
    }

    [Fact]
    public void AgentAddingToAPersonsNaturalClassEditKeepsMetadataAndCanTakeBackItsOwnMember()
    {
        var (path, classId, a, b, c, d) = ProjectWithAClassAndExtras();
        var firstCitation = SIL.Motif.Contract.Model.OperationCitation.Create("Steere 1870", "p. 142");
        var secondCitation = SIL.Motif.Contract.Model.OperationCitation.Create("Nurse 1983", "s. 4");
        using (GuideCitation.Enter(["GDR-1"]))
        {
            var mine = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName,
                "compose-edit-natural-class", JsonSerializer.Serialize(new
                {
                    target = classId,
                    expectedMembers = new[] { a, b },
                    members = new[] { a, b, c },
                }), Citation: firstCitation), TestActors.Person);
            Assert.True(mine.Succeeded, mine.Refusal?.Message);
        }
        var changeId = CanonicalId.Mint().Value;
        StampPendingListDetails(path, changeId, "natural-class", "seeded", "add c");
        var firstSection = ProposalCommands.DeserializeDraft(DraftJson(path)).Operations
            .SelectMany(op => SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(op.Provenance)?.Sections ?? [])
            .Single();

        using (GuideCitation.Enter(["GDR-1", "GDR-2"]))
        {
            var agentAdd = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName,
                "compose-edit-natural-class", JsonSerializer.Serialize(new
                {
                    target = classId,
                    expectedMembers = new[] { a, b, c },
                    members = new[] { a, b, c, d },
                }), Citation: secondCitation), TestActors.Agent);
            Assert.True(agentAdd.Succeeded, agentAdd.Refusal?.Message);
        }

        var draft = ProposalCommands.DeserializeDraft(DraftJson(path));
        var opC = draft.Operations.Single(op => MemberGuid(op.After["member"].GetString()!) == MemberGuid(c));
        var mergedCitation = SIL.Motif.Contract.Model.OperationCitation.FromProvenance(opC.Provenance);
        Assert.NotNull(mergedCitation);
        Assert.Contains("Steere 1870, p. 142", mergedCitation.ToString(), StringComparison.Ordinal);
        Assert.Contains("Nurse 1983, s. 4", mergedCitation.ToString(), StringComparison.Ordinal);
        var guides = SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(opC.Provenance);
        Assert.NotNull(guides);
        Assert.Equal(SIL.Motif.Contract.Model.OperationGuideRefs.Person, guides.By);
        Assert.Equal(2, guides.Sections.Count);
        Assert.Equal(firstSection, guides.Sections[0]);
        Assert.Equal(changeId, opC.Extensions?.GetProperty("changeId").GetString());

        var tookBack = EditClass(path, classId, [a, b, c, d], [a, b, c], TestActors.Agent);
        Assert.True(tookBack.Succeeded, tookBack.Refusal?.Message);

        var afterDraft = ProposalCommands.DeserializeDraft(DraftJson(path));
        var keptC = Assert.Single(afterDraft.Operations);
        Assert.Equal(changeId, keptC.Extensions?.GetProperty("changeId").GetString());
        Assert.Contains("Steere 1870, p. 142",
            SIL.Motif.Contract.Model.OperationCitation.FromProvenance(keptC.Provenance)!.ToString(),
            StringComparison.Ordinal);
        var provenance = EditClassProvenance(path);
        Assert.Equal(changeId, provenance.GetProperty("changeId").GetString());
        Assert.Equal("natural-class", provenance.GetProperty("kind").GetString());
        Assert.Equal("seeded", provenance.GetProperty("word").GetString());
        Assert.Equal("add c", provenance.GetProperty("displayReading").GetString());
        Assert.Equal(TestActors.Person.Identity, provenance.GetProperty("stagedBy").GetString());
        Assert.False(provenance.GetProperty("stagedByAgent").GetBoolean());
        Assert.False(MemberAuthorFlag(provenance, c));
        Assert.False(provenance.GetProperty("memberAuthors").TryGetProperty(MemberGuid(d), out _));

        var refused = EditClass(path, classId, [a, b, c], [a, b], TestActors.Agent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Contains("Staged by a person", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentCanRemoveOnlyItsOwnOperationFromMergedNaturalClassEdit()
    {
        var (path, classId, a, b, c, d) = ProjectWithAClassAndExtras();
        Assert.True(EditClass(path, classId, [a, b], [a, b, c], TestActors.Agent).Succeeded);
        Assert.True(EditClass(path, classId, [a, b, c], [a, b, c, d], TestActors.Person).Succeeded);
        var draft = ProposalCommands.DeserializeDraft(DraftJson(path));
        var opC = draft.Operations.Single(op => MemberGuid(op.After["member"].GetString()!) == MemberGuid(c)).OperationId;
        var opD = draft.Operations.Single(op => MemberGuid(op.After["member"].GetString()!) == MemberGuid(d)).OperationId;

        var before = DraftJson(path);
        var refused = Remove(path, [opD], TestActors.Agent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Contains("Staged by a person", refused.Refusal!.Message, StringComparison.Ordinal);
        Assert.Equal(before, DraftJson(path));

        var removed = Remove(path, [opC], TestActors.Agent);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        var after = ProposalCommands.DeserializeDraft(DraftJson(path));
        Assert.Equal(opD, Assert.Single(after.Operations).OperationId);
        var provenance = EditClassProvenance(path);
        Assert.False(provenance.GetProperty("stagedByAgent").GetBoolean());
        Assert.Equal([opD], provenance.GetProperty("operationIds").EnumerateArray().Select(id => id.GetString()!).ToArray());
        Assert.False(MemberAuthorFlag(provenance, d));
        Assert.False(provenance.GetProperty("memberAuthors").TryGetProperty(MemberGuid(c), out _));
    }

    [Fact]
    public void PersonRemovingOwnMemberFromMergedNaturalClassLeavesAgentMemberAgentStaged()
    {
        var (path, classId, a, b, c, d) = ProjectWithAClassAndExtras();
        Assert.True(EditClass(path, classId, [a, b], [a, b, c], TestActors.Agent).Succeeded);
        Assert.True(EditClass(path, classId, [a, b, c], [a, b, c, d], TestActors.Person).Succeeded);
        var draft = ProposalCommands.DeserializeDraft(DraftJson(path));
        var opC = draft.Operations.Single(op => MemberGuid(op.After["member"].GetString()!) == MemberGuid(c)).OperationId;
        var opD = draft.Operations.Single(op => MemberGuid(op.After["member"].GetString()!) == MemberGuid(d)).OperationId;

        Assert.True(Remove(path, [opD], TestActors.Person).Succeeded);

        var provenance = EditClassProvenance(path);
        Assert.True(provenance.GetProperty("stagedByAgent").GetBoolean());
        Assert.Equal(TestActors.Agent.Identity, provenance.GetProperty("stagedBy").GetString());
        Assert.True(MemberAuthorFlag(provenance, c));
        Assert.True(Remove(path, [opC], TestActors.Agent).Succeeded);
    }

    [Fact]
    public void AgentCanUndoItsOwnMemberRemovalAfterPersonAddsToSameClass()
    {
        var (path, classId, a, b, c, _) = ProjectWithAClassAndExtras();
        Assert.True(EditClass(path, classId, [a, b], [a, b, c], TestActors.Person).Succeeded);
        Assert.True(EditClass(path, classId, [a, b, c], [a, c], TestActors.Agent).Succeeded);

        var merged = EditClassProvenance(path);
        Assert.False(merged.GetProperty("stagedByAgent").GetBoolean());
        Assert.True(MemberAuthorFlag(merged, b));
        Assert.False(MemberAuthorFlag(merged, c));

        var restored = EditClass(path, classId, [a, c], [a, b, c], TestActors.Agent);
        Assert.True(restored.Succeeded, restored.Refusal?.Message);

        var refused = EditClass(path, classId, [a, b, c], [a, b], TestActors.Agent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Contains("Staged by a person", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentCanTakeBackAddedMemberWhenPersonRemovedAnotherMember()
    {
        var (path, classId, a, b, c, _) = ProjectWithAClassAndExtras();
        Assert.True(EditClass(path, classId, [a, b], [a, b, c], TestActors.Agent).Succeeded);
        Assert.True(EditClass(path, classId, [a, b, c], [a, c], TestActors.Person).Succeeded);

        var tookBack = EditClass(path, classId, [a, c], [a], TestActors.Agent);
        Assert.True(tookBack.Succeeded, tookBack.Refusal?.Message);

        var refused = EditClass(path, classId, [a], [a, b], TestActors.Agent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Contains("Staged by a person", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyPersonStagedNaturalClassRecordWithoutMemberAuthorsStillRefusesAgent()
    {
        var (path, classId, a, b, c, d) = ProjectWithAClassAndExtras();
        Assert.True(EditClass(path, classId, [a, b], [a, b, c], TestActors.Person).Succeeded);
        StripMemberAuthors(path);
        var opC = Assert.Single(ProposalCommands.DeserializeDraft(DraftJson(path)).Operations).OperationId;

        Assert.Equal(RefusalCodes.AgentHumanOnly, EditClass(path, classId, [a, b, c], [a, b], TestActors.Agent).Refusal?.Code);
        Assert.Equal(RefusalCodes.AgentHumanOnly, Remove(path, [opC], TestActors.Agent).Refusal?.Code);

        Assert.True(EditClass(path, classId, [a, b, c], [a, b, c, d], TestActors.Agent).Succeeded);
        var merged = EditClassProvenance(path);
        Assert.False(merged.GetProperty("stagedByAgent").GetBoolean());
        Assert.False(MemberAuthorFlag(merged, c));
        Assert.True(MemberAuthorFlag(merged, d));

        Assert.True(EditClass(path, classId, [a, b, c, d], [a, b, c], TestActors.Agent).Succeeded);
        var refused = EditClass(path, classId, [a, b, c], [a, b], TestActors.Agent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Contains("Staged by a person", refused.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyUnknownAuthorNaturalClassRecordPreservesUnknownAuthorOnMerge()
    {
        var (path, classId, a, b, c, d) = ProjectWithAClassAndExtras();
        Assert.True(EditClass(path, classId, [a, b], [a, b, c], TestActors.Person).Succeeded);
        StripMemberAuthors(path);
        ForgetAuthors(path);

        Assert.True(EditClass(path, classId, [a, b, c], [a, b, c, d], TestActors.Agent).Succeeded);
        var merged = EditClassProvenance(path);
        Assert.False(merged.TryGetProperty("stagedByAgent", out _));
        Assert.False(merged.GetProperty("memberAuthors").GetProperty(MemberGuid(c)).TryGetProperty("stagedByAgent", out _));
        Assert.True(MemberAuthorFlag(merged, d));

        Assert.True(EditClass(path, classId, [a, b, c, d], [a, b, c], TestActors.Agent).Succeeded);
        var refused = EditClass(path, classId, [a, b, c], [a, b], TestActors.Agent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Contains("No known author", refused.Refusal!.Message, StringComparison.Ordinal);
    }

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

    [Fact]
    public void AnAgentCannotReorderOverAPersonsPendingAllomorphOrder()
    {
        for (var mine = 1; mine < Orders.Length; mine++)
        {
            var (path, entry, forms) = ProjectWithAlternates();
            var order = OrderAllomorphs(path, entry, forms, Orders[0], Orders[mine], TestActors.Person);
            Assert.True(order.Succeeded, order.Refusal?.Message);
            var before = DraftJson(path);

            for (var theirs = 0; theirs < Orders.Length; theirs++)
            {
                if (theirs == mine) continue;
                var over = OrderAllomorphs(path, entry, forms, Orders[mine], Orders[theirs], TestActors.Agent);
                Assert.True(over.Refusal?.Code == RefusalCodes.AgentHumanOnly, $"person {mine}, agent {theirs}");
                Assert.Equal(before, DraftJson(path));
            }
            Assert.True(OrderAllomorphs(path, entry, forms, Orders[mine], Orders[mine], TestActors.Agent).Succeeded);
        }
    }

    [Fact]
    public void AnAgentReordersOverItsOwnPendingAllomorphOrder()
    {
        var (path, entry, forms) = ProjectWithAlternates();
        Assert.True(OrderAllomorphs(path, entry, forms, Orders[0], Orders[3], TestActors.Agent).Succeeded);

        var again = OrderAllomorphs(path, entry, forms, Orders[3], Orders[4], TestActors.Agent);

        Assert.True(again.Succeeded, again.Refusal?.Message);
    }

    [Fact]
    public void AnAgentCannotReorderOverAPersonsPendingTemplateOrder()
    {
        string[] slots = [];
        string template = null!;
        var path = Project(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var category = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>()
                .GetObject(pristine.Seed.PartOfSpeechId);
            var seeded = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
            category.AffixTemplatesOS.Add(seeded);
            seeded.Name.set_String(cache.DefaultAnalWs, "ordered");
            slots = Enumerable.Range(0, 3).Select(number =>
            {
                var slot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
                category.AffixSlotsOC.Add(slot);
                slot.Name.set_String(cache.DefaultAnalWs, "slot " + number);
                seeded.PrefixSlotsRS.Add(slot);
                return CanonicalId.FromGuid(slot.Guid).Value;
            }).ToArray();
            template = CanonicalId.FromGuid(seeded.Guid).Value;
        }));
        CommandOutcome<ComposedOperationsResponse> Order(int[] read, int[] order, Actor actor) =>
            Compose(path, "compose-edit-affix-template", new
            {
                target = template,
                expectedPrefixSlots = read.Select(index => slots[index]).ToArray(),
                prefixSlots = order.Select(index => slots[index]).ToArray(),
                expectedSuffixSlots = Array.Empty<string>(),
                suffixSlots = Array.Empty<string>(),
            }, actor);

        AssertAPersonsOrderStands(path, Order);
    }

    [Fact]
    public void AnAgentCannotReorderOverAPersonsPendingConditionOrder()
    {
        string[] environments = [];
        string affix = null!;
        var path = Project(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            var allomorph = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(allomorph);
            allomorph.Form.set_String(cache.DefaultVernWs, "qo");
            environments = Enumerable.Range(0, 3).Select(number =>
            {
                var environment = cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
                cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
                environment.Name.set_String(cache.DefaultAnalWs, "position " + number);
                environment.StringRepresentation = TsStringUtils.MakeString("/ _ q" + number, cache.DefaultVernWs);
                allomorph.PositionRS.Add(environment);
                return CanonicalId.FromGuid(environment.Guid).Value;
            }).ToArray();
            affix = CanonicalId.FromGuid(allomorph.Guid).Value;
        }));
        CommandOutcome<ComposedOperationsResponse> Order(int[] read, int[] order, Actor actor) =>
            Compose(path, "compose-edit-allomorph-condition", new
            {
                target = affix,
                field = "position",
                expectedEnvironments = read.Select(index => environments[index]).ToArray(),
                environments = order.Select(index => environments[index]).ToArray(),
            }, actor);

        AssertAPersonsOrderStands(path, Order);
    }

    [Fact]
    public void AnAgentCannotStackMovesOnAPersonsPendingSenseOrder()
    {
        string[] senses = [];
        string entryId = null!;
        var path = Project(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            while (entry.SensesOS.Count < 3)
                entry.SensesOS.Add(cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create());
            senses = entry.SensesOS.Select(sense => CanonicalId.FromGuid(sense.Guid).Value).ToArray();
            entryId = CanonicalId.FromGuid(entry.Guid).Value;
        }));
        CommandOutcome<ComposedOperationsResponse> Order(int[] order, Actor actor) =>
            Compose(path, "compose-reorder-senses",
                new { entry = entryId, senses = order.Select(index => senses[index]).ToArray() }, actor);
        Assert.True(Order([1, 0, 2], TestActors.Person).Succeeded);
        var before = DraftJson(path);

        var over = Order([2, 1, 0], TestActors.Agent);

        Assert.Equal(RefusalCodes.AgentHumanOnly, over.Refusal?.Code);
        Assert.Equal(before, DraftJson(path));
    }

    [Fact]
    public void AgentRepeatingAPersonsAllomorphOrderWithoutCitationKeepsCitationGuideAndChangeId()
    {
        var (path, entry, forms) = ProjectWithAlternates();
        var citation = SIL.Motif.Contract.Model.OperationCitation.Create("Steere 1870", "p. 142");
        using (GuideCitation.Enter(["GDR-1"]))
        {
            var mine = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName,
                "order-allomorphs", JsonSerializer.Serialize(new
                {
                    target = entry,
                    expectedAlternates = Orders[0].Select(index => forms[index]).ToArray(),
                    alternates = Orders[2].Select(index => forms[index]).ToArray(),
                }), Citation: citation), TestActors.Person);
            Assert.True(mine.Succeeded, mine.Refusal?.Message);
        }
        var changeId = CanonicalId.Mint().Value;
        StampPendingListDetails(path, changeId, "word-kind", "qa", "qa reading");
        var beforeDraft = ProposalCommands.DeserializeDraft(DraftJson(path));
        var beforeGuides = beforeDraft.Operations
            .Select(op => SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(op.Provenance)?.Sections ?? [])
            .First(sections => sections.Count > 0);

        using (GuideCitation.Enter(["GDR-2"]))
        {
            var repeated = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName,
                "order-allomorphs", JsonSerializer.Serialize(new
                {
                    target = entry,
                    expectedAlternates = Orders[2].Select(index => forms[index]).ToArray(),
                    alternates = Orders[2].Select(index => forms[index]).ToArray(),
                })), TestActors.Agent);
            Assert.True(repeated.Succeeded, repeated.Refusal?.Message);
        }

        var afterDraft = ProposalCommands.DeserializeDraft(DraftJson(path));
        Assert.NotEmpty(afterDraft.Operations);
        foreach (var operation in afterDraft.Operations)
        {
            Assert.Equal(citation, SIL.Motif.Contract.Model.OperationCitation.FromProvenance(operation.Provenance));
            var guideRefs = SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(operation.Provenance);
            Assert.NotNull(guideRefs);
            Assert.Equal(SIL.Motif.Contract.Model.OperationGuideRefs.Person, guideRefs.By);
            Assert.Equal(2, guideRefs.Sections.Count);
            Assert.Equal(beforeGuides[0], guideRefs.Sections[0]);
            Assert.Equal(changeId, operation.Extensions?.GetProperty("changeId").GetString());
        }
        var provenance = afterDraft.ComposerProvenance.Single(entryItem =>
            entryItem.TryGetProperty("composer", out var composer) && composer.GetString() == "OrderAllomorphs");
        Assert.Equal(changeId, provenance.GetProperty("changeId").GetString());
        Assert.Equal("word-kind", provenance.GetProperty("kind").GetString());
        Assert.Equal("qa", provenance.GetProperty("word").GetString());
        Assert.Equal("qa reading", provenance.GetProperty("displayReading").GetString());
        Assert.Equal(TestActors.Person.Identity, provenance.GetProperty("stagedBy").GetString());
        Assert.False(provenance.GetProperty("stagedByAgent").GetBoolean());
        var provenanceGuides = provenance.GetProperty("guides").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal(2, provenanceGuides.Length);
        Assert.Equal(beforeGuides[0].ToString("D"), provenanceGuides[0]);
    }

    [Fact]
    public void AgentRepeatingAPersonsAllomorphOrderWithAdditionalCitationMergesBoth()
    {
        var (path, entry, forms) = ProjectWithAlternates();
        var firstCitation = SIL.Motif.Contract.Model.OperationCitation.Create("Steere 1870", "p. 142");
        var secondCitation = SIL.Motif.Contract.Model.OperationCitation.Create("Nurse 1983", "s. 4");
        using (GuideCitation.Enter(["GDR-1"]))
        {
            var mine = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName,
                "order-allomorphs", JsonSerializer.Serialize(new
                {
                    target = entry,
                    expectedAlternates = Orders[0].Select(index => forms[index]).ToArray(),
                    alternates = Orders[2].Select(index => forms[index]).ToArray(),
                }), Citation: firstCitation), TestActors.Person);
            Assert.True(mine.Succeeded, mine.Refusal?.Message);
        }
        var changeId = CanonicalId.Mint().Value;
        StampPendingListDetails(path, changeId, "word-kind", "qa", "qa reading");
        var firstSection = ProposalCommands.DeserializeDraft(DraftJson(path)).Operations
            .SelectMany(op => SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(op.Provenance)?.Sections ?? [])
            .First();

        using (GuideCitation.Enter(["GDR-1", "GDR-2"]))
        {
            var repeated = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName,
                "order-allomorphs", JsonSerializer.Serialize(new
                {
                    target = entry,
                    expectedAlternates = Orders[2].Select(index => forms[index]).ToArray(),
                    alternates = Orders[2].Select(index => forms[index]).ToArray(),
                }), Citation: secondCitation), TestActors.Agent);
            Assert.True(repeated.Succeeded, repeated.Refusal?.Message);
        }

        var afterDraft = ProposalCommands.DeserializeDraft(DraftJson(path));
        foreach (var operation in afterDraft.Operations)
        {
            var mergedCitation = SIL.Motif.Contract.Model.OperationCitation.FromProvenance(operation.Provenance);
            Assert.NotNull(mergedCitation);
            Assert.Contains("Steere 1870, p. 142", mergedCitation.ToString(), StringComparison.Ordinal);
            Assert.Contains("Nurse 1983, s. 4", mergedCitation.ToString(), StringComparison.Ordinal);
            var guideRefs = SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(operation.Provenance);
            Assert.NotNull(guideRefs);
            Assert.Equal(SIL.Motif.Contract.Model.OperationGuideRefs.Person, guideRefs.By);
            Assert.Equal(2, guideRefs.Sections.Count);
            Assert.Equal(firstSection, guideRefs.Sections[0]);
            Assert.Equal(guideRefs.Sections.Distinct().Count(), guideRefs.Sections.Count);
            Assert.Equal(changeId, operation.Extensions?.GetProperty("changeId").GetString());
        }
        var provenance = afterDraft.ComposerProvenance.Single(entryItem =>
            entryItem.TryGetProperty("composer", out var composer) && composer.GetString() == "OrderAllomorphs");
        Assert.Equal(changeId, provenance.GetProperty("changeId").GetString());
        Assert.False(provenance.GetProperty("stagedByAgent").GetBoolean());
        var provenanceGuides = provenance.GetProperty("guides").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal(2, provenanceGuides.Length);
        Assert.Equal(provenanceGuides.Distinct(StringComparer.Ordinal).Count(), provenanceGuides.Length);
    }

    [Fact]
    public void AgentRepeatingAPersonsSetGlossKeepsOrMergesCitationAndGuideRefs()
    {
        var path = Project();
        var sense = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
        var firstCitation = SIL.Motif.Contract.Model.OperationCitation.Create("Steere 1870", "p. 142");
        var secondCitation = SIL.Motif.Contract.Model.OperationCitation.Create("Nurse 1983", "s. 4");
        using (GuideCitation.Enter(["GDR-1"]))
        {
            Assert.True(ProposalCommands.AddSetGloss(
                new AddSetGlossRequest(path, Version, PendingChanges.DraftName, sense, "en", "gloss"),
                TestActors.Person, firstCitation).Succeeded);
        }
        var firstSection = ProposalCommands.DeserializeDraft(DraftJson(path)).Operations
            .SelectMany(op => SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(op.Provenance)?.Sections ?? [])
            .Single();

        using (GuideCitation.Enter(["GDR-2"]))
        {
            Assert.True(ProposalCommands.AddSetGloss(
                new AddSetGlossRequest(path, Version, PendingChanges.DraftName, sense, "en", "gloss"),
                TestActors.Agent, citation: null).Succeeded);
        }
        var afterFirst = Assert.Single(ProposalCommands.DeserializeDraft(DraftJson(path)).Operations);
        Assert.Equal(firstCitation, SIL.Motif.Contract.Model.OperationCitation.FromProvenance(afterFirst.Provenance));
        var firstGuides = SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(afterFirst.Provenance);
        Assert.NotNull(firstGuides);
        Assert.Equal(SIL.Motif.Contract.Model.OperationGuideRefs.Person, firstGuides.By);
        Assert.Equal(2, firstGuides.Sections.Count);
        Assert.Equal(firstSection, firstGuides.Sections[0]);

        using (GuideCitation.Enter(["GDR-1"]))
        {
            Assert.True(ProposalCommands.AddSetGloss(
                new AddSetGlossRequest(path, Version, PendingChanges.DraftName, sense, "en", "gloss"),
                TestActors.Agent, secondCitation).Succeeded);
        }
        var afterSecond = Assert.Single(ProposalCommands.DeserializeDraft(DraftJson(path)).Operations);
        var mergedCitation = SIL.Motif.Contract.Model.OperationCitation.FromProvenance(afterSecond.Provenance);
        Assert.NotNull(mergedCitation);
        Assert.Contains("Steere 1870, p. 142", mergedCitation.ToString(), StringComparison.Ordinal);
        Assert.Contains("Nurse 1983, s. 4", mergedCitation.ToString(), StringComparison.Ordinal);
        var secondGuides = SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(afterSecond.Provenance);
        Assert.Equal(firstGuides.Sections, secondGuides!.Sections);
        Assert.Equal(SIL.Motif.Contract.Model.OperationGuideRefs.Person, secondGuides.By);
    }

    [Fact]
    public void MergePendingMetadataKeepsPersonsCitationAndGuideRefsWhenIncomingAreNull()
    {
        var section = Guid.NewGuid();
        var citation = SIL.Motif.Contract.Model.OperationCitation.Create("Steere 1870", "p. 142");
        var guides = new SIL.Motif.Contract.Model.OperationGuideRefs(
            SIL.Motif.Contract.Model.OperationGuideRefs.Person, [section]);
        var changeId = CanonicalId.Mint().Value;
        var prior = new DraftOperation { OperationId = CanonicalId.Mint().Value, Kind = "k" };
        prior.Cite(citation);
        prior.CiteGuides(guides);
        prior.Extensions = JsonSerializer.SerializeToElement(new { changeId });

        var replacement = new DraftOperation { OperationId = CanonicalId.Mint().Value, Kind = "k" };
        ProposalCommands.MergePendingMetadata(replacement, prior.Provenance, prior.Extensions, null, null);

        Assert.Equal(citation, SIL.Motif.Contract.Model.OperationCitation.FromProvenance(replacement.Provenance));
        var actualGuides = SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(replacement.Provenance);
        Assert.NotNull(actualGuides);
        Assert.Equal(guides.By, actualGuides.By);
        Assert.Equal(guides.Sections, actualGuides.Sections);
        Assert.Equal(changeId, replacement.Extensions?.GetProperty("changeId").GetString());
    }

    [Fact]
    public void AgentRepeatingAPersonsSameIdentityEditKeepsCitationGuideAndExtensions()
    {
        string analysisId = null!;
        var senseId = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
        var path = Project(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
            wordform.Form.set_String(cache.DefaultVernWs, "qa");
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = entry.LexemeFormOA;
            bundle.MsaRA = entry.SensesOS[0].MorphoSyntaxAnalysisRA;
            analysisId = CanonicalId.FromGuid(analysis.Guid).Value;
        }));
        var firstCitation = SIL.Motif.Contract.Model.OperationCitation.Create("Steere 1870", "p. 142");
        var secondCitation = SIL.Motif.Contract.Model.OperationCitation.Create("Nurse 1983", "s. 4");
        using (GuideCitation.Enter(["GDR-1"]))
        {
            var mine = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName,
                "compose-set-morph-bundle-sense", JsonSerializer.Serialize(new
                {
                    analysis = analysisId,
                    index = 0,
                    sense = senseId,
                }), Citation: firstCitation), TestActors.Person);
            Assert.True(mine.Succeeded, mine.Refusal?.Message);
        }
        var changeId = CanonicalId.Mint().Value;
        StampPendingListDetails(path, changeId, "morph-sense", "qa", "qa bundle");
        var extraProvenance = JsonSerializer.SerializeToElement(new { type = "note", value = "kept" });
        using (var database = ProjectMotifDatabase.Open(path))
        {
            var repository = new ProposalRepository(database);
            var current = repository.GetDraft(PendingChanges.DraftName).ProposalJson!;
            var draft = ProposalCommands.DeserializeDraft(current);
            Assert.Single(draft.Operations).Provenance.Add(extraProvenance);
            Assert.True(repository.TrySaveDraft(PendingChanges.DraftName, current, ProposalCommands.SerializeDraft(draft)));
        }
        var firstSection = ProposalCommands.DeserializeDraft(DraftJson(path)).Operations
            .SelectMany(op => SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(op.Provenance)?.Sections ?? [])
            .Single();

        using (GuideCitation.Enter(["GDR-1", "GDR-2"]))
        {
            var repeated = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, PendingChanges.DraftName,
                "compose-set-morph-bundle-sense", JsonSerializer.Serialize(new
                {
                    analysis = analysisId,
                    index = 0,
                    sense = senseId,
                }), Citation: secondCitation), TestActors.Agent);
            Assert.True(repeated.Succeeded, repeated.Refusal?.Message);
        }

        var afterDraft = ProposalCommands.DeserializeDraft(DraftJson(path));
        var operation = Assert.Single(afterDraft.Operations);
        var mergedCitation = SIL.Motif.Contract.Model.OperationCitation.FromProvenance(operation.Provenance);
        Assert.NotNull(mergedCitation);
        Assert.Contains("Steere 1870, p. 142", mergedCitation.ToString(), StringComparison.Ordinal);
        Assert.Contains("Nurse 1983, s. 4", mergedCitation.ToString(), StringComparison.Ordinal);
        var guideRefs = SIL.Motif.Contract.Model.OperationGuideRefs.FromProvenance(operation.Provenance);
        Assert.NotNull(guideRefs);
        Assert.Equal(SIL.Motif.Contract.Model.OperationGuideRefs.Person, guideRefs.By);
        Assert.Equal(2, guideRefs.Sections.Count);
        Assert.Equal(firstSection, guideRefs.Sections[0]);
        Assert.Contains(operation.Provenance, entry => JsonElement.DeepEquals(entry, extraProvenance));
        Assert.Equal(changeId, operation.Extensions?.GetProperty("changeId").GetString());
        var provenance = afterDraft.ComposerProvenance.Single(entryItem =>
            entryItem.TryGetProperty("composer", out var composer) && composer.GetString() == "SetMorphBundleSense");
        Assert.Equal(changeId, provenance.GetProperty("changeId").GetString());
        Assert.Equal("morph-sense", provenance.GetProperty("kind").GetString());
        Assert.Equal("qa", provenance.GetProperty("word").GetString());
        Assert.Equal("qa bundle", provenance.GetProperty("displayReading").GetString());
        Assert.Equal(TestActors.Person.Identity, provenance.GetProperty("stagedBy").GetString());
        Assert.False(provenance.GetProperty("stagedByAgent").GetBoolean());
        var provenanceGuides = provenance.GetProperty("guides").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal(2, provenanceGuides.Length);
        Assert.Equal(firstSection.ToString("D"), provenanceGuides[0]);
    }

    private static void StampPendingListDetails(string path, string changeId, string kind, string word, string displayReading)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var current = repository.GetDraft(PendingChanges.DraftName).ProposalJson!;
        var draft = ProposalCommands.DeserializeDraft(current);
        foreach (var operation in draft.Operations)
            operation.Extensions = JsonSerializer.SerializeToElement(new { changeId });
        for (var index = 0; index < draft.ComposerProvenance.Count; index++)
        {
            var entry = System.Text.Json.Nodes.JsonNode.Parse(draft.ComposerProvenance[index].GetRawText())!.AsObject();
            entry["changeId"] = changeId;
            entry["kind"] = kind;
            entry["word"] = word;
            entry["displayReading"] = displayReading;
            draft.ComposerProvenance[index] = JsonSerializer.SerializeToElement(entry);
        }
        Assert.True(repository.TrySaveDraft(PendingChanges.DraftName, current, ProposalCommands.SerializeDraft(draft)));
    }

    private static readonly int[][] Orders = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];

    private void AssertAPersonsOrderStands(
        string path, Func<int[], int[], Actor, CommandOutcome<ComposedOperationsResponse>> order)
    {
        var mine = order(Orders[0], Orders[2], TestActors.Person);
        Assert.True(mine.Succeeded, mine.Refusal?.Message);
        var before = DraftJson(path);

        foreach (var theirs in Orders.Where(other => !other.SequenceEqual(Orders[2])))
        {
            var over = order(Orders[2], theirs, TestActors.Agent);
            Assert.True(over.Refusal?.Code == RefusalCodes.AgentHumanOnly,
                $"agent {string.Join("", theirs)}: {over.Refusal?.Code ?? "accepted"} {over.Refusal?.Message}");
            Assert.Equal(before, DraftJson(path));
        }
    }

    private static CommandOutcome<ComposedOperationsResponse> OrderAllomorphs(
        string path, string entry, string[] forms, int[] read, int[] order, Actor actor) =>
        Compose(path, "order-allomorphs", new
        {
            target = entry,
            expectedAlternates = read.Select(index => forms[index]).ToArray(),
            alternates = order.Select(index => forms[index]).ToArray(),
        }, actor);

    private (string Path, string Entry, string[] Forms) ProjectWithAlternates()
    {
        string[] forms = [];
        string entryId = null!;
        var path = Project(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
            forms = new[] { "qa", "qe", "qi" }.Select(spelling =>
            {
                var form = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                entry.AlternateFormsOS.Add(form);
                form.Form.set_String(cache.DefaultVernWs, spelling);
                return CanonicalId.FromGuid(form.Guid).Value;
            }).ToArray();
            entryId = CanonicalId.FromGuid(entry.Guid).Value;
        }));
        return (path, entryId, forms);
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

    private static JsonElement EditClassProvenance(string path) =>
        ProposalCommands.DeserializeDraft(DraftJson(path)).ComposerProvenance.Single(entry =>
            entry.TryGetProperty("composer", out var composer) && composer.GetString() == "EditNaturalClass");

    private static bool MemberAuthorFlag(JsonElement provenance, string memberId) =>
        provenance.GetProperty("memberAuthors").GetProperty(MemberGuid(memberId)).GetProperty("stagedByAgent").GetBoolean();

    private static string MemberGuid(string memberId) => CanonicalId.Parse(memberId).ToGuid().ToString("D");

    // Stands in for a Draft written before per-member authors were recorded.
    private static void StripMemberAuthors(string path)
    {
        using var database = ProjectMotifDatabase.Open(path);
        var repository = new ProposalRepository(database);
        var current = repository.GetDraft(PendingChanges.DraftName).ProposalJson!;
        var draft = ProposalCommands.DeserializeDraft(current);
        for (var index = 0; index < draft.ComposerProvenance.Count; index++)
        {
            var entry = System.Text.Json.Nodes.JsonNode.Parse(draft.ComposerProvenance[index].GetRawText())!.AsObject();
            entry.Remove("memberAuthors");
            draft.ComposerProvenance[index] = JsonSerializer.SerializeToElement(entry);
        }
        Assert.True(repository.TrySaveDraft(PendingChanges.DraftName, current, ProposalCommands.SerializeDraft(draft)));
    }

    private (string Path, string ClassId, string A, string B) ProjectWithAClass()
    {
        var (path, classId, a, b, _, _) = ProjectWithAClassAndExtras();
        return (path, classId, a, b);
    }

    private (string Path, string ClassId, string A, string B, string C, string D) ProjectWithAClassAndExtras()
    {
        Guid classId = default, a = default, b = default, c = default, d = default;
        var path = Project(cache => NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            if (data.PhonemeSetsOS.Count == 0)
                data.PhonemeSetsOS.Add(cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create());
            var phonemes = cache.ServiceLocator.GetInstance<IPhPhonemeFactory>();
            var first = phonemes.Create();
            var second = phonemes.Create();
            var third = phonemes.Create();
            var fourth = phonemes.Create();
            data.PhonemeSetsOS[0].PhonemesOC.Add(first);
            data.PhonemeSetsOS[0].PhonemesOC.Add(second);
            data.PhonemeSetsOS[0].PhonemesOC.Add(third);
            data.PhonemeSetsOS[0].PhonemesOC.Add(fourth);
            foreach (var (phoneme, spelling) in new[] { (first, "qa"), (second, "qe"), (third, "qi"), (fourth, "qo") })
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
            (classId, a, b, c, d) = (naturalClass.Guid, first.Guid, second.Guid, third.Guid, fourth.Guid);
        }));
        return (path, CanonicalId.FromGuid(classId).Value, CanonicalId.FromGuid(a).Value,
            CanonicalId.FromGuid(b).Value, CanonicalId.FromGuid(c).Value, CanonicalId.FromGuid(d).Value);
    }
}
