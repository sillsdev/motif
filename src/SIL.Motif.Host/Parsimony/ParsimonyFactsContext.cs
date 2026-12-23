using System.Text.Json;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Parsimony;

/// <summary>The context PanGloss records in a grammar-facts file.</summary>
public static class ParsimonyFactsContext
{
    /// <summary>The context of the facts of one Baseline.</summary>
    public static string ForBaseline(BaselineToken token) => JsonSerializer.Serialize(new
    {
        schema = PanGlossInterfaceVersions.FactsContextSchemaId,
        schemaVersion = PanGlossInterfaceVersions.FactsContextVersion,
        baselineToken = token,
        inputKind = "baseline",
        dryRunDigest = (string?)null,
    }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
}
