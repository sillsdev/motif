using SIL.Motif.Host;
using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Pins <see cref="ProposalCommands"/>'s fail-closed refusals across every verb: name collisions, missing
/// drafts and Proposals, malformed ids, store-consistency guards, and the "another program has this
/// project open" and "no bound DryRun" hard stops on the apply path. Each refusal test asserts the stable
/// code, the closed reason, the specific message a reader must act on, its branchable facts, and that the
/// store or draft was left byte-for-byte unchanged, not merely that the outcome was a refusal.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class CommandsRefusalsTests : IDisposable
{
    private const string ProductVersion = "1.0";

    private readonly string _fwDataPath;
    private readonly string _workerRoot = MachineScope.UniqueScratch("motif-command-refusals-worker-");
    private readonly string _target;

    public CommandsRefusalsTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_workerRoot);
        var seed = pristine.Seed;
        using var scratch = pristine.NewScratch();
        _fwDataPath = scratch.ProjectId.Path;
        _target = CanonicalId.FromGuid(seed.FirstSenseId).Value;
    }

    public void Dispose()
    {
        try { Directory.Delete(_workerRoot, recursive: true); }
        catch { }
    }

    // --- New ---

    [Fact]
    public void New_DraftNameAlreadyExists_RefusesAndLeavesTheOriginalDraftUntouched()
    {
        Assert.True(New("dup", "original label").Succeeded);
        var before = ReadDraftJson("dup");

        var result = New("dup", "second label");

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.name-collision", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("already exists", refusal.Message);
        // Discarding the existing "dup" draft would not free the name for this call either.
        Assert.Contains("Finalize it, or use another name", refusal.Message);
        Assert.DoesNotContain("delete it", refusal.Message, StringComparison.Ordinal);
        Assert.Equal("dup", refusal.Facts["draftName"]);
        Assert.Equal(before, ReadDraftJson("dup"));
    }

    // --- AddSetGloss ---

    [Fact]
    public void AddSetGloss_EmptyWritingSystem_RefusesAndAddsNoOperation()
    {
        New("d", null);
        var before = ReadDraftJson("d");

        var result = AddSetGloss("d", _target, "", "some text");

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("operation.invalid-writing-system", refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
        Assert.Contains("--ws must not be empty.", refusal.Message);
        Assert.Equal(before, ReadDraftJson("d"));
    }

    [Fact]
    public void AddSetGloss_InvalidDependsOnIdFormat_RefusesAndAddsNoOperation()
    {
        New("d", null);
        var before = ReadDraftJson("d");

        var result = AddSetGloss("d", _target, "en", "text", dependsOn: new[] { "not-a-canonical-id" });

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("operation.invalid-dependency", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("--depends-on 'not-a-canonical-id' is not a valid canonical operation id", refusal.Message);
        Assert.Equal(before, ReadDraftJson("d"));
    }

    [Fact]
    public void AddSetGloss_GuidTarget_StoresTheCanonicalIdOfTheSameObject()
    {
        New("g", null);
        var guid = CanonicalId.Parse(_target).ToGuid().ToString("D");

        var result = AddSetGloss("g", guid, "en", "text");

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Contains(_target, ReadDraftJson("g"), StringComparison.Ordinal);
        Assert.DoesNotContain(guid, ReadDraftJson("g"), StringComparison.Ordinal);
    }

    // --- AddDeleteLexemeForm ---

    [Fact]
    public void AddDeleteLexemeForm_DraftNotFound_Refuses()
    {
        var result = AddDeleteLexemeForm("no-such-draft", _target);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.not-found", refusal.Code);
        Assert.Equal(FailureReason.NotFound, refusal.Reason);
        Assert.Contains("not found in store", refusal.Message);
        Assert.Contains("Run 'new --draft no-such-draft' first.", refusal.Message);
        Assert.Equal("no-such-draft", refusal.Facts["draftName"]);
    }

    [Fact]
    public void AddDeleteLexemeForm_InvalidTargetId_RefusesAndAddsNoOperation()
    {
        New("d", null);
        var before = ReadDraftJson("d");

        var result = AddDeleteLexemeForm("d", "not-a-canonical-id");

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("operation.invalid-target", refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
        Assert.Contains("--target 'not-a-canonical-id' is not a valid canonical id", refusal.Message);
        Assert.Equal("not-a-canonical-id", refusal.Facts["target"]);
        Assert.Equal(before, ReadDraftJson("d"));
    }

    // --- Label / Rationale ---

    [Fact]
    public void Label_SetsTheFieldOnTheDraftAndPersistsIt()
    {
        New("d", null);

        var result = ProposalCommands.Label(new LabelRequest(_fwDataPath, ProductVersion, "d", "a linguist-facing label"));

        Assert.True(result.Succeeded);
        Assert.Equal("label", result.Value!.Field);
        Assert.Equal("d", result.Value.DraftName);
        Assert.Equal("a linguist-facing label", ReadDraft("d").Label);
    }

    [Fact]
    public void Rationale_IsWrittenOnTheProposalOfADraftAndPersists()
    {
        New("d", null);

        var result = DraftRationale.Write(_fwDataPath, ProductVersion, "d", "a reviewer-facing rationale");

        Assert.True(result.Succeeded);
        Assert.Equal("rationale", result.Value!.Field);
        var shown = ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, ProductVersion, "d"), TestActors.Person);
        Assert.Equal("a reviewer-facing rationale", shown.Value!.Rationale!.Markdown);
    }

    [Fact]
    public void CommentVerbsAddEditAndDeleteAndShowTheAttributionInProposalShow()
    {
        New("d", null);
        var proposalId = ReadDraft("d").ProposalId;
        var project = $"--project \"{_fwDataPath}\"";

        var added = RunCli($"proposal comment add {proposalId} {project} --text \"Checked it.\" --author \"Claude (Opus 5.5)\" --person John");
        Assert.Equal(0, added.ExitCode);
        Assert.Contains("added", added.Output, StringComparison.Ordinal);
        var shown = RunCli($"show {proposalId} {project}");
        Assert.Contains("Claude (Opus 5.5) for John", shown.Output, StringComparison.Ordinal);

        var edited = RunCli($"proposal comment edit {proposalId} 1 {project} --text \"Checked twice.\"");
        Assert.Equal(0, edited.ExitCode);
        Assert.Contains("Checked twice.", RunCli($"show {proposalId} {project}").Output, StringComparison.Ordinal);

        Assert.NotEqual(0, RunCli($"proposal comment add {proposalId} {project}").ExitCode);
        Assert.NotEqual(0, RunCli($"proposal comment delete {proposalId} {project}").ExitCode);
        Assert.Equal(0, RunCli($"proposal comment delete {proposalId} 1 {project}").ExitCode);
        Assert.DoesNotContain("Checked twice.", RunCli($"show {proposalId} {project}").Output, StringComparison.Ordinal);
        Assert.NotEqual(0, RunCli($"proposal note {proposalId} {project} --text x").ExitCode); // the note verb is gone
    }

    [Fact]
    public void AuthorAndPersonFlagsAreRefusedWhereTheyWouldBeIgnored()
    {
        New("d", null);
        var proposalId = ReadDraft("d").ProposalId;
        var project = $"--project \"{_fwDataPath}\"";
        Assert.Equal(0, RunCli($"proposal comment add {proposalId} {project} --text \"One.\"").ExitCode);

        var person = RunCli($"proposal rationale {proposalId} {project} --text x --person John");
        var edit = RunCli($"proposal comment edit {proposalId} 1 {project} --text y --author Bot --json");
        var delete = RunCli($"proposal comment delete {proposalId} 1 {project} --person John --json");

        Assert.NotEqual(0, person.ExitCode);
        Assert.Contains("--person", person.Error + person.Output, StringComparison.Ordinal);
        foreach (var refused in new[] { edit, delete })
        {
            Assert.NotEqual(0, refused.ExitCode);
            Assert.Contains("cli.unknown-flag", refused.Error + refused.Output, StringComparison.Ordinal);
            Assert.Contains("takes --author or --person; an edit or delete is the person", refused.Error + refused.Output, StringComparison.Ordinal);
        }
        Assert.Contains("One.", RunCli($"show {proposalId} {project}").Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ARationaleCannotBeClearedAndTheFlagIsRefusedInsteadOfIgnored()
    {
        New("d", null);
        var proposalId = ReadDraft("d").ProposalId;

        var refused = RunCli($"proposal rationale {proposalId} --project \"{_fwDataPath}\" --clear --json");

        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("cli.unknown-flag", refused.Error + refused.Output, StringComparison.Ordinal);
        Assert.Contains("cannot be cleared", refused.Error + refused.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Label_DraftNotFound_Refuses()
    {
        var result = ProposalCommands.Label(new LabelRequest(_fwDataPath, ProductVersion, "no-such-draft", "x"));

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.not-found", refusal.Code);
        Assert.Equal(FailureReason.NotFound, refusal.Reason);
        Assert.Contains("not found in store", refusal.Message);
    }

    // --- Finalize ---

    [Fact]
    public void Finalize_DraftNotFound_Refuses()
    {
        var result = Finalize("no-such-draft");

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.not-found", refusal.Code);
        Assert.Equal(FailureReason.NotFound, refusal.Reason);
        Assert.Contains("not found in store", refusal.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Finalize_MissingLabel_RefusesAtomicallyAndPreservesTheDraft(string? label)
    {
        const string draftName = "missing-label";
        New(draftName, null);
        AddSetGloss(draftName, _target, "en", "clarified gloss");
        Assert.True(DraftRationale.Write(_fwDataPath, ProductVersion, draftName, "Explains why the change is needed.")
            .Succeeded);
        var draft = ReadDraft(draftName);
        draft.Label = label;
        WriteDraft(draftName, draft);
        var before = ReadDraftJson(draftName);

        var result = Finalize(draftName);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.invalid", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("short description", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"label --draft {draftName} <text>", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, ReadDraftJson(draftName));
        Assert.Equal(0, CountCommittedProposals());
    }

    [Fact]
    public void Finalize_MissingRationale_RefusesNamingTheCommandAndPreservesTheDraft()
    {
        const string draftName = "missing-rationale";
        New(draftName, null);
        AddSetGloss(draftName, _target, "en", "clarified gloss");
        var draft = ReadDraft(draftName);
        draft.Label = "Clarify the analysis";
        WriteDraft(draftName, draft);
        var before = ReadDraftJson(draftName);

        var result = Finalize(draftName);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("proposal.rationale-empty", refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
        Assert.Contains($"proposal rationale {draft.ProposalId}", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(before, ReadDraftJson(draftName));
        Assert.Equal(0, CountCommittedProposals());
    }

    [Fact]
    public void Finalize_ArgvDiagnosticNamesCommandsThatRemedyTheRefusal()
    {
        const string draftName = "argv-rationale";
        Assert.True(New(draftName, null).Succeeded);
        Assert.True(AddSetGloss(draftName, _target, "en", "clarified gloss").Succeeded);

        var refused = RunCli($"finalize --draft {draftName}");

        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains($"label --draft {draftName} <text>", refused.Error);
        Assert.Equal(0, RunCli($"label --draft {draftName} \"Clarify the analysis\"").ExitCode);
        var needsRationale = RunCli($"finalize --draft {draftName}");
        var proposalId = ReadDraft(draftName).ProposalId;
        Assert.NotEqual(0, needsRationale.ExitCode);
        Assert.Contains($"proposal rationale {proposalId}", needsRationale.Error);
        Assert.Equal(
            0,
            RunCli($"proposal rationale {proposalId} --text \"Explain why this analysis is intended\"").ExitCode);
        var needsBlack = RunCli($"finalize --draft {draftName}");
        Assert.NotEqual(0, needsBlack.ExitCode);
        Assert.Contains($"proposal black {proposalId}", needsBlack.Error);
        Assert.Equal(0, RunCli($"proposal black {proposalId} --rung 1 --section \"2.1\"").ExitCode);
        Assert.Equal(0, RunCli($"finalize --draft {draftName}").ExitCode);
    }

    [Fact]
    public void Finalize_DraftFailsProposalValidation_RefusesAndCommitsNothing()
    {
        New("d", null);
        AddSetGloss("d", _target, "en", "text");

        // Corrupt contractVersions so it no longer covers the 'lexical' group the one operation uses.
        Assert.True(DraftRationale.Write(_fwDataPath, ProductVersion, "d",
            "Keep contract-version validation independent from the required rationale guard.").Succeeded);
        var draft = ReadDraft("d");
        draft.Label = "Exercise Proposal validation";
        draft.ContractVersions.Remove("lexical");
        draft.ContractVersions["bogus"] = "1.0";
        WriteDraft("d", draft);

        var result = Finalize("d");

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("proposal.inconsistent", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("failed Proposal validation", refusal.Message);
        Assert.True(DraftExists("d")); // never consumed: finalize did not commit
        Assert.Equal(0, CountCommittedProposals());
    }

    // --- Reopen ---

    [Fact]
    public void Reopen_DraftNameAlreadyExists_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        New("taken", null);
        var before = ReadDraftJson("taken");

        var result = Reopen("taken", proposalId);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.name-collision", refusal.Code);
        Assert.Contains("already exists", refusal.Message);
        Assert.Contains("before reopening a Proposal with this draft name.", refusal.Message);
        Assert.Equal(before, ReadDraftJson("taken"));
    }

    [Fact]
    public void Reopen_StoreInconsistency_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        var recordBefore = GetStatusRow(proposalId);
        DeleteCommittedRevision(proposalId);

        var result = Reopen("reopened", proposalId);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("proposal.inconsistent", refusal.Code);
        Assert.Equal(FailureReason.StoreInconsistent, refusal.Reason);
        Assert.Contains("store inconsistency", refusal.Message);
        Assert.False(DraftExists("reopened"));
        var recordAfter = GetStatusRow(proposalId);
        Assert.Equal(recordBefore.Status, recordAfter.Status);
        Assert.Equal(recordBefore.IntentDigest, recordAfter.IntentDigest);
    }

    [Fact]
    public void Reopen_InvalidProposalId_IsAnInvalidArgument()
    {
        var result = Reopen("reopened", "not-a-canonical-id");

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.invalid-id", result.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, result.Refusal.Reason);
    }

    // --- Duplicate ---

    [Fact]
    public void Duplicate_DraftNameAlreadyExists_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        New("taken", null);
        var before = ReadDraftJson("taken");

        var result = ProposalCommands.Duplicate(
            new DuplicateRequest(_fwDataPath, ProductVersion, proposalId, "taken"), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.name-collision", refusal.Code);
        Assert.Contains("already exists", refusal.Message);
        Assert.Contains("before duplicating a Proposal into a draft with this name.", refusal.Message);
        Assert.Equal(before, ReadDraftJson("taken"));
    }

    [Fact]
    public void Duplicate_StoreInconsistency_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        DeleteCommittedRevision(proposalId);

        var result =
            ProposalCommands.Duplicate(new DuplicateRequest(_fwDataPath, ProductVersion, proposalId, "copy"), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("proposal.inconsistent", refusal.Code);
        Assert.Equal(FailureReason.StoreInconsistent, refusal.Reason);
        Assert.Contains("store inconsistency", refusal.Message);
        Assert.False(DraftExists("copy"));
    }

    [Fact]
    public void Duplicate_InvalidProposalId_IsAnInvalidArgument()
    {
        var result = ProposalCommands.Duplicate(
            new DuplicateRequest(_fwDataPath, ProductVersion, "not-a-canonical-id", "copy"), TestActors.Person);

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.invalid-id", result.Refusal!.Code);
        Assert.Equal(FailureReason.InvalidArgument, result.Refusal.Reason);
    }

    // --- RemoveOperations ---

    [Fact]
    public void RemoveOperations_DraftNotFound_Refuses()
    {
        var result = ProposalCommands.RemoveOperations(new RemoveOperationsRequest(
            _fwDataPath, ProductVersion, "no-such-draft", new[] { CanonicalId.Mint().Value }, Force: false));

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.not-found", refusal.Code);
        Assert.Contains("not found in store", refusal.Message);
    }

    [Fact]
    public void RemoveOperations_NoOperationIdsSpecified_Refuses()
    {
        New("d", null);

        var result = ProposalCommands.RemoveOperations(
            new RemoveOperationsRequest(_fwDataPath, ProductVersion, "d", Array.Empty<string>(), Force: false));

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("operation.invalid-id", refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
        Assert.Contains("Specify at least one operation id to remove.", refusal.Message);
    }

    [Fact]
    public void RemoveOperations_InvalidOperationIdFormat_Refuses()
    {
        New("d", null);

        var result = ProposalCommands.RemoveOperations(new RemoveOperationsRequest(
            _fwDataPath, ProductVersion, "d", new[] { "not-a-canonical-id" }, Force: false));

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("operation.invalid-id", refusal.Code);
        Assert.Contains("'not-a-canonical-id' is not a valid canonical operation id", refusal.Message);
    }

    // --- Split ---

    [Fact]
    public void Split_NoGroups_Refuses()
    {
        var result = ProposalCommands.Split(new SplitRequest(
            _fwDataPath, ProductVersion, CanonicalId.Mint().Value, Array.Empty<SplitGroup>(), Force: false), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.invalid", refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
        Assert.Contains("Specify at least one group to split into.", refusal.Message);
    }

    [Fact]
    public void Split_ProposalNotFound_Refuses()
    {
        var bogusId = CanonicalId.Mint().Value;

        var result = ProposalCommands.Split(new SplitRequest(
            _fwDataPath, ProductVersion, bogusId,
            new[] { new SplitGroup("g1", new[] { CanonicalId.Mint().Value }) }, Force: false), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("proposal.not-found", refusal.Code);
        Assert.Equal(FailureReason.NotFound, refusal.Reason);
        Assert.Contains("not found in store", refusal.Message);
        Assert.Contains("Run 'proposals --include-set-aside' to see committed proposals.", refusal.Message);
    }

    [Fact]
    public void Split_StoreInconsistency_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        DeleteCommittedRevision(proposalId);

        var result = ProposalCommands.Split(new SplitRequest(
            _fwDataPath, ProductVersion, proposalId,
            new[] { new SplitGroup("g1", new[] { CanonicalId.Mint().Value }) }, Force: false), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("proposal.inconsistent", refusal.Code);
        Assert.Contains("store inconsistency", refusal.Message);
    }

    [Fact]
    public void Split_DraftNameAlreadyExists_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        New("taken", null);
        var before = ReadDraftJson("taken");

        var result = ProposalCommands.Split(new SplitRequest(
            _fwDataPath, ProductVersion, proposalId,
            new[] { new SplitGroup("taken", new[] { CanonicalId.Mint().Value }) }, Force: false), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.name-collision", refusal.Code);
        Assert.Contains("already exists", refusal.Message);
        Assert.Contains("before splitting into a draft with this name.", refusal.Message);
        Assert.Equal(before, ReadDraftJson("taken"));
    }

    [Fact]
    public void Split_GroupsShareADraftName_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");

        var result = ProposalCommands.Split(new SplitRequest(
            _fwDataPath, ProductVersion, proposalId,
            new[]
            {
                new SplitGroup("same", new[] { CanonicalId.Mint().Value }),
                new SplitGroup("same", Array.Empty<string>()),
            },
            Force: false), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("draft.invalid", refusal.Code);
        Assert.Contains("Each split group must target a distinct draft name.", refusal.Message);
    }

    [Fact]
    public void Split_MalformedOperationIdInGroup_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");

        var result = ProposalCommands.Split(new SplitRequest(
            _fwDataPath, ProductVersion, proposalId,
            new[] { new SplitGroup("g1", new[] { "not-a-canonical-id" }) }, Force: false), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("operation.invalid-id", refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
        Assert.Contains("'not-a-canonical-id' is not a valid canonical operation id", refusal.Message);
    }

    [Fact]
    public void Split_UnknownOperationIdInGroup_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        var strangerId = CanonicalId.Mint().Value;

        var result = ProposalCommands.Split(new SplitRequest(
            _fwDataPath, ProductVersion, proposalId,
            new[] { new SplitGroup("g1", new[] { strangerId }) }, Force: false), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("operation.invalid-id", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains($"has no operation(s) '{strangerId}'", refusal.Message);
    }

    // --- List ---

    [Fact]
    public void List_EmptyStore_ReturnsAnEmptyListRatherThanAnError()
    {
        var result = ProposalCommands.List(new ListProposalsRequest(_fwDataPath, ProductVersion));

        Assert.True(result.Succeeded);
        Assert.Empty(result.Value!.Proposals);
    }

    // --- Show ---

    [Fact]
    public void Show_StoreInconsistency_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        DeleteCommittedRevision(proposalId);

        var result =
            ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("proposal.inconsistent", refusal.Code);
        Assert.Equal(FailureReason.StoreInconsistent, refusal.Reason);
        Assert.Contains("store inconsistency", refusal.Message);
    }

    // --- DryRun / Apply ---

    [Fact]
    public void DryRun_ProposalNotFound_Refuses()
    {
        var proposalId = CanonicalId.Mint().Value;
        var result = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(
            _fwDataPath, ProductVersion, proposalId));

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.not-found", result.Refusal!.Code);
        Assert.Equal(FailureReason.NotFound, result.Refusal.Reason);
        Assert.Contains("not found", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DryRun_StoreInconsistency_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        DeleteCommittedRevision(proposalId);

        var writeTimeBefore = File.GetLastWriteTimeUtc(_fwDataPath);
        var result = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(
            _fwDataPath, ProductVersion, proposalId));

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.inconsistent", result.Refusal!.Code);
        Assert.Equal(FailureReason.StoreInconsistent, result.Refusal.Reason);
        Assert.Contains("Stored Proposal JSON", result.Refusal.Message, StringComparison.Ordinal);
        // The refusal is a pure database read: the live project was never opened to reach it.
        Assert.Equal(writeTimeBefore, File.GetLastWriteTimeUtc(_fwDataPath));
    }

    [Fact]
    public void Apply_ProposalNotFound_Refuses()
    {
        var result = Apply(CanonicalId.Mint().Value);

        Assert.False(result.Succeeded);
        Assert.Contains("not found in store", result.Refusal!.Message);
    }

    [Fact]
    public void Apply_StoreInconsistency_Refuses()
    {
        var proposalId = CommitOneOperationProposal("src");
        DeleteCommittedRevision(proposalId);

        var result = Apply(proposalId);

        Assert.False(result.Succeeded);
        Assert.Contains("store inconsistency", result.Refusal!.Message);
    }

    [Fact]
    public void Apply_NoBoundDryRun_RefusesAndNamesTheFix()
    {
        var proposalId = CommitOneOperationProposal("src");

        var result = Apply(proposalId);

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("apply.dry-run-missing", refusal.Code);
        Assert.Equal(FailureReason.Refused, refusal.Reason);
        Assert.Contains("has no bound DryRun recorded", refusal.Message);
        Assert.Contains($"dry-run {proposalId} --project <fwdata>", refusal.Message);
        Assert.Equal(proposalId, refusal.Facts["proposalId"]);
    }

    [Fact]
    public void Apply_InvalidProposalId_IsAnInvalidArgument()
    {
        var result = Apply("not-a-canonical-id");

        Assert.False(result.Succeeded);
        var refusal = result.Refusal!;
        Assert.Equal("proposal.invalid-id", refusal.Code);
        Assert.Equal(FailureReason.InvalidArgument, refusal.Reason);
        Assert.Contains("is not a valid canonical Proposal id", refusal.Message);
    }

    // --- DryRun (store-consistency checks GetFinalized runs before the project is even opened) ---

    [Fact]
    public void DryRun_EnvelopeIdentityDoesNotMatchLookup_Refuses()
    {
        var proposalId = CommitOneOperationProposal("envelope-identity-mismatch");
        var wrongId = CanonicalId.Mint().Value;
        CorruptCommittedRevisionJson(proposalId, envelope => envelope["proposalId"] = wrongId);

        var writeTimeBefore = File.GetLastWriteTimeUtc(_fwDataPath);
        var result = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(
            _fwDataPath, ProductVersion, proposalId));

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.inconsistent", result.Refusal!.Code);
        Assert.Equal(FailureReason.StoreInconsistent, result.Refusal.Reason);
        Assert.Contains(proposalId, result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(wrongId, result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(writeTimeBefore, File.GetLastWriteTimeUtc(_fwDataPath));
    }

    [Fact]
    public void DryRun_ObjectContentDoesNotMatchManifestDigest_Refuses()
    {
        var proposalId = CommitOneOperationProposal("object-digest-mismatch");
        CorruptCommittedRevisionJson(
            proposalId, envelope => envelope["operations"]![0]!["after"]!["text"] = "content changed behind the digest");

        var writeTimeBefore = File.GetLastWriteTimeUtc(_fwDataPath);
        var result = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(
            _fwDataPath, ProductVersion, proposalId));

        Assert.False(result.Succeeded);
        Assert.Equal("proposal.inconsistent", result.Refusal!.Code);
        Assert.Equal(FailureReason.StoreInconsistent, result.Refusal.Reason);
        Assert.Contains("intentDigest", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("store inconsistency", result.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(writeTimeBefore, File.GetLastWriteTimeUtc(_fwDataPath));
    }

    // --- Typed-API call helpers (kept thin so the tests above read like the CLI invocations they pin) ---

    private CommandOutcome<DraftCreatedResponse> New(string draftName, string? label) =>
        ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, draftName, label), TestActors.Person);

    private CommandOutcome<SetGlossAddedResponse> AddSetGloss(
        string draftName, string target, string ws, string text, string[]? dependsOn = null) =>
        ProposalCommands.AddSetGloss(
            new AddSetGlossRequest(_fwDataPath, ProductVersion, draftName, target, ws, text, dependsOn), TestActors.Person);

    private CommandOutcome<DeleteLexemeFormAddedResponse> AddDeleteLexemeForm(
        string draftName, string target) =>
        ProposalCommands.AddDeleteLexemeForm(
            new AddDeleteLexemeFormRequest(_fwDataPath, ProductVersion, draftName, target), TestActors.Person);

    private CommandOutcome<ProposalFinalizedResponse> Finalize(string draftName) =>
        DraftRationale.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, draftName));

    private CommandOutcome<ReopenedResponse> Reopen(string draftName, string proposalId) =>
        ProposalCommands.Reopen(new ReopenRequest(_fwDataPath, ProductVersion, draftName, proposalId), TestActors.Person);

    private CommandOutcome<ApplyProjection> Apply(string proposalId) =>
        ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

    // --- Helpers ---

    private string CommitOneOperationProposal(string draftName)
    {
        New(draftName, null);
        AddSetGloss(draftName, _target, "en", "text for " + draftName);
        DraftRationale.Author(
            _fwDataPath, draftName, "Clarify a lexical gloss", "Record the intended lexical analysis for review.");
        var finalizeResult = Finalize(draftName);
        Assert.True(finalizeResult.Succeeded);
        return finalizeResult.Value!.ProposalId;
    }

    private (int ExitCode, string Output, string Error) RunCli(string arguments)
    {
        var start = CliProcess.NewStart();
        start.Arguments = $"{arguments} --project \"{_fwDataPath}\"";
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.Environment[MotifSettings.WorkerRoot] = _workerRoot;

        var run = CliInProcess.RunStart(start);
        return (run.ExitCode, run.Output, run.Error);
    }

    /// <summary>Deletes a committed revision while its own pointer survives.</summary>
    private void DeleteCommittedRevision(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var repository = new ProposalRepository(database);
        var digest = repository.Get(CanonicalId.Parse(proposalId)).IntentDigest!;
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ProposalRevisions WHERE ProposalId = $id AND IntentDigest = $digest;";
        command.Parameters.AddWithValue("$id", proposalId);
        command.Parameters.AddWithValue("$digest", digest);
        command.ExecuteNonQuery();
    }

    /// <summary>Rewrites a committed revision's bytes, leaving the digest that names it untouched.</summary>
    private void CorruptCommittedRevisionJson(string proposalId, Action<JsonObject> mutate)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var repository = new ProposalRepository(database);
        var record = repository.Get(CanonicalId.Parse(proposalId));
        var digest = record.IntentDigest!;
        var envelope = JsonNode.Parse(record.ProposalJson!)!.AsObject();
        mutate(envelope);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ProposalRevisions SET ProposalJson = $json WHERE ProposalId = $id AND IntentDigest = $digest;";
        command.Parameters.AddWithValue("$json", System.Text.Encoding.UTF8.GetBytes(envelope.ToJsonString()));
        command.Parameters.AddWithValue("$id", proposalId);
        command.Parameters.AddWithValue("$digest", digest);
        command.ExecuteNonQuery();
    }

    private ProposalRecord GetRecord(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
    }

    /// <summary>Reads status and pointer without requiring the pointed-at revision to exist.</summary>
    private ProposalRecord GetStatusRow(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).GetForTransition(CanonicalId.Parse(proposalId));
    }

    private bool DraftExists(string draftName)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).DraftNameExists(draftName);
    }

    private string ReadDraftJson(string draftName)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return new ProposalRepository(database).GetDraft(draftName).ProposalJson!;
    }

    private DraftDocument ReadDraft(string draftName) =>
        JsonSerializer.Deserialize<DraftDocument>(
            ReadDraftJson(draftName), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private void WriteDraft(string draftName, DraftDocument draft)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        new ProposalRepository(database).SaveDraft(draftName, JsonSerializer.Serialize(draft));
    }

    /// <summary>Counts Proposals that have a committed revision (excludes still-open drafts).</summary>
    private int CountCommittedProposals()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var repository = new ProposalRepository(database);
        return repository.List(new ProposalListFilter(IncludeArchived: true)).Count(p => p.DraftName is null);
    }

    private int CountRevisions(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ProposalRevisions WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", proposalId);
        return Convert.ToInt32(command.ExecuteScalar());
    }
}
