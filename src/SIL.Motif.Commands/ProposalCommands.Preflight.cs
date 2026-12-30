using SIL.Motif.Projection;
using SIL.LCModel;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    /// <summary>Reads the saved project through a private copy and reports Drift for each collected change.</summary>
    public static CommandOutcome<PreflightResponse> Preflight(PreflightRequest request) => Preflight(request, null);

    /// <summary>
    /// Reports Drift for given Proposal content, such as a Draft's, so Apply checks every change once before it
    /// finalizes anything; with no content the Proposal's finalized revision is checked.
    /// </summary>
    internal static CommandOutcome<PreflightResponse> Preflight(PreflightRequest request,
        SIL.Motif.Contract.Model.Proposal? content)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var id = NormalizeId(request.ProposalId);
                var proposal = content ?? new ProposalRepository(database).GetFinalized(CanonicalId.Parse(id)).Envelope;
                var currentBaseline = new BaselineRepository(database)
                    .GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
                return ProjectReadCache.ReadCurrent(project, currentBaseline,
                    File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks,
                    (cache, _) => PreflightOnCache(cache, id, request.ProposalId, proposal, currentBaseline?.Token));
            }
            // A save interrupted while copying remains retryable at the store boundary.
            catch (Exception ex) when (ex is not (ProjectWritingSystemsUnavailableException or LcmFileLockedException or ProjectSavingException
                or ProjectBaselineBusyException))
            {
                return CommandOutcome<PreflightResponse>.Refused(new Refusal(
                    "preflight.unavailable", FailureReason.Refused, ex.Message,
                    Fact(("proposalId", request.ProposalId))));
            }
        });
    }

    internal static CommandOutcome<PreflightResponse> PreflightOnCache(LcmCache cache, string id, string rawProposalId,
        SIL.Motif.Contract.Model.Proposal proposal, SIL.Motif.Contract.Baselines.BaselineToken? currentBaseline)
    {
        try
        {
            // Same drift code as Apply, pinned by `PreflightRefusesWhenTheJudgmentFieldWasRenamedOrDeleted`.
            if (proposal.Operations.Any(operation => operation.Kind == HumanJudgmentCustomFieldOperationKinds.Set))
            {
                try { HumanJudgmentCustomFieldOperationKinds.RequireCompatibleField(cache); }
                catch (InvalidOperationException ex)
                {
                    return CommandOutcome<PreflightResponse>.Refused(new Refusal(
                        "apply.drift", FailureReason.StoreInconsistent, ex.Message,
                        Fact(("proposalId", rawProposalId))));
                }
            }
            // The Source fields are checked the same way, before Apply adds or writes them.
            if (proposal.Operations.Any(operation => operation.Kind.StartsWith("scripture/source/", StringComparison.Ordinal)))
            {
                try { ScriptureSourceOperationKinds.RequireCompatibleFields(cache); }
                catch (InvalidOperationException ex)
                {
                    return CommandOutcome<PreflightResponse>.Refused(new Refusal(
                        "apply.drift", FailureReason.StoreInconsistent, ex.Message,
                        Fact(("proposalId", rawProposalId))));
                }
            }
            return CommandOutcome<PreflightResponse>.Success(new PreflightResponse(id,
                ChangeFitPreflight.Check(cache, proposal, currentBaseline)));
        }
        catch (Exception ex) when (ex is not (ProjectWritingSystemsUnavailableException or LcmFileLockedException or ProjectSavingException
            or ProjectBaselineBusyException))
        {
            return CommandOutcome<PreflightResponse>.Refused(new Refusal(
                "preflight.unavailable", FailureReason.Refused, ex.Message,
                Fact(("proposalId", rawProposalId))));
        }
    }
}
