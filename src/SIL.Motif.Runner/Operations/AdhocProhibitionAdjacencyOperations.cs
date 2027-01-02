using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the <c>MoAdhocProhib.Adjacency</c> update operation kind.</summary>
public static class MoAdhocProhibAdjacencyOperationKinds
{
    public const string SetAdjacency = "grammar/moAdhocProhib/setAdjacency";
    public const string Field = "grammar/moAdhocProhib/adjacency";

#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(SetAdjacency);
        OperationHandlerRegistry.Register(SetAdjacency, MoAdhocProhibAdjacencySetHandler.Instance);
        OperationSlotRegistry.RegisterScalar(SetAdjacency, Field);
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload <c>{ "value": 0..4 }</c> for setting an ad hoc prohibition's Adjacency integer.</summary>
public static class MoAdhocProhibAdjacencySetPayload
{
    private static readonly string[] AllowedProperties = ["value"];

    /// <summary>Reads the FieldWorks adjacency integer (<c>0</c> through <c>4</c>).</summary>
    public static int Parse(JsonElement after)
    {
        const string kind = MoAdhocProhibAdjacencyOperationKinds.SetAdjacency;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, AllowedProperties, kind);
        if (!after.TryGetProperty("value", out var valueEl) || valueEl.ValueKind != JsonValueKind.Number ||
            !valueEl.TryGetInt32(out var value) || value < 0 || value >= AdhocProhibitionPayload.Adjacencies.Count)
            throw new ContractParseException(
                $"'{kind}': 'value' must be an integer from 0 to {AdhocProhibitionPayload.Adjacencies.Count - 1}.");
        return value;
    }
}

internal sealed class MoAdhocProhibAdjacencySetHandler : IOperationHandler
{
    internal static readonly MoAdhocProhibAdjacencySetHandler Instance = new();
    private const string Kind = MoAdhocProhibAdjacencyOperationKinds.SetAdjacency;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        var desired = MoAdhocProhibAdjacencySetPayload.Parse(after);
        var (id, prohibition) = TargetResolution.Resolve<IMoAdhocProhib>(cache, operation, Kind);
        touchedTargets.Add(id);
        var before = ReadField(prohibition);
        prohibition.Adjacency = desired;
        return new ExpectedEffect(id, MoAdhocProhibAdjacencyOperationKinds.Field, before, ReadField(prohibition),
            Preview(prohibition, desired));
    }

    private static readonly JsonSerializerOptions OmitNull = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static JsonElement? Preview(IMoAdhocProhib prohibition, int adjacencyIndex)
    {
        var (kind, first, rest) = prohibition switch
        {
            IMoMorphAdhocProhib morph => (AdhocProhibitionPayload.Morpheme,
                (ICmObject?)morph.FirstMorphemeRA, morph.RestOfMorphsRS.Cast<ICmObject>().ToArray()),
            IMoAlloAdhocProhib allo => (AdhocProhibitionPayload.Allomorph,
                (ICmObject?)allo.FirstAllomorphRA, allo.RestOfAllosRS.Cast<ICmObject>().ToArray()),
            _ => ((string?)null, (ICmObject?)null, Array.Empty<ICmObject>()),
        };
        if (kind is null || first is null || rest.Length == 0) return null;
        var adjacency = AdhocProhibitionPayload.Adjacencies[adjacencyIndex];
        var payload = new AdhocProhibitionPayload(kind, CanonicalId.FromGuid(first.Guid),
            rest.Select(item => CanonicalId.FromGuid(item.Guid)).ToArray(), adjacency);
        return JsonSerializer.SerializeToElement(new
        {
            prohibits = AdhocProhibition.Describe(payload, first, rest),
            bannedOrder = AdhocProhibition.BannedOrder(adjacency, first, rest),
            warning = AdhocProhibition.DirectionWarning(payload, first, rest),
            kind,
            adjacency,
            first = payload.First.Value,
            rest = payload.Rest.Select(item => item.Value).ToArray(),
        }, OmitNull);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, prohibition) = TargetResolution.Resolve<IMoAdhocProhib>(cache, operation, Kind);
        var current = ReadField(prohibition);
        return new ExpectedEffect(id, MoAdhocProhibAdjacencyOperationKinds.Field, current, current);
    }

    private static Dictionary<string, string> ReadField(IMoAdhocProhib prohibition) =>
        new(StringComparer.Ordinal) { ["value"] = prohibition.Adjacency.ToString(CultureInfo.InvariantCulture) };
}
