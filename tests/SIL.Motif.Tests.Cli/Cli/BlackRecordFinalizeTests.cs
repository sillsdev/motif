using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Projection.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// A Proposal is not finalized without a Black record, a stated exemption is
/// checked against its operations, and every finalized Proposal is tracked by an issue in the project.
/// </summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class BlackRecordFinalizeTests : IDisposable
{
    private const string V = "1.0";
    private readonly string _root = MachineScope.UniqueScratch("motif-black-record-");
    private readonly string _project;
    private readonly string _senseTarget;

    public BlackRecordFinalizeTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);
        using var scratch = pristine.NewScratch();
        _project = scratch.ProjectId.Path;
        MotifIssueSchema.Create(scratch);
        new FwDataProjectLoader().SavePrivate(scratch);
        _senseTarget = CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // ClosingNote is FieldWorks Markdown, so a mark such as _ in an id comes with a backslash before it.
    private static string Unescaped(string markdown) => markdown.Replace("\\", "", StringComparison.Ordinal);

    private string Project => _project;

    // A Draft with a label, a Rationale and one gloss change; no Black record yet.
    private string GlossDraft(string name)
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(Project, V, name, "Gloss " + name), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddSetGloss(
            new AddSetGlossRequest(Project, V, name, _senseTarget, "en", "hello"), TestActors.Person).Succeeded);
        var shown = ProposalCommands.Show(new ShowProposalRequest(Project, V, name), TestActors.Person).Value!;
        Assert.True(ProposalTexts.SetRationale(new SetRationaleRequest(Project, V, shown.ProposalId, "Changes a gloss.")).Succeeded);
        return shown.ProposalId;
    }

    private CommandOutcome<BlackRecordResponse> Black(string draft, int? rung = null, string? section = null, string[]? tried = null,
        string? notApplicable = null, string? reason = null, string? corrects = null) =>
        ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(Project, V, draft, rung, section, tried, notApplicable, reason, corrects),
            TestActors.Person);

    private CommandOutcome<ProposalFinalizedResponse> Finalize(string draft) =>
        ProposalCommands.Finalize(new FinalizeRequest(Project, V, draft), TestActors.Person);

    // Adds an operation of any kind straight to the Draft, as an older composer or a hand edit could have left it.
    private void InjectOperation(string draftName, string kind)
    {
        using var database = ProjectMotifDatabase.Open(Project);
        var repository = new ProposalRepository(database);
        var draft = ProposalCommands.DeserializeDraft(repository.GetDraft(draftName).ProposalJson!);
        draft.Operations.Add(new SIL.Motif.Worker.Store.DraftOperation
        {
            OperationId = CanonicalId.Mint().Value, Kind = kind, Target = CanonicalId.Mint().Value,
        });
        repository.SaveDraft(draftName, ProposalCommands.SerializeDraft(draft));
    }

    private void SetStatus(string proposalId, string status)
    {
        using var database = ProjectMotifDatabase.Open(Project);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Proposals SET Status = $status WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$id", proposalId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private IssueView Item(string id)
    {
        var shown = IssueCommands.Show(new ShowIssueRequest(Project, V, id));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        return shown.Value!.Item;
    }

    private IReadOnlyList<IssueView> Issues(bool withoutFinalizeFiled = false) =>
        IssueCommands.List(new ListIssuesRequest(Project, V, WithoutFinalizeFiled: withoutFinalizeFiled)).Value!.Items;

    private void Plan(string proposalId, int rung)
    {
        Assert.True(IssueCommands.Add(new AddIssueRequest(Project, V, "Plan", Rung: rung), TestActors.Person).Succeeded);
        Assert.True(ProposalMetaCommands.LinkProposal(new LinkProposalRequest(Project, V, proposalId, Resolves: "BI-1"),
            TestActors.Person).Succeeded);
    }

    // A finalize that succeeds but cannot write the issue: the problem says why and how to repair it.
    private string FinalizeUntracked(string draft, string id)
    {
        var before = File.ReadAllBytes(Project);
        var finalized = Finalize(draft);
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.Null(finalized.Value!.TrackedBy);
        Assert.False(finalized.Value.ItemFiled);
        Assert.Contains($"proposal link {id} --project <fwdata> --resolves", finalized.Value.TrackingProblem, StringComparison.Ordinal);
        Assert.Contains("motif issue add --project <fwdata>", finalized.Value.TrackingProblem, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(Project));
        using var database = ProjectMotifDatabase.Open(Project);
        Assert.Equal(ManifestStatus.Proposed, new ProposalRepository(database).Get(CanonicalId.Parse(id)).Status);
        return finalized.Value.TrackingProblem!;
    }

    [Fact]
    public void FinalizeRefusesAProposalWithNoBlackRecordAndSaysWhatToAdd()
    {
        var id = GlossDraft("no-record");

        var refused = Finalize("no-record");

        Assert.False(refused.Succeeded);
        Assert.Equal("proposal.black-record-missing", refused.Refusal!.Code);
        Assert.Contains($"proposal black {id}", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--not-applicable", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(id, refused.Refusal.Facts!["proposalId"]);
    }

    [Fact]
    public void AMechanismRecordMustCiteASectionAndEveryLowerRungWithWhyItFailed()
    {
        GlossDraft("m");

        Assert.Equal("proposal.black-record-invalid", Black("m", rung: 7, section: "3.1").Refusal!.Code);
        Assert.Equal("proposal.black-record-invalid", Black("m", rung: 3, section: " ", tried: ["1:a", "2:b"]).Refusal!.Code);
        var skipped = Black("m", rung: 3, section: "3.1", tried: ["1:attaches to every verb"]);
        Assert.Equal("proposal.black-record-invalid", skipped.Refusal!.Code);
        Assert.Contains("missing: 2", skipped.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposal.black-record-invalid", Black("m", rung: 2, section: "3.1", tried: ["2:itself"]).Refusal!.Code);
        Assert.Equal("proposal.black-record-invalid", Black("m", rung: 2, section: "3.1", tried: ["1:"]).Refusal!.Code);
        Assert.Equal("proposal.black-record-invalid", Black("m", rung: 1, section: "3.1", notApplicable: "lexicon", reason: "x").Refusal!.Code);

        var ok = Black("m", rung: 3, section: "3.1", tried: ["2:no phonological context separates them", "1:attaches to every verb"]);

        Assert.True(ok.Succeeded);
        Assert.Equal([1, 2], ok.Value!.Record.Tried.Select(entry => entry.Rung));
    }

    [Fact]
    public void AnExemptionAnOperationBreaksIsRefusedWithACodeNamingTheOperation()
    {
        var id = GlossDraft("lex");
        Assert.True(Black("lex", notApplicable: "lexicon", reason: "Adds stems only").Succeeded);
        InjectOperation("lex", "grammar/phPhonData/createPhonRules");
        var rule = ProposalCommands.DeserializeDraft(new ProposalRepository(ProjectMotifDatabase.Open(Project)).GetDraft("lex").ProposalJson!)
            .Operations.Last();

        var refused = Finalize("lex");

        Assert.False(refused.Succeeded);
        Assert.Equal("proposal.black-exemption-violated", refused.Refusal!.Code);
        Assert.Equal(rule.OperationId, refused.Refusal.Facts!["operationId"]);
        Assert.Equal("grammar/phPhonData/createPhonRules", refused.Refusal.Facts["operationKind"]);
        Assert.Equal("lexicon", refused.Refusal.Facts["category"]);
        Assert.Contains($"proposal black {id} --rung", refused.Refusal.Message, StringComparison.Ordinal);

        // The Mechanism record clears the exemption refusal; the invented operation then fails on its own account.
        Assert.True(Black("lex", rung: 2, section: "6.1", tried: ["1:no category separates them"]).Succeeded);
        Assert.NotEqual("proposal.black-exemption-violated", Finalize("lex").Refusal?.Code);
    }

    [Fact]
    public void ACleanupMayOnlyRemoveOrMergeSoAGlossEditIsRefusedAtOnce()
    {
        GlossDraft("tidy");

        var refused = Black("tidy", notApplicable: "cleanup", reason: "Tidies glosses");

        Assert.False(refused.Succeeded);
        Assert.Equal("proposal.black-exemption-violated", refused.Refusal!.Code);
        Assert.Equal("lexical/lexSense/setGloss", refused.Refusal.Facts!["operationKind"]);

        // The same edit under a Mechanism record is fine, and a later cleanup record is refused again.
        Assert.True(Black("tidy", rung: 1, section: "2").Succeeded);
        Assert.Equal("proposal.black-exemption-violated", Black("tidy", notApplicable: "cleanup", reason: "x").Refusal!.Code);
    }

    [Fact]
    public void ABugFixMustNameAnAppliedProposalItCorrects()
    {
        var own = GlossDraft("fix");
        GlossDraft("earlier");

        Assert.Equal("proposal.black-record-invalid", Black("fix", notApplicable: "bug-fix", reason: "Wrong slot").Refusal!.Code);
        Assert.Equal("proposal.black-bug-fix-target", Black("fix", notApplicable: "bug-fix", reason: "Wrong slot", corrects: "BI-99").Refusal!.Code);
        Assert.Equal("proposal.black-bug-fix-target", Black("fix", notApplicable: "bug-fix", reason: "Wrong slot", corrects: "nothing-here").Refusal!.Code);
        Assert.Equal("proposal.black-bug-fix-target", Black("fix", notApplicable: "bug-fix", reason: "Wrong slot", corrects: own).Refusal!.Code);
        Assert.Equal("proposal.black-record-invalid", Black("fix", notApplicable: "lexicon", reason: "Stems", corrects: "BI-1").Refusal!.Code);
        Assert.False(Finalize("fix").Succeeded);

        var earlier = ProposalCommands.Show(new ShowProposalRequest(Project, V, "earlier"), TestActors.Person).Value!.ProposalId;
        Assert.Equal("proposal.black-bug-fix-target", Black("fix", notApplicable: "bug-fix", reason: "Wrong slot", corrects: "earlier").Refusal!.Code);
        SetStatus(earlier, ManifestStatus.Proposed);
        Assert.Equal("proposal.black-bug-fix-target", Black("fix", notApplicable: "bug-fix", reason: "Wrong slot", corrects: earlier).Refusal!.Code);
        SetStatus(earlier, ManifestStatus.Applied);
        var named = Black("fix", notApplicable: "bug-fix", reason: "Wrong slot", corrects: "earlier");

        Assert.True(named.Succeeded);
        Assert.Equal(earlier, named.Value!.Record.Corrects);
    }

    [Fact]
    public void AFinalizeThatPassesFilesAnIssueMarkedFiledByFinalizeCarryingTheRungs()
    {
        var id = GlossDraft("track");
        Assert.True(Black("track", rung: 3, section: "3.1", tried: ["1:attaches to every verb", "2:no sound conditions it"]).Succeeded);

        var finalized = Finalize("track");

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.True(finalized.Value!.ItemFiled);
        var item = Item(finalized.Value.TrackedBy!);
        Assert.Equal("Gloss track", item.Title);
        Assert.Equal(3, item.Rung);
        Assert.Equal([1, 2], item.RungTried);
        Assert.Equal(["Black 3.1"], item.Cites);
        Assert.Contains("rung 3", item.Intent, StringComparison.Ordinal);
        Assert.Contains(item.Links, link => link.Kind == "resolves" && link.Ref == id);
        Assert.Equal("finalize", item.FiledBy);
        Assert.Equal("cli", item.CreatedBy.Split(':')[0]);
        Assert.Equal("finalize", Assert.Single(Issues()).FiledBy);
        Assert.Empty(Issues(withoutFinalizeFiled: true));
    }

    [Fact]
    public void AnExemptionIsTrackedToo_WithNoRungOnItsIssue()
    {
        GlossDraft("gl");
        Assert.True(Black("gl", notApplicable: "glosses", reason: "Fixes one gloss").Succeeded);

        var finalized = Finalize("gl");

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var item = Item(finalized.Value!.TrackedBy!);
        Assert.Null(item.Rung);
        Assert.Empty(item.RungTried);
        Assert.Contains("not applicable (glosses): Fixes one gloss", item.Intent, StringComparison.Ordinal);
    }

    [Fact]
    public void AProposalThatResolvesAPlannedIssueFilesNothingAndWritesTheRecordOntoThatIssue()
    {
        var id = GlossDraft("planned");
        Plan(id, rung: 5);
        Assert.True(Black("planned", rung: 2, section: "3.1", tried: ["1:no category separates them"]).Succeeded);

        var finalized = Finalize("planned");

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.False(finalized.Value!.ItemFiled);
        Assert.Equal("BI-1", finalized.Value.TrackedBy);
        var item = Item("BI-1");
        Assert.Equal(2, item.Rung);
        Assert.Equal([1], item.RungTried);
        Assert.Single(Issues());
        Assert.Null(item.FiledBy);
    }

    [Fact]
    public void AmendingAProposalKeepsItsRecordAndFilesNoSecondIssue()
    {
        var id = GlossDraft("amend");
        Assert.True(Black("amend", rung: 1, section: "2").Succeeded);
        Assert.True(Finalize("amend").Succeeded);
        Assert.True(ProposalCommands.Reopen(new ReopenRequest(Project, V, "amend-again", id), TestActors.Person).Succeeded);

        var again = Finalize("amend-again");

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.False(again.Value!.ItemFiled);
        Assert.Single(Issues());
    }

    [Fact]
    public void ADraftMovedStraightToDeclinedOrWithdrawnReachesNoReviewerAndNeedsNoRecord()
    {
        GlossDraft("declined");

        var withdrawn = ProposalCommands.Finalize(new FinalizeRequest(Project, V, "declined", null,
            new FinalizeMove([ManifestStatus.Proposed], ManifestStatus.Withdrawn)), TestActors.Person);

        Assert.True(withdrawn.Succeeded, withdrawn.Refusal?.Message);
        Assert.Empty(Issues());
    }

    [Fact]
    public void ABugFixMayNotCreateGrammarButMayEditAndDeleteWhatExists()
    {
        GlossDraft("older");
        var older = ProposalCommands.Show(new ShowProposalRequest(Project, V, "older"), TestActors.Person).Value!.ProposalId;
        SetStatus(older, ManifestStatus.Applied);
        GlossDraft("fixes");
        InjectOperation("fixes", "grammar/phPhonData/createPhonRules");

        var refused = Black("fixes", notApplicable: "bug-fix", reason: "Fixes a rule", corrects: older);

        Assert.Equal("proposal.black-bug-fix-creates", refused.Refusal!.Code);
        GlossDraft("edits");
        InjectOperation("edits", "grammar/moInflAffixSlot/setName");
        InjectOperation("edits", "grammar/phRegularRule/deleteRightHandSides");
        Assert.True(Black("edits", notApplicable: "bug-fix", reason: "Renames and drops", corrects: older).Succeeded);
    }

    [Fact]
    public void AnExemptionLeavesTheRungSetOnAPlannedIssue()
    {
        var id = GlossDraft("keeps");
        Plan(id, rung: 5);
        Assert.True(Black("keeps", notApplicable: "glosses", reason: "One gloss").Succeeded);

        Assert.True(Finalize("keeps").Succeeded);

        Assert.Equal(5, Item("BI-1").Rung);
    }

    [Fact]
    public void AFinalizeOfAProjectHeldByAnApplyIsStillDoneAndSaysHowToTrackTheProposalAfterTheWait()
    {
        var id = GlossDraft("busy");
        Assert.True(Black("busy", rung: 1, section: "2").Succeeded);

        using var lease = ProjectApplyLease.TryAcquire(Project);
        Assert.NotNull(lease);
        var attempts = 0;
        using var hook = ProjectApplyLease.WaitAttemptHook.Set(() => attempts++);
        FinalizeUntracked("busy", id);

        Assert.True(attempts > 1, $"the write did not wait for the lease ({attempts} attempts)");
    }

    [Fact]
    public void AFinalizeWhileAnotherProgramHasTheProjectFileOpenIsStillDone()
    {
        var id = GlossDraft("open");
        Assert.True(Black("open", rung: 1, section: "2").Succeeded);

        var bytes = File.ReadAllBytes(Project);
        using (new FileStream(Project, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var finalized = Finalize("open");
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            Assert.Null(finalized.Value!.TrackedBy);
            Assert.Contains($"proposal link {id}", finalized.Value.TrackingProblem, StringComparison.Ordinal);
        }
        Assert.Equal(bytes, File.ReadAllBytes(Project));
    }

    [Fact]
    public void AFinalizeOfAProjectWithoutTheIssueFieldsIsStillDoneAndSaysWhy()
    {
        using (var cache = FwDataProjectLoader.AdoptPrivateProject(new FwDataProjectLoader().LoadCache(Project)))
        {
            var metadata = (SIL.LCModel.Infrastructure.IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            var flids = metadata.GetFieldIds().Where(flid => metadata.GetFieldName(flid).StartsWith("MotifIssue", StringComparison.Ordinal)).ToList();
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
                () => flids.ForEach(metadata.DeleteCustomField));
            new FwDataProjectLoader().Save(cache, Project);
        }
        var id = GlossDraft("plain");
        Assert.True(Black("plain", rung: 1, section: "2").Succeeded);

        var problem = FinalizeUntracked("plain", id);

        Assert.Contains("project initialize", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void RepairingByHandThenFinalizingTheProposalAgainMakesNoSecondIssue()
    {
        var id = GlossDraft("repair");
        Assert.True(Black("repair", rung: 1, section: "2").Succeeded);
        using (ProjectApplyLease.TryAcquire(Project))
            FinalizeUntracked("repair", id);

        Plan(id, rung: 1);
        Assert.True(ProposalCommands.Reopen(new ReopenRequest(Project, V, "repair-again", id), TestActors.Person).Succeeded);
        var again = Finalize("repair-again");

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.False(again.Value!.ItemFiled);
        Assert.Equal("BI-1", again.Value.TrackedBy);
        Assert.Single(Issues());
    }

    [Fact]
    public void AFinalizeWhosePlannedIssueAlreadySaysItAllDoesNotSaveTheProject()
    {
        var id = GlossDraft("same");
        Plan(id, rung: 1);
        Assert.True(Black("same", rung: 1, section: "2").Succeeded);
        var before = File.ReadAllBytes(Project);

        var finalized = Finalize("same");

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.Equal("BI-1", finalized.Value!.TrackedBy);
        Assert.Null(finalized.Value.TrackingProblem);
        Assert.Equal(before, File.ReadAllBytes(Project));
    }

    [Fact]
    public void TheFiledByMarkStaysThroughAnEditUntilItIsCleared()
    {
        GlossDraft("mark");
        Assert.True(Black("mark", rung: 1, section: "2").Succeeded);
        var filed = Finalize("mark").Value!.TrackedBy!;

        Assert.True(IssueCommands.Edit(new EditIssueRequest(Project, V, filed, Title: "A planned issue"), TestActors.Person).Succeeded);
        Assert.Equal("finalize", Item(filed).FiledBy);

        Assert.True(IssueCommands.Edit(new EditIssueRequest(Project, V, filed, ClearFiledBy: true), TestActors.Person).Succeeded);
        Assert.Null(Item(filed).FiledBy);
        Assert.Single(Issues(withoutFinalizeFiled: true));
    }

    [Fact]
    public void AnAgentsFinalizeFilesTheIssueAsAnAgent()
    {
        GlossDraft("agent");
        Assert.True(Black("agent", rung: 1, section: "2").Succeeded);

        var finalized = ProposalCommands.Finalize(new FinalizeRequest(Project, V, "agent"), TestActors.Agent);

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.StartsWith("cli-agent", Item(finalized.Value!.TrackedBy!).CreatedBy, StringComparison.Ordinal);
    }

    [Fact]
    public void AFinalizeRefusedOnAStaleRevisionFilesNoItemAndNoLink()
    {
        GlossDraft("stale");
        Assert.True(Black("stale", rung: 1, section: "2").Succeeded);

        var refused = ProposalCommands.Finalize(new FinalizeRequest(Project, V, "stale", "not-the-revision"), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Empty(Issues());
        Assert.True(Finalize("stale").Succeeded);
        Assert.Single(Issues());
    }

    [Fact]
    public void ACleanupAcceptsRepointingBetweenDuplicateEnvironmentsAndRefusesDifferentTexts()
    {
        var allomorph = CanonicalId.Mint().Value;
        var keep = CanonicalId.Mint().Value;
        var duplicate = CanonicalId.Mint().Value;
        var different = CanonicalId.Mint().Value;
        var cleanup = new BlackRecordView(BlackRecords.NotApplicable, null, null, [], BlackRecords.Cleanup, "Merge dup envs", null);
        var texts = new Dictionary<string, string?>
        {
            [keep] = "/ [Vw] _",
            [duplicate] = "/ [Vw] _",
            [different] = "/ [Cn] _",
        };
        static DraftOperation EnvOp(string kind, string target, string member) => new()
        {
            OperationId = CanonicalId.Mint().Value,
            Kind = kind,
            Target = target,
            After = new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["member"] = System.Text.Json.JsonSerializer.SerializeToElement(member),
            },
        };

        var mergeDraft = new DraftDocument
        {
            Operations =
            [
                EnvOp("grammar/moAffixAllomorph/removeRefPhoneEnv", allomorph, duplicate),
                EnvOp("grammar/moAffixAllomorph/addRefPhoneEnv", allomorph, keep),
                new DraftOperation { OperationId = CanonicalId.Mint().Value, Kind = "grammar/phPhonData/deleteEnvironments", Target = duplicate },
            ],
        };
        Assert.Null(BlackRecords.FirstViolation(cleanup, mergeDraft, environments: id => texts.GetValueOrDefault(id)));

        var differentDraft = new DraftDocument
        {
            Operations =
            [
                EnvOp("grammar/moAffixAllomorph/removeRefPhoneEnv", allomorph, duplicate),
                EnvOp("grammar/moAffixAllomorph/addRefPhoneEnv", allomorph, different),
            ],
        };
        var violation = BlackRecords.FirstViolation(cleanup, differentDraft, environments: id => texts.GetValueOrDefault(id));
        Assert.NotNull(violation);
        Assert.Equal("grammar/moAffixAllomorph/addRefPhoneEnv", violation!.Kind);

        var otherTargetDraft = new DraftDocument
        {
            Operations =
            [
                EnvOp("grammar/moAffixAllomorph/removeRefPhoneEnv", CanonicalId.Mint().Value, duplicate),
                EnvOp("grammar/moAffixAllomorph/addRefPhoneEnv", allomorph, keep),
            ],
        };
        Assert.NotNull(BlackRecords.FirstViolation(cleanup, otherTargetDraft, environments: id => texts.GetValueOrDefault(id)));

        // Without environment text lookup, addRefPhoneEnv is still refused as before.
        Assert.NotNull(BlackRecords.FirstViolation(cleanup, mergeDraft));

        // Optional prefixes on targets and environment ids compare by canonical GUID.
        var allomorphGuid = CanonicalId.Mint().ToGuid();
        var keepGuid = CanonicalId.Mint().ToGuid();
        var dupGuid = CanonicalId.Mint().ToGuid();
        var prefixedTargetDraft = new DraftDocument
        {
            Operations =
            [
                EnvOp("grammar/moAffixAllomorph/removeRefPhoneEnv", "allomorph:" + allomorphGuid.ToString("D"), "env:" + dupGuid.ToString("D")),
                EnvOp("grammar/moAffixAllomorph/addRefPhoneEnv", allomorphGuid.ToString("D"), keepGuid.ToString("D")),
            ],
        };
        var guidTexts = new Dictionary<string, string?>
        {
            ["env:" + dupGuid.ToString("D")] = "/ [Vw] _",
            [keepGuid.ToString("D")] = "/ [Vw] _",
            [dupGuid.ToString("D")] = "/ [Vw] _",
        };
        Assert.Null(BlackRecords.FirstViolation(cleanup, prefixedTargetDraft, environments: id => guidTexts.GetValueOrDefault(id)));

        var sameEnvDifferentPrefixDraft = new DraftDocument
        {
            Operations =
            [
                EnvOp("grammar/moAffixAllomorph/removeRefPhoneEnv", allomorphGuid.ToString("D"), "env:" + dupGuid.ToString("D")),
                EnvOp("grammar/moAffixAllomorph/addRefPhoneEnv", allomorphGuid.ToString("D"), dupGuid.ToString("D")),
            ],
        };
        Assert.NotNull(BlackRecords.FirstViolation(cleanup, sameEnvDifferentPrefixDraft, environments: id => guidTexts.GetValueOrDefault(id)));

        // Whitespace-only environment text does not qualify as identical repoint.
        var blankTexts = new Dictionary<string, string?> { [keep] = "   ", [duplicate] = "   " };
        Assert.NotNull(BlackRecords.FirstViolation(cleanup, mergeDraft, environments: id => blankTexts.GetValueOrDefault(id)));
    }

    [Fact]
    public void ALexiconExemptionAcceptsStemFormsAndRefusesAffixOrUnknownFormsAndMorphTypes()
    {
        var stemForm = CanonicalId.Mint().Value;
        var affixForm = CanonicalId.Mint().Value;
        var unknownForm = CanonicalId.Mint().Value;
        var stemType = CanonicalId.Mint().Value;
        var affixType = CanonicalId.Mint().Value;
        var lexicon = new BlackRecordView(BlackRecords.NotApplicable, null, null, [], BlackRecords.Lexicon, "Stems only", null);
        BlackRecords.StemLookup stems = id =>
            id == stemForm ? true : id == affixForm ? false : null;
        BlackRecords.StemLookup morphTypes = id =>
            id == stemType ? true : id == affixType ? false : null;

        static DraftOperation Op(string kind, string target, string? key = null, string? value = null, string? entityId = null) => new()
        {
            OperationId = CanonicalId.Mint().Value,
            Kind = kind,
            Target = target,
            EntityId = entityId,
            After = key is null || value is null
                ? new Dictionary<string, System.Text.Json.JsonElement>()
                : new Dictionary<string, System.Text.Json.JsonElement>
                {
                    [key] = System.Text.Json.JsonSerializer.SerializeToElement(value),
                },
        };

        Assert.Null(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/setForm", stemForm)] }, stems: stems, morphTypes: morphTypes));
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/setForm", affixForm)] }, stems: stems, morphTypes: morphTypes));
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/setForm", unknownForm)] }, stems: stems, morphTypes: morphTypes));
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/setForm", stemType)] }, stems: stems, morphTypes: morphTypes));
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/setForm", stemForm)] }));

        Assert.Null(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/editMorphType", stemForm, "morphType", stemType)] }, stems: stems, morphTypes: morphTypes));
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/editMorphType", stemForm, "morphType", affixType)] }, stems: stems, morphTypes: morphTypes));
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/editMorphType", affixForm, "morphType", stemType)] }, stems: stems, morphTypes: morphTypes));
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/editMorphType", stemForm)] }, stems: stems, morphTypes: morphTypes));

        Assert.Null(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/setMorphType", stemForm, "ref", stemType)] }, stems: stems, morphTypes: morphTypes));
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument { Operations = [Op("grammar/moForm/setMorphType", stemForm, "ref", affixType)] }, stems: stems, morphTypes: morphTypes));

        var entry = CanonicalId.Mint().Value;
        var createdGuid = CanonicalId.Mint().ToGuid();
        var createdStemBare = createdGuid.ToString("D");
        var createdStemPrefixed = "form:" + createdGuid.ToString("D");
        Assert.Null(BlackRecords.FirstViolation(lexicon, new DraftDocument
        {
            Operations =
            [
                Op(BlackRecords.CreateEntryKind, CanonicalId.Mint().Value, entityId: entry),
                Op("lexical/lexEntry/createLexemeForm", entry, "morphType", stemType, entityId: createdStemBare),
                Op("grammar/moForm/setForm", createdStemPrefixed),
            ],
        }, stems: stems, morphTypes: morphTypes));
        var createdAffix = CanonicalId.Mint().Value;
        Assert.NotNull(BlackRecords.FirstViolation(lexicon, new DraftDocument
        {
            Operations =
            [
                Op(BlackRecords.CreateEntryKind, CanonicalId.Mint().Value, entityId: entry),
                Op("lexical/lexEntry/createLexemeForm", entry, "morphType", affixType, entityId: createdAffix),
                Op("grammar/moForm/setForm", createdAffix),
            ],
        }, stems: stems, morphTypes: morphTypes));
    }

    // A link as the backlog of an earlier build stored it: the item's number as text.
    private void StoreLink(string proposalId, string kind, string reference)
    {
        using var database = ProjectMotifDatabase.Open(Project);
        new BacklogRepository(database).AddLink(proposalId, kind, reference, null, "cli:someone");
    }

    private IReadOnlyList<string> StoredRefs(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(Project);
        return new BacklogRepository(database).LinksOf(proposalId).Select(link => link.Ref).ToList();
    }

    private IssueResponse AddIssue(string title, int? number = null)
    {
        var added = IssueCommands.Add(new AddIssueRequest(Project, V, title, Number: number), TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        return added.Value!;
    }

    private IReadOnlyList<IssueLinkItem> ProposalLinks(string proposalId) =>
        ProposalCommands.Show(new ShowProposalRequest(Project, V, proposalId), TestActors.Person).Value!.Links ?? [];

    private string ReadyDraft(string name)
    {
        var id = GlossDraft(name);
        Assert.True(Black(name, rung: 3, section: "3.1", tried: ["1:a", "2:b"]).Succeeded);
        return id;
    }

    [Fact]
    public void AnOldBacklogNumberNeverMatchesAnIssueInTheProject()
    {
        var id = ReadyDraft("old");
        AddIssue("An unrelated plan");
        StoreLink(id, "resolves", "BI-1");

        var finalized = Finalize("old");

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.False(finalized.Value!.ItemFiled);
        Assert.Null(finalized.Value.TrackedBy);
        // BI-1 is held, so adding it under that number would be refused.
        Assert.DoesNotContain("--number", finalized.Value.TrackingProblem, StringComparison.Ordinal);
        Assert.Contains("issue link <BI-n>", finalized.Value.TrackingProblem, StringComparison.Ordinal);
        var item = Item("BI-1");
        Assert.Null(item.Rung);
        Assert.Empty(item.Proposals ?? []);
        var link = Assert.Single(ProposalLinks(id));
        Assert.Equal("BI-1", link.Ref);
        Assert.True(link.NotInProject);
        Assert.Single(Issues());
    }

    [Fact]
    public void AProposalLinkToAnIssueIsStoredByItsRecordAndShownByNumber()
    {
        var id = GlossDraft("guid");
        var issue = AddIssue("Plan").Item;

        foreach (var request in new[]
                 {
                     new LinkProposalRequest(Project, V, id, Resolves: "BI-1"), new LinkProposalRequest(Project, V, id, BlockedBy: "bi-1"),
                     new LinkProposalRequest(Project, V, id, FoundDuring: "BI-1"), new LinkProposalRequest(Project, V, id, FollowUpOf: "BI-1"),
                 })
            Assert.True(ProposalMetaCommands.LinkProposal(request, TestActors.Person).Succeeded);

        Assert.All(StoredRefs(id), reference => Assert.Equal(issue.RecordId, reference));
        Assert.All(ProposalLinks(id), link => Assert.Equal(("BI-1", false), (link.Ref, link.NotInProject)));
        Assert.True(ProposalMetaCommands.UnlinkProposal(new UnlinkProposalRequest(Project, V, id, Resolves: "BI-1"),
            TestActors.Person).Succeeded);
        Assert.DoesNotContain(ProposalLinks(id), link => link.Kind == "resolves");
    }

    [Fact]
    public void AnOldBacklogNumberNoIssueHoldsCanBeAddedAgain()
    {
        var id = ReadyDraft("free");
        StoreLink(id, "resolves", "BI-9");

        var finalized = Finalize("free");

        Assert.Contains("--number 9", finalized.Value!.TrackingProblem, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentsFinalizeRecordsTheRungOnItsOwnIssue()
    {
        var id = ReadyDraft("ours");
        Assert.True(IssueCommands.Add(new AddIssueRequest(Project, V, "The agent's plan", Interpretation: "why"),
            TestActors.Agent).Succeeded);
        Assert.True(ProposalMetaCommands.LinkProposal(new LinkProposalRequest(Project, V, id, Resolves: "BI-1"),
            TestActors.Person).Succeeded);

        var finalized = ProposalCommands.Finalize(new FinalizeRequest(Project, V, "ours"), TestActors.Agent);

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.Null(finalized.Value!.TrackingProblem);
        Assert.Equal(3, Item("BI-1").Rung);
    }

    [Fact]
    public void AnAgentsFinalizeLeavesAnotherPersonsIssueAlone()
    {
        var id = ReadyDraft("theirs");
        AddIssue("A person's plan");
        Assert.True(ProposalMetaCommands.LinkProposal(new LinkProposalRequest(Project, V, id, Resolves: "BI-1"),
            TestActors.Person).Succeeded);

        var finalized = ProposalCommands.Finalize(new FinalizeRequest(Project, V, "theirs"), TestActors.Agent);

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.Contains("BI-1: filed by someone else", finalized.Value!.TrackingProblem, StringComparison.Ordinal);
        Assert.Null(Item("BI-1").Rung);
        Assert.Single(Issues());
    }

    [Fact]
    public void ABusyStoreAfterFinalizeIsATrackingProblemAndNotARefusal()
    {
        ReadyDraft("busy");
        using var busy = IssueCommands.BeforeLinkRead.Set(() => throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5));

        var finalized = Finalize("busy");

        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.Contains("database is locked", finalized.Value!.TrackingProblem, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIssueAddedUnderItsOldNumberTakesOverTheLinksThatNameIt()
    {
        var id = ReadyDraft("kept");
        StoreLink(id, "resolves", "BI-7");
        StoreLink(id, "found-during", "BI-8");

        var added = AddIssue("Kept plan", number: 7);

        Assert.Equal("BI-7", added.Item.Id);
        Assert.Contains("1 Proposal", added.Note, StringComparison.Ordinal);
        Assert.Equal(id, Assert.Single(Item("BI-7").Proposals!).Id);
        Assert.Contains(added.Item.RecordId, StoredRefs(id));
        Assert.Contains("BI-8", StoredRefs(id));
        Assert.Equal("BI-7", Finalize("kept").Value!.TrackedBy);
        Assert.Equal(3, Item("BI-7").Rung);
    }

    [Fact]
    public void AnIssueAddedWithoutANumberTakesOverNothing()
    {
        var id = GlossDraft("none");
        StoreLink(id, "resolves", "BI-1");

        AddIssue("A new plan");

        Assert.Equal(["BI-1"], StoredRefs(id));
        Assert.Empty(Item("BI-1").Proposals ?? []);
    }

    [Fact]
    public void ATakeoverThatFailsIsFinishedByRepeatingTheAdd()
    {
        var id = GlossDraft("half");
        StoreLink(id, "resolves", "BI-7");

        IssueResponse first;
        using (IssueCommands.BeforeLinkTakeover.Set(() => throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5)))
            first = AddIssue("Kept plan", number: 7);
        Assert.Contains("issue add --number 7", first.Note, StringComparison.Ordinal);
        Assert.Equal(["BI-7"], StoredRefs(id));

        var again = AddIssue("Kept plan", number: 7);

        Assert.Contains("1 Proposal", again.Note, StringComparison.Ordinal);
        Assert.Equal([first.Item.RecordId], StoredRefs(id));
        Assert.Single(Issues());
        Assert.Equal("issue.number-taken",
            IssueCommands.Add(new AddIssueRequest(Project, V, "Kept plan", Number: 7), TestActors.Person).Refusal!.Code);
    }

    [Fact]
    public void CatalogSourceIdEditsAreAllowedUnderGlossesAndGuideButNotLexicon()
    {
        GlossDraft("cat-src");
        InjectOperation("cat-src", "grammar/catalogSourceId/set");
        InjectOperation("cat-src", "grammar/catalogSourceId/clear");

        Assert.True(Black("cat-src", notApplicable: "glosses", reason: "Sets PanGloss catalog source metadata").Succeeded);
        Assert.True(Black("cat-src", notApplicable: "guide", reason: "Sets catalog source metadata").Succeeded);
        var refused = Black("cat-src", notApplicable: "lexicon", reason: "Not a lexicon edit");
        Assert.False(refused.Succeeded);
        Assert.Equal("proposal.black-exemption-violated", refused.Refusal!.Code);
        Assert.Equal("grammar/catalogSourceId/set", refused.Refusal.Facts!["operationKind"]);
    }

    [Fact]
    public void InflectionClassDisplayLabelsAreAllowedUnderCleanupAndGuideButNotLexicon()
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(Project, V, "infl-label", "Rename class"),
            TestActors.Person).Succeeded);
        InjectOperation("infl-label", "grammar/moInflClass/setName");
        InjectOperation("infl-label", "grammar/moInflClass/clearName");
        InjectOperation("infl-label", "grammar/moInflClass/setAbbreviation");
        InjectOperation("infl-label", "grammar/moInflClass/clearAbbreviation");

        Assert.True(Black("infl-label", notApplicable: "cleanup", reason: "Renames inflection class labels").Succeeded);
        Assert.True(Black("infl-label", notApplicable: "guide", reason: "Updates inflection class labels").Succeeded);
        var refused = Black("infl-label", notApplicable: "lexicon", reason: "Not a lexicon edit");
        Assert.False(refused.Succeeded);
        Assert.Equal("proposal.black-exemption-violated", refused.Refusal!.Code);
        Assert.Equal("grammar/moInflClass/setName", refused.Refusal.Facts!["operationKind"]);
    }

    [Fact]
    public void GrammarRenameAndLabelOperationsAreAllowedUnderCleanupAndGuideButNotLexicon()
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(Project, V, "grammar-labels", "Rename grammar items"),
            TestActors.Person).Succeeded);
        InjectOperation("grammar-labels", "grammar/moInflAffixSlot/setName");
        InjectOperation("grammar-labels", "grammar/moInflAffixSlot/clearName");
        InjectOperation("grammar-labels", "grammar/phSegmentRule/setName");
        InjectOperation("grammar-labels", "grammar/phSegmentRule/clearName");
        InjectOperation("grammar-labels", "grammar/moInflAffixTemplate/setName");
        InjectOperation("grammar-labels", "grammar/moInflAffixTemplate/clearName");
        InjectOperation("grammar-labels", "grammar/moStemName/setName");
        InjectOperation("grammar-labels", "grammar/moStemName/clearName");
        InjectOperation("grammar-labels", "grammar/moStemName/setAbbreviation");
        InjectOperation("grammar-labels", "grammar/moStemName/clearAbbreviation");
        InjectOperation("grammar-labels", "grammar/phEnvironment/setName");
        InjectOperation("grammar-labels", "grammar/phEnvironment/clearName");
        InjectOperation("grammar-labels", "grammar/phNaturalClass/setName");
        InjectOperation("grammar-labels", "grammar/phNaturalClass/clearName");
        InjectOperation("grammar-labels", "grammar/fsFeatDefn/setName");
        InjectOperation("grammar-labels", "grammar/fsFeatDefn/clearName");
        InjectOperation("grammar-labels", "grammar/fsSymFeatVal/setName");
        InjectOperation("grammar-labels", "grammar/fsSymFeatVal/clearName");

        Assert.True(Black("grammar-labels", notApplicable: "cleanup", reason: "Renames grammar labels").Succeeded);
        Assert.True(Black("grammar-labels", notApplicable: "guide", reason: "Updates grammar labels").Succeeded);
        var refused = Black("grammar-labels", notApplicable: "lexicon", reason: "Not a lexicon edit");
        Assert.False(refused.Succeeded);
        Assert.Equal("proposal.black-exemption-violated", refused.Refusal!.Code);
        Assert.Equal("grammar/moInflAffixSlot/setName", refused.Refusal.Facts!["operationKind"]);
    }

    [Fact]
    public void NaturalClassAbbreviationIsNotExemptFromBlackCheckBecauseEnvironmentsReferenceIt()
    {
        Assert.True(ProposalCommands.New(new NewDraftRequest(Project, V, "nc-abbr", "Rename natural class abbr"),
            TestActors.Person).Succeeded);
        InjectOperation("nc-abbr", "grammar/phNaturalClass/setAbbreviation");

        var cleanup = Black("nc-abbr", notApplicable: "cleanup", reason: "Renames natural class abbreviation");
        Assert.False(cleanup.Succeeded);
        Assert.Equal("proposal.black-exemption-violated", cleanup.Refusal!.Code);
        Assert.Equal("grammar/phNaturalClass/setAbbreviation", cleanup.Refusal.Facts!["operationKind"]);
    }

    [Fact]
    public void WithdrawingRejectingOrSupersedingClosesTheAutoFiledTrackerIssue()
    {
        var withdrawnId = GlossDraft("wd");
        Assert.True(Black("wd", rung: 1, section: "2").Succeeded);
        var withdrawnIssue = Finalize("wd").Value!.TrackedBy!;
        var withdrew = ProposalCommands.Withdraw(new RejectRequest(Project, V, withdrawnId), TestActors.Person);
        Assert.True(withdrew.Succeeded, withdrew.Refusal?.Message);
        var withdrawnItem = Item(withdrawnIssue);
        Assert.Equal("closed", withdrawnItem.Status);
        Assert.Equal("dropped", withdrawnItem.Outcome);
        Assert.Contains(withdrawnId, Unescaped(withdrawnItem.ClosingNote ?? ""), StringComparison.Ordinal);
        Assert.Contains("withdrawn", withdrawnItem.ClosingNote ?? "", StringComparison.Ordinal);

        var rejectedId = GlossDraft("rj");
        Assert.True(Black("rj", rung: 1, section: "2").Succeeded);
        var rejectedIssue = Finalize("rj").Value!.TrackedBy!;
        var rejected = ProposalCommands.Reject(new RejectRequest(Project, V, rejectedId), TestActors.Person);
        Assert.True(rejected.Succeeded, rejected.Refusal?.Message);
        var rejectedItem = Item(rejectedIssue);
        Assert.Equal("closed", rejectedItem.Status);
        Assert.Equal("dropped", rejectedItem.Outcome);
        Assert.Contains("rejected", rejectedItem.ClosingNote ?? "", StringComparison.Ordinal);

        var oldId = GlossDraft("old-sup");
        Assert.True(Black("old-sup", rung: 1, section: "2").Succeeded);
        var oldIssue = Finalize("old-sup").Value!.TrackedBy!;
        var replacementId = GlossDraft("new-sup");
        Assert.True(Black("new-sup", rung: 1, section: "2").Succeeded);
        Assert.True(Finalize("new-sup").Succeeded);
        var superseded = ProposalCommands.Supersede(new SupersedeRequest(Project, V, oldId, replacementId), TestActors.Person);
        Assert.True(superseded.Succeeded, superseded.Refusal?.Message);
        var oldItem = Item(oldIssue);
        Assert.Equal("closed", oldItem.Status);
        Assert.Equal("dropped", oldItem.Outcome);
        Assert.Contains(replacementId, Unescaped(oldItem.ClosingNote ?? ""), StringComparison.Ordinal);
    }

    [Fact]
    public void DiscardingADraftClosesAnAutoFiledTrackerIssueOnlyWhenNotReopened()
    {
        // Never-finalized draft with an auto-filed tracker issue linked solely to it.
        var draftId = GlossDraft("discard-me");
        var loader = new FwDataProjectLoader { KeepWritingSystemsInProject = true };
        string filedId;
        using (var cache = loader.LoadCache(Project))
        {
            filedId = MotifIssueWriter.Run(cache, "Seed finalize tracker", editor =>
                editor.Add(new MotifIssueNew("Tracked draft", "Seeded", null, null, "cli", null,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["filed-by"] = "finalize",
                        ["links"] = IssueLinkKinds.ResolvedBy + "=" + draftId,
                    }, PlainIntent: true))).DisplayId;
            loader.SavePrivate(cache);
        }

        var discarded = ProposalCommands.DiscardDraft(new DiscardDraftRequest(Project, V, "discard-me", null), TestActors.Person);
        Assert.True(discarded.Succeeded, discarded.Refusal?.Message);
        Assert.False(discarded.Value!.WasReopened);
        var closedItem = Item(filedId);
        Assert.Equal("closed", closedItem.Status);
        Assert.Equal("dropped", closedItem.Outcome);
        Assert.Contains("discard-me", Unescaped(closedItem.ClosingNote ?? ""), StringComparison.Ordinal);
        Assert.Contains(draftId, Unescaped(closedItem.ClosingNote ?? ""), StringComparison.Ordinal);

        // Reopened draft discarded reverts to the finalized Proposal, so its tracker issue must stay open.
        var keptId = GlossDraft("keep-on-reopen-discard");
        Assert.True(Black("keep-on-reopen-discard", rung: 1, section: "2").Succeeded);
        var keptIssue = Finalize("keep-on-reopen-discard").Value!.TrackedBy!;
        Assert.True(ProposalCommands.Reopen(new ReopenRequest(Project, V, "reopened-draft", keptId), TestActors.Person).Succeeded);

        var reverted = ProposalCommands.DiscardDraft(new DiscardDraftRequest(Project, V, "reopened-draft", null), TestActors.Person);
        Assert.True(reverted.Succeeded, reverted.Refusal?.Message);
        Assert.True(reverted.Value!.WasReopened);
        Assert.Equal("open", Item(keptIssue).Status);
    }

    [Fact]
    public void ManualClearedAndSharedIssuesStayOpenWhenTheirProposalIsWithdrawn()
    {
        var manualProp = GlossDraft("manual-prop");
        Plan(manualProp, rung: 2);
        Assert.True(Black("manual-prop", rung: 1, section: "2").Succeeded);
        Assert.True(Finalize("manual-prop").Succeeded);
        Assert.True(ProposalCommands.Withdraw(new RejectRequest(Project, V, manualProp), TestActors.Person).Succeeded);
        Assert.Equal("open", Item("BI-1").Status);

        var clearedProp = GlossDraft("cleared-prop");
        Assert.True(Black("cleared-prop", rung: 1, section: "2").Succeeded);
        var clearedIssue = Finalize("cleared-prop").Value!.TrackedBy!;
        Assert.True(IssueCommands.Edit(new EditIssueRequest(Project, V, clearedIssue, ClearFiledBy: true), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.Withdraw(new RejectRequest(Project, V, clearedProp), TestActors.Person).Succeeded);
        Assert.Equal("open", Item(clearedIssue).Status);

        var sharedProp = GlossDraft("shared-prop");
        Assert.True(Black("shared-prop", rung: 1, section: "2").Succeeded);
        var sharedIssue = Finalize("shared-prop").Value!.TrackedBy!;
        var secondProp = GlossDraft("second-prop");
        Assert.True(IssueCommands.Link(new LinkIssueRequest(Project, V, sharedIssue, ResolvedBy: secondProp), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.Withdraw(new RejectRequest(Project, V, sharedProp), TestActors.Person).Succeeded);
        Assert.Equal("open", Item(sharedIssue).Status);
    }
}
