namespace SIL.Motif.Contract.Requests;

/// <summary>Applies the pending changes that were checked and measured.</summary>
/// <param name="ProjectPath">The FieldWorks project whose pending changes will be applied.</param>
/// <param name="DraftId">The expected Draft identity, or <see langword="null"/> to use the current Draft.</param>
/// <param name="Revision">The expected revision, or <see langword="null"/> to use the current revision.</param>
/// <param name="Attribution">The mode, message and note choice; <see langword="null"/> is a person with no message.</param>
/// <param name="NoBackground">True applies in the foreground only: no Source index job is queued, so nothing commits after the command returns; the Source index is built before it returns, and reads as pending only if that build failed, until a later default-mode command refreshes it.</param>
/// <param name="LockWait">How long Apply waits for another Apply to release the project; <see langword="null"/> does not wait.</param>
public sealed record ApplyPendingRequest(
    string ProjectPath, string? DraftId, string? Revision, ApplyAttribution? Attribution = null,
    bool NoBackground = false, TimeSpan? LockWait = null);

/// <summary>Applies one Proposal from its current Trial, or with Force from its bound Dry Run; a Draft is finalized first.</summary>
/// <param name="ProjectPath">The FieldWorks project the Proposal will be applied to.</param>
/// <param name="ProposalId">The Proposal to apply.</param>
/// <param name="ExpectedRevision">
/// The Draft revision, or the intent digest of a finalized Proposal, the caller reviewed; <see langword="null"/> accepts the current one.
/// </param>
/// <param name="Attribution">The mode, message and note choice; <see langword="null"/> is a person with no message.</param>
/// <param name="NoBackground">True applies in the foreground only: no Source index job is queued, so nothing commits after the command returns; the Source index is built before it returns, and reads as pending only if that build failed, until a later default-mode command refreshes it.</param>
/// <param name="RaiseLimit">A new Regression Selection word limit above the current one, so the Proposal's added words fit under it; recorded.</param>
/// <param name="SetAside">Active Regression Selection words to set aside in the same Apply to make room under the word limit.</param>
/// <param name="Force">True applies the Dry Run bound by <c>dryrun</c> instead of the latest Trial's and skips the Readiness reasons; it is not valid in Autonomous mode.</param>
/// <param name="NoTrial">True applies the Dry Run bound by <c>dryrun</c> with Readiness checked and no Trial; it does not go with <paramref name="Force"/>.</param>
/// <param name="LockWait">How long Apply waits for another Apply to release the project; <see langword="null"/> does not wait.</param>
public sealed record ApplyProposalRequest(
    string ProjectPath, string ProposalId, string? ExpectedRevision, ApplyAttribution? Attribution = null,
    bool NoBackground = false, int? RaiseLimit = null, IReadOnlyList<string>? SetAside = null, bool Force = false,
    bool NoTrial = false, TimeSpan? LockWait = null);

/// <summary>Measures the selected words against one exact pending revision.</summary>
/// <param name="ProjectPath">The FieldWorks project whose pending changes will be measured.</param>
/// <param name="DraftId">The expected Draft identity, or <see langword="null"/> to use the current Draft.</param>
/// <param name="Revision">The expected revision, or <see langword="null"/> to use the current revision.</param>
/// <param name="Words">The words to include in the Trial.</param>
/// <param name="BeforeCorrectnessAssessmentId">The earlier Correctness Assessment used for comparison, if any.</param>
public sealed record MeasurePendingRequest(
    string ProjectPath,
    string? DraftId,
    string? Revision,
    IReadOnlyList<string> Words,
    string? BeforeCorrectnessAssessmentId = null);
