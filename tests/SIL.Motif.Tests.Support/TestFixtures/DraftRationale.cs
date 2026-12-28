using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Authors a Draft fixture's label, Rationale and Black record through the same commands production callers use.</summary>
internal static class DraftRationale
{
    private const string ProductVersion = "1.0";

    /// <summary>Writes a Draft's Rationale by Draft name, as the old comment verb did.</summary>
    public static CommandOutcome<ProposalTextChangedResponse> Write(
        string fwDataPath, string productVersion, string draftName, string text)
    {
        var shown = ProposalCommands.Show(new ShowProposalRequest(fwDataPath, productVersion, draftName), TestActors.Person);
        if (!shown.Succeeded) return CommandOutcome<ProposalTextChangedResponse>.Refused(shown.Refusal!);
        return ProposalTexts.SetRationale(new SetRationaleRequest(fwDataPath, productVersion, shown.Value!.ProposalId, text));
    }

    /// <summary>
    /// Sets the Black record a Proposal fixture needs before it can be finalized: a mechanism at rung 1, which asks nothing of
    /// the operations. A test of the rule itself sets its own record with <c>ProposalCommands.SetBlackRecord</c>.
    /// </summary>
    public static void Black(string fwDataPath, string draftName)
    {
        var black = ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(
            fwDataPath, ProductVersion, draftName, Rung: 1, Section: "test fixture"), TestActors.Person);
        if (!black.Succeeded) throw new InvalidOperationException(black.Refusal!.Message);
    }

    /// <summary>
    /// Finalizes a Draft fixture, first giving it the rung 1 Black record when it has none. A Draft that is not there, or that
    /// needs no record, is left for finalize itself to answer.
    /// </summary>
    public static CommandOutcome<ProposalFinalizedResponse> Finalize(FinalizeRequest request)
    {
        EnsureBlack(request.FwDataPath, request.ProductVersion, request.DraftName);
        return ProposalCommands.Finalize(request, TestActors.Person);
    }

    /// <summary>Gives a Draft the fixture Black record unless it already has one.</summary>
    public static void EnsureBlack(string fwDataPath, string productVersion, string draftName)
    {
        using (var database = ProjectMotifDatabase.Open(fwDataPath))
        {
            if (new BacklogRepository(database).FindProposal(draftName) is not { } found) return;
            if (!string.IsNullOrEmpty(new ProposalRepository(database).GetBlackJson(CanonicalId.Parse(found.ProposalId)))) return;
        }
        ProposalCommands.SetBlackRecord(new SetBlackRecordRequest(
            fwDataPath, productVersion, draftName, Rung: 1, Section: "test fixture"), TestActors.Person);
    }

    /// <summary>Authors the label, Rationale and Black record a Proposal fixture needs before it can be finalized.</summary>
    public static void Author(
        string fwDataPath,
        string draftName,
        string shortDescription,
        string extendedExplanation)
    {
        var label = ProposalCommands.Label(new LabelRequest(fwDataPath, ProductVersion, draftName, shortDescription));
        if (!label.Succeeded) throw new InvalidOperationException(label.Refusal!.Message);

        var shown = ProposalCommands.Show(new ShowProposalRequest(fwDataPath, ProductVersion, draftName), TestActors.Person);
        if (!shown.Succeeded) throw new InvalidOperationException(shown.Refusal!.Message);
        var rationale = ProposalTexts.SetRationale(
            new SetRationaleRequest(fwDataPath, ProductVersion, shown.Value!.ProposalId, extendedExplanation));
        if (!rationale.Succeeded) throw new InvalidOperationException(rationale.Refusal!.Message);
        Black(fwDataPath, draftName);
    }
}
