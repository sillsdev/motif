using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>Lists the fixed Parsimony catalog.</summary>
public static class ParsimonyMeasuresCommand
{
    /// <summary>Lists registered measures without reading project artifacts.</summary>
    public static CommandOutcome<ParsimonyMeasureCatalogResponse> Measures(ListParsimonyMeasuresRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.FwDataPath) || string.IsNullOrWhiteSpace(request.ProductVersion))
            return Refused<ParsimonyMeasureCatalogResponse>(ParsimonyRefusalCodes.InvalidCatalogRequest,
                FailureReason.InvalidArgument, "A project path and product version are required.");
        var whole = new ParsimonyMeasureCatalogResponse(MeasureCatalog.MeasureSetVersion, MeasureCatalog.All);
        return ReadPaging.Page(whole, whole.RowTotal, request.Limit, request.Cursor, request.Out, request.Force, request.FwDataPath, actor,
            (all, offset, rows) => all.Window(offset, rows), (page, step) => page.WithNextStep(step),
            (page, receipt) => page with { Out = receipt }, request.NextStep);
    }

    private static CommandOutcome<T> Refused<T>(string code, FailureReason reason, string message) where T : class =>
        CommandOutcome<T>.Refused(new Refusal(code, reason, message));
}
