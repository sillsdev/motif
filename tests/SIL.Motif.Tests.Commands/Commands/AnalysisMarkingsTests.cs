using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class AnalysisMarkingsTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.Tests.CommandScratch", Guid.NewGuid().ToString("N"));
    [Fact]
    public void AcceptNewSetAddsEachMissingReadingOnceAndUndoRemovesTheAction()
    {
        var scenario = NewScenario("accept-complete");
        var reading = Reading(scenario.FormId, scenario.MsaId);
        RecordAssessment(scenario, [Word(scenario.Word, "analysed", [reading, reading])]);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;

        var accepted = PendingChanges.AcceptNewSet(new AcceptNewSetRequest(scenario.Path, ProductVersion,
            initial.Revision, "assessment-accept", WordformId: scenario.WordformId), TestActors.Person);

        Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
        var change = Assert.Single(accepted.Value!.Changes);
        Assert.Equal("add-candidate", change.Kind);
        Assert.Single(change.OperationIds);
        Assert.Equal(ChangeFitStatus.Fits, Assert.Single(accepted.Value.FitSummary).Status);

        var repeated = PendingChanges.AcceptNewSet(new AcceptNewSetRequest(scenario.Path, ProductVersion,
            accepted.Value.Revision, "assessment-accept", WordformId: scenario.WordformId), TestActors.Person);
        Assert.True(repeated.Succeeded, repeated.Refusal?.Message);
        Assert.Equal(accepted.Value.Revision, repeated.Value!.Revision);
        Assert.Single(repeated.Value.Changes);

        var undone = PendingChanges.Remove(new RemovePendingChangeRequest(scenario.Path, ProductVersion,
            repeated.Value.Revision, change.ChangeId), TestActors.Person);
        Assert.True(undone.Succeeded, undone.Refusal?.Message);
        Assert.Empty(undone.Value!.Changes);
    }

    [Fact]
    public void AnAnalysisAcceptedAppliedThenDeletedIsNotGivenItsIdentityAgainByTheNextAccept()
    {
        var scenario = NewScenario("accept-then-delete");
        var reading = Reading(scenario.FormId, scenario.MsaId);
        RecordAssessment(scenario, [Word(scenario.Word, "analysed", [reading])]);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var accepted = PendingChanges.AcceptNewSet(new AcceptNewSetRequest(scenario.Path, ProductVersion,
            initial.Revision, "assessment-accept", WordformId: scenario.WordformId), TestActors.Person);
        Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
        ApplyDraft(scenario.Path, PendingChanges.DraftName);
        Guid created;
        using (var cacheLease = ProjectApplyLease.TryAcquire(scenario.Path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(scenario.Path, cacheLease))
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
            var analysis = Assert.Single(wordform.AnalysesOC);
            created = analysis.Guid;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () => analysis.Delete());
            new FwDataProjectLoader().Save(cache);
        }
        CaptureBaseline(scenario.Path);
        scenario = scenario with { BaselineToken = CurrentBaseline(scenario.Path).Baseline.Token };
        RecordAssessment(scenario, [Word(scenario.Word, "analysed", [reading])], "assessment-again");

        var current = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var again = PendingChanges.AcceptNewSet(new AcceptNewSetRequest(scenario.Path, ProductVersion,
            current.Revision, "assessment-again", WordformId: scenario.WordformId), TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);

        using var database = OpenDatabase(scenario.Path);
        var repository = new ProposalRepository(database);
        var draft = repository.GetDraft(PendingChanges.DraftName);
        var recreated = Assert.Single(ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(
            ProposalCommands.DeserializeDraft(draft.ProposalJson!))).Operations,
            operation => operation.Kind == "analysis/wfiWordform/createAnalyses").EntityId!.Value;
        Assert.NotEqual(CanonicalId.FromGuid(created), recreated);
    }

    [Fact]
    public void PendingChangeSnapshotCanDriveRedoThroughThePutCommand()
    {
        var scenario = NewScenario("redo-spelling");
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var intent = new ChangeIntent("redo-spelling", "incorrect-spelling", scenario.WordformId,
            scenario.Word);

        var staged = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion,
            initial.Revision, intent), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var reloaded = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion));
        Assert.True(reloaded.Succeeded, reloaded.Refusal?.Message);
        var recordedIntent = Assert.Single(reloaded.Value!.Changes).StagingIntent;
        Assert.Equal(intent, recordedIntent);
        var removed = PendingChanges.Remove(new RemovePendingChangeRequest(scenario.Path, ProductVersion,
            reloaded.Value.Revision, intent.ChangeId), TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        var redone = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion,
            removed.Value!.Revision, recordedIntent!), TestActors.Person);

        Assert.True(redone.Succeeded, redone.Refusal?.Message);
        var restored = Assert.Single(redone.Value!.Changes);
        Assert.Equal(intent.ChangeId, restored.ChangeId);
        Assert.Equal(intent.Kind, restored.Kind);
        Assert.Equal(intent.WordformId, restored.WordformId);
        Assert.Equal(intent.Word, restored.Word);
    }

    [Theory]
    [InlineData("capped", true, false)]
    [InlineData("skipped", false, false)]
    [InlineData("timed-out", false, true)]
    [InlineData("analysed", false, false, true)]
    [InlineData("analysed", false, false, false, "no projection")]
    public void AcceptNewSetRefusesIncompleteOrSkippedWordsWithoutWriting(string outcome, bool capped,
        bool timedOut, bool invalidShape = false, string? unavailable = null)
    {
        var scenario = NewScenario($"accept-{outcome}-{invalidShape}-{unavailable is not null}");
        var reading = Reading(scenario.FormId, scenario.MsaId);
        var word = Word(scenario.Word, outcome, [reading], capped, timedOut);
        word = word with
        {
            Morphology = word.Morphology! with
            {
                InvalidShape = invalidShape,
                Unavailable = unavailable is null ? [] : [unavailable],
            },
        };
        RecordAssessment(scenario, [word]);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;

        var accepted = PendingChanges.AcceptNewSet(new AcceptNewSetRequest(scenario.Path, ProductVersion,
            initial.Revision, "assessment-accept", WordformId: scenario.WordformId), TestActors.Person);

        Assert.False(accepted.Succeeded);
        Assert.Equal("change.assessment-incomplete", accepted.Refusal?.Code);
        Assert.Contains("complete Assessment", accepted.Refusal!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AcceptNewSetSupportsTextAndSelectionScopesAndUndoGroup(bool useTextScope)
    {
        var scenario = NewScenario("accept-scope-" + useTextScope);
        var text = AddTextWithSecondWord(scenario);
        scenario = text.Scenario;
        var reading = Reading(scenario.FormId, scenario.MsaId);
        RecordAssessment(scenario,
        [
            Word(scenario.Word, "analysed", [reading]),
            Word(text.OtherWord, "analysed", [reading]),
        ]);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var request = new AcceptNewSetRequest(scenario.Path, ProductVersion, initial.Revision,
            "assessment-accept", TextId: useTextScope ? text.TextId : null, Selection: !useTextScope);

        var accepted = PendingChanges.AcceptNewSet(request, TestActors.Person);

        Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
        Assert.Equal(2, accepted.Value!.Changes.Count);
        Assert.All(accepted.Value.Changes, change => Assert.NotNull(change.GroupId));
        var groupId = Assert.Single(accepted.Value.Changes.Select(change => change.GroupId).Distinct());
        Assert.NotNull(groupId);

        var undone = PendingChanges.Remove(new RemovePendingChangeRequest(scenario.Path, ProductVersion,
            accepted.Value.Revision, groupId!), TestActors.Person);

        Assert.True(undone.Succeeded, undone.Refusal?.Message);
        Assert.Empty(undone.Value!.Changes);
    }

    [Fact]
    public void AcceptNewSetNamesASelectionWordThatIsNotInTheFieldWorksProject()
    {
        var scenario = NewScenario("accept-pasted-word");
        var reading = Reading(scenario.FormId, scenario.MsaId);
        RecordAssessment(scenario, [Word("pasted-word", "analysed", [reading])]);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;

        var accepted = PendingChanges.AcceptNewSet(new AcceptNewSetRequest(scenario.Path, ProductVersion,
            initial.Revision, "assessment-accept", Selection: true), TestActors.Person);

        Assert.False(accepted.Succeeded);
        Assert.Contains("isn't in the FieldWorks project", accepted.Refusal!.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeleteAnalysisProposal_RoundTripsThroughSerializationAndContractParsing()
    {
        var proposalId = CanonicalId.Mint().Value;
        var operationId = CanonicalId.Mint().Value;
        var target = CanonicalId.Mint().Value;
        var draft = new DraftDocument
        {
            ProposalId = proposalId,
            ContractVersions = new Dictionary<string, string> { ["analysis"] = "1.0" },
            Operations =
            [
                new DraftOperation
                {
                    OperationId = operationId,
                    Kind = "analysis/wfiAnalysis/delete",
                    Target = target,
                },
            ],
        };

        var firstRead = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        var parsedOperation = Assert.Single(firstRead.Operations);
        var roundTrip = ProposalCommands.BuildProposalJson(new DraftDocument
        {
            ProposalId = firstRead.ProposalId.Value,
            ContractVersions = new Dictionary<string, string>(firstRead.ContractVersions),
            Requires = firstRead.Requires.Select(item => item.Value).ToList(),
            Operations = firstRead.Operations.Select(operation => new DraftOperation
            {
                OperationId = operation.OperationId.Value,
                Kind = operation.Kind,
                Target = operation.Target?.Value,
                After = operation.After is { } after
                    ? after.EnumerateObject().ToDictionary(property => property.Name,
                        property => property.Value.Clone(), StringComparer.Ordinal)
                    : new Dictionary<string, JsonElement>(StringComparer.Ordinal),
            }).ToList(),
        });
        var secondRead = ProposalJsonParser.Parse(roundTrip);
        var deletion = Assert.Single(secondRead.Operations);

        Assert.Equal("analysis/wfiAnalysis/delete", deletion.Kind);
        Assert.Equal(operationId, deletion.OperationId.Value);
        Assert.Equal(target, deletion.Target!.Value.Value);
        Assert.Equal(JsonValueKind.Object, deletion.After!.Value.ValueKind);
        Assert.Empty(deletion.After.Value.EnumerateObject());
    }

    [Fact]
    public void RemoveAnalysisNoLongerFitsAfterItsReadingChanges()
    {
        var scenario = NewScenario("remove-changed-reading");
        Guid analysisId = Guid.Empty;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
                    .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = cache.ServiceLocator.GetInstance<IMoFormRepository>()
                    .GetObject(Guid.Parse(scenario.FormId));
                bundle.MsaRA = cache.ServiceLocator.GetInstance<IMoMorphSynAnalysisRepository>()
                    .GetObject(Guid.Parse(scenario.MsaId));
                analysisId = analysis.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }
        CaptureBaseline(scenario.Path);
        AssertStoredAnalysisInCurrentBaseline(scenario, analysisId);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var staged = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, CanonicalId.Mint().Value, scenario.WordformId, scenario.Word,
            CanonicalId.FromGuid(analysisId).Value), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var stagedChange = Assert.Single(staged.Value!.Changes);
        Assert.Equal(ChangeFitStatus.Fits, Assert.Single(staged.Value.FitSummary).Status);

        using (var cache = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(analysisId);
                analysis.MorphBundlesOS[0].MorphRA = cache.ServiceLocator.GetInstance<IMoFormRepository>()
                    .GetObject(pristine.Seed.SecondLexemeFormId);
            });
            new FwDataProjectLoader().Save(cache);
        }
        File.SetLastWriteTimeUtc(scenario.Path, File.GetLastWriteTimeUtc(scenario.Path).AddMinutes(1));

        var changed = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion));

        Assert.True(changed.Succeeded, changed.Refusal?.Message);
        Assert.Equal(ChangeFitStatus.NoLongerFits, Assert.Single(changed.Value!.FitSummary).Status);
        Assert.Contains("changed its reading", Assert.Single(changed.Value.FitSummary).Reasons[0],
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(stagedChange.ChangeId, Assert.Single(changed.Value.Changes).ChangeId);
    }

    [Fact]
    public void RemoveAnalysisDeduplicatesSelectionAndCollectsEveryAnalysisUsedByAText()
    {
        var scenario = NewScenario("remove-bulk");
        Guid analysisId = Guid.Empty;
        Guid textId = Guid.Empty;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
                    .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                analysis.MorphBundlesOS.Add(bundle);
                bundle.MorphRA = cache.ServiceLocator.GetInstance<IMoFormRepository>()
                    .GetObject(Guid.Parse(scenario.FormId));
                bundle.MsaRA = cache.ServiceLocator.GetInstance<IMoMorphSynAnalysisRepository>()
                    .GetObject(Guid.Parse(scenario.MsaId));
                var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create();
                textId = text.Guid;
                text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                text.ContentsOA.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(scenario.Word, cache.DefaultVernWs);
                paragraph.SegmentsOS[0].AnalysesRS.Add(analysis);
                analysisId = analysis.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }
        CaptureBaseline(scenario.Path);
        AssertStoredAnalysisInCurrentBaseline(scenario, analysisId);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var duplicateIds = new[] { CanonicalId.FromGuid(analysisId).Value, CanonicalId.FromGuid(analysisId).Value };

        var selected = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, AnalysisIds: duplicateIds), TestActors.Person);

        Assert.True(selected.Succeeded, selected.Refusal?.Message);
        Assert.Single(selected.Value!.Changes);
        Assert.Single(selected.Value.FitSummary);
        var undone = PendingChanges.Remove(new RemovePendingChangeRequest(scenario.Path, ProductVersion,
            selected.Value.Revision, selected.Value.Changes[0].ChangeId), TestActors.Person);
        Assert.True(undone.Succeeded, undone.Refusal?.Message);

        var textRemoval = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            undone.Value!.Revision, TextId: textId), TestActors.Person);

        Assert.True(textRemoval.Succeeded, textRemoval.Refusal?.Message);
        Assert.Single(textRemoval.Value!.Changes);
        Assert.Single(textRemoval.Value.FitSummary);
    }

    private static readonly Actor McpActor = TestActors.McpAs("lane/agent/session");

    // The stagedByAgent stamp of every provenance entry that carries a change id, keyed by that id.
    private static Dictionary<string, bool?> Stamps(string path)
    {
        using var database = OpenDatabase(path);
        var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        return stored["composerProvenance"]!.AsArray().Where(entry => entry!["changeId"] is not null)
            .ToDictionary(entry => entry!["changeId"]!.GetValue<string>(),
                entry => entry!["stagedByAgent"]?.GetValue<bool>());
    }

    private static Dictionary<string, (string? StagedBy, bool? StagedByAgent)> Authorship(string path)
    {
        using var database = OpenDatabase(path);
        var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        return stored["composerProvenance"]!.AsArray().Where(entry => entry!["changeId"] is not null)
            .ToDictionary(entry => entry!["changeId"]!.GetValue<string>(),
                entry => (entry!["stagedBy"]?.GetValue<string>(), entry["stagedByAgent"]?.GetValue<bool>()));
    }

    private static CommandOutcome<PendingChangesSnapshot> RemoveAs(string path, string changeId, Actor actor)
    {
        var revision = PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Revision;
        return PendingChanges.Remove(new RemovePendingChangeRequest(path, ProductVersion, revision, changeId), actor);
    }

    [Fact]
    public void APersonsPutIsStampedAsPersonAndAnMcpCallerIsRefusedItsRemoval()
    {
        var scenario = NewScenario("stamp-put");
        var revision = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Revision;
        var changeId = CanonicalId.Mint().Value;
        var staged = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion, revision,
            new ChangeIntent(changeId, "incorrect-spelling", scenario.WordformId, scenario.Word)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        Assert.False(Stamps(scenario.Path)[changeId]);
        var refused = RemoveAs(scenario.Path, changeId, McpActor);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(changeId, refused.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.Contains("Ask the person to remove it.", refused.Refusal.Message);
        Assert.DoesNotContain("--autonomous", refused.Refusal.Message);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Changes);
    }

    [Fact]
    public void AnMcpCallerRemovesItsOwnPutAnalysisRemoval()
    {
        var scenario = NewScenario("stamp-put-agent");
        Guid analysisId = Guid.Empty;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
                    .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                analysisId = analysis.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }
        CaptureBaseline(scenario.Path);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var changeId = CanonicalId.Mint().Value;
        var staged = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, changeId, scenario.WordformId, scenario.Word, CanonicalId.FromGuid(analysisId).Value), McpActor);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        Assert.True(Stamps(scenario.Path)[changeId]);
        var removed = RemoveAs(scenario.Path, changeId, McpActor);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Empty(removed.Value!.Changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RemoveAnalysisBySelectionStampsWhoStagedIt(bool byAgent)
    {
        var scenario = NewScenario("stamp-remove-" + byAgent);
        Guid analysisId = Guid.Empty;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
                    .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                analysisId = analysis.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }
        CaptureBaseline(scenario.Path);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;

        var staged = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, AnalysisIds: [CanonicalId.FromGuid(analysisId).Value]), byAgent ? McpActor : TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var change = Assert.Single(staged.Value!.Changes);
        Assert.Equal(byAgent, Stamps(scenario.Path)[change.ChangeId]);
    }

    [Fact]
    public void AnMcpCallerIsRefusedAGroupWithAPersonsMemberAndNothingIsRemoved()
    {
        var scenario = NewScenario("stamp-group");
        var text = AddTextWithSecondWord(scenario);
        scenario = text.Scenario;
        var reading = Reading(scenario.FormId, scenario.MsaId);
        RecordAssessment(scenario,
        [
            Word(scenario.Word, "analysed", [reading]),
            Word(text.OtherWord, "analysed", [reading]),
        ]);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var accepted = PendingChanges.AcceptNewSet(new AcceptNewSetRequest(scenario.Path, ProductVersion,
            initial.Revision, "assessment-accept", TextId: text.TextId), McpActor);
        Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
        var changes = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Changes;
        Assert.Equal(2, changes.Count);
        var groupId = Assert.Single(changes.Select(change => change.GroupId).Distinct())!;
        Assert.All(Stamps(scenario.Path).Values, stamp => Assert.True(stamp));

        var personsChange = changes[0].ChangeId;
        using (var database = OpenDatabase(scenario.Path))
        {
            var repository = new ProposalRepository(database);
            var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            foreach (var entry in stored["composerProvenance"]!.AsArray())
                if (entry!["changeId"]?.GetValue<string>() == personsChange)
                    entry.AsObject()["stagedByAgent"] = false;
            repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        }

        var refused = RemoveAs(scenario.Path, groupId, McpActor);

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(personsChange, refused.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.Equal(2, PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Changes.Count);
        var byPerson = RemoveAs(scenario.Path, groupId, TestActors.Person);
        Assert.True(byPerson.Succeeded, byPerson.Refusal?.Message);
        Assert.Empty(byPerson.Value!.Changes);
    }

    [Fact]
    public void ExplicitActorControlsAuthorshipAcrossPendingChangeOperations()
    {
        var scenario = NewScenario("explicit-actor-pending");
        Guid analysisId = Guid.Empty;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
                    .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                wordform.AnalysesOC.Add(analysis);
                analysisId = analysis.Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }
        CaptureBaseline(scenario.Path);
        scenario = scenario with { BaselineToken = CurrentBaseline(scenario.Path).Baseline.Token };
        var reading = Reading(scenario.FormId, scenario.MsaId);
        RecordAssessment(scenario, [Word(scenario.Word, "analysed", [reading])]);

        var explicitAgent = TestActors.McpAs("explicit-agent");
        var explicitPerson = TestActors.PersonAs("explicit-person");
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;

        var agentSpellingRefused = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion,
            initial.Revision, new ChangeIntent("agent-spelling", "incorrect-spelling", scenario.WordformId, scenario.Word)),
            explicitAgent);
        Assert.Equal(RefusalCodes.ComposeSpellingPersonOnly, agentSpellingRefused.Refusal?.Code);

        var agentRemovalId = CanonicalId.Mint().Value;
        var agentStaged = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, agentRemovalId, scenario.WordformId, scenario.Word, CanonicalId.FromGuid(analysisId).Value),
            explicitAgent);
        Assert.True(agentStaged.Succeeded, agentStaged.Refusal?.Message);
        Assert.Equal((explicitAgent.Identity, true), Authorship(scenario.Path)[agentRemovalId]);

        var personSpellingId = CanonicalId.Mint().Value;
        var personStaged = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion,
            agentStaged.Value!.Revision, new ChangeIntent(personSpellingId, "incorrect-spelling", scenario.WordformId, scenario.Word)),
            explicitPerson);
        Assert.True(personStaged.Succeeded, personStaged.Refusal?.Message);
        Assert.Equal((explicitPerson.Identity, false), Authorship(scenario.Path)[personSpellingId]);

        var accepted = PendingChanges.AcceptNewSet(new AcceptNewSetRequest(scenario.Path, ProductVersion,
            personStaged.Value!.Revision, "assessment-accept", WordformId: scenario.WordformId), explicitPerson);
        Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
        var acceptedId = Assert.Single(accepted.Value!.Changes, change => change.Kind == "add-candidate").ChangeId;
        Assert.Equal((explicitPerson.Identity, false), Authorship(scenario.Path)[acceptedId]);

        // Bulk --all-agent-staged as explicit person keeps person changes.
        var bulkByPerson = PendingChanges.Remove(new RemovePendingChangeRequest(scenario.Path, ProductVersion,
            accepted.Value.Revision, AllAgentStaged: true), explicitPerson);
        Assert.True(bulkByPerson.Succeeded, bulkByPerson.Refusal?.Message);
        Assert.DoesNotContain(bulkByPerson.Value!.Changes, change => change.ChangeId == agentRemovalId);
        Assert.Contains(bulkByPerson.Value.Changes, change => change.ChangeId == personSpellingId);

        var refusedPersonRemove = RemoveAs(scenario.Path, personSpellingId, explicitAgent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refusedPersonRemove.Refusal?.Code);

        var allowedPersonRemove = RemoveAs(scenario.Path, personSpellingId, explicitPerson);
        Assert.True(allowedPersonRemove.Succeeded, allowedPersonRemove.Refusal?.Message);
    }

    private Scenario NewScenario(string word)
    {
        using var cache = pristine.NewScratch();
        var project = cache.ServiceLocator.GetInstance<ILexEntryRepository>()
            .GetObject(pristine.Seed.FirstEntryId);
        var msaId = project.MorphoSyntaxAnalysesOC.First().Guid;
        Guid wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)).Guid);
        var path = cache.ProjectId.Path;
        new FwDataProjectLoader().Save(cache);
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
        var token = CurrentBaseline(path).Baseline.Token;
        return new Scenario(path, word, CanonicalId.FromGuid(wordformId).Value,
            pristine.Seed.FirstLexemeFormId.ToString("D"), msaId.ToString("D"), token);
    }

    private (Scenario Scenario, Guid TextId, string OtherWord) AddTextWithSecondWord(Scenario scenario)
    {
        const string otherWord = "accept-second-word";
        Guid textId = Guid.Empty;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var first = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
                    .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
                var second = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                    .Create(TsStringUtils.MakeString(otherWord, cache.DefaultVernWs));
                var firstAnalysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                var secondAnalysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                first.AnalysesOC.Add(firstAnalysis);
                second.AnalysesOC.Add(secondAnalysis);

                var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create();
                textId = text.Guid;
                text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
                var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                text.ContentsOA.ParagraphsOS.Add(paragraph);
                paragraph.Contents = TsStringUtils.MakeString(scenario.Word + " " + otherWord,
                    cache.DefaultVernWs);
                paragraph.SegmentsOS[0].AnalysesRS.Add(firstAnalysis);
                paragraph.SegmentsOS[0].AnalysesRS.Add(secondAnalysis);
            });
            new FwDataProjectLoader().Save(cache);
        }
        CaptureBaseline(scenario.Path);
        return (scenario with { BaselineToken = CurrentBaseline(scenario.Path).Baseline.Token }, textId, otherWord);
    }

    private static void RecordAssessment(Scenario scenario, IReadOnlyList<AssessedWord> words,
        string assessmentId = "assessment-accept")
    {
        using var database = OpenDatabase(scenario.Path);
        var selection = Selection.Create("analysis markings", words.Select(word => word.Word));
        new AssessmentRepository(database).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "test",
            Kind: AssessmentKind.Coverage.ToStoredKind(),
            ScopeJson: "{}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(selection, "whitespace-and-punctuation", "1"),
            BaselineToken: JsonSerializer.Serialize(scenario.BaselineToken),
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "test-model",
            Pipeline: "test",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(words),
            SavedUtc: "2026-09-28T12:00:00Z"
        ));
    }

    // Applies a Draft's operations directly and records it as applied, as the store does after a real Apply.
    private static void ApplyDraft(string path, string name)
    {
        using var database = OpenDatabase(path);
        var repository = new ProposalRepository(database);
        var record = repository.GetDraft(name);
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(
            ProposalCommands.DeserializeDraft(record.ProposalJson!)));
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(path))
        {
            using (var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadPrivateCache(path), name))
                ProposalApplier.Apply(cache, proposal, ProposalDryRunner.Run(scratch, proposal).Anchor, "tester", "", ApplyModes.Person);
            new FwDataProjectLoader().Save(cache);
        }
        repository.Finalize(name, IntentDigest.Compute(proposal), ProposalCommands.BuildProposalJson(
            ProposalCommands.DeserializeDraft(record.ProposalJson!)), "pending");
        repository.SetStatus(record.ProposalId, "applied", null);
    }

    private void CaptureBaseline(string path)
    {
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root).Succeeded);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static void AssertStoredAnalysisInCurrentBaseline(Scenario scenario, Guid analysisId)
    {
        using (var source = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            var sourceWordform = source.ServiceLocator.GetInstance<IWfiWordformRepository>()
                .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
            Assert.True(sourceWordform.AnalysesOC.Any(item => item.Guid == analysisId),
                $"Source analyses: {string.Join(",", sourceWordform.AnalysesOC.Select(item => item.Guid))}; " +
                $"expected {analysisId}.");
        }
        using var database = OpenDatabase(scenario.Path);
        var fullPath = Path.GetFullPath(scenario.Path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        using var cache = new FwDataProjectLoader().LoadPrivateCache(baseline.FwDataPath);
        var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
            .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
        Assert.True(wordform.AnalysesOC.Any(item => item.Guid == analysisId),
            $"Baseline analyses: {string.Join(",", wordform.AnalysesOC.Select(item => item.Guid))}; " +
            $"expected {analysisId}.");
        Assert.Equal(analysisId, CanonicalId.Parse(CanonicalId.FromGuid(analysisId).Value).ToGuid());
    }

    private static AssessedWord Word(string form, string outcome, IReadOnlyList<ParseAnalysis> readings,
        bool capped = false, bool timedOut = false)
    {
        var morphology = new ParseWordEvidence(ParseMorphEvidence.Schema, 0, form, 0, capped, timedOut,
            false, readings, []);
        var analyses = readings.Select((_, index) => new ParsedAnalysis(null, [], 0, "sha256:reading-" + index))
            .ToArray();
        return new AssessedWord(form, outcome, analyses) { Morphology = morphology };
    }

    private static ParseAnalysis Reading(string formId, string msaId) =>
        new([new ParseMorph(formId, msaId, null, null)]);

    private static CurrentBaselineTextWords CurrentBaseline(string path)
    {
        using var database = OpenDatabase(path);
        var fullPath = Path.GetFullPath(path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        return new BaselineRepository(database).GetCurrentTextWords(
            ProjectWorkspaceKey.Compute(project), []) ?? throw new InvalidOperationException("No current Baseline.");
    }

    private static MotifDatabase OpenDatabase(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        return MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
    }

    private static string ProductVersion => MotifProductVersion.CurrentText;

    private sealed record Scenario(string Path, string Word, string WordformId, string FormId, string MsaId,
        BaselineToken BaselineToken);
}
