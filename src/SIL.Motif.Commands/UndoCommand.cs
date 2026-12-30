using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>
/// Thin human-only command that reverts the most recent Apply through <see cref="ApplyRestorePoint"/>
/// without storing any extra snapshots.
/// </summary>
public static class UndoCommand
{
    /// <summary>Restores the project and affected store rows from the single pre-Apply restore point.</summary>
    public static CommandOutcome<UndoResponse> Undo(UndoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var restored = ApplyRestorePoint.Restore(new StoreRestorePointRequest(request.ProjectPath));
        if (!restored.Succeeded)
            return CommandOutcome<UndoResponse>.Refused(restored.Refusal!);

        var value = restored.Value!;
        return CommandOutcome<UndoResponse>.Success(new UndoResponse(
            value.FwDataPath,
            value.ProposalId,
            value.PointCreatedUtc,
            value.RestoredUtc,
            value.ProposalRows,
            value.KeptProjectFile));
    }
}
