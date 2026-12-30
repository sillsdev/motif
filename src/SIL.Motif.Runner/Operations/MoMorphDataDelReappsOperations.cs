using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the operation kind that sets <c>HC/DelReapps</c> in the project's <c>ParserParameters</c> XML:
/// how many extra times HermitCrab allows a deletion rule to reapply.
/// </summary>
public static class MoMorphDataDelReappsOperationKinds
{
    public const string Set = "grammar/moMorphData/setDelReapps";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationHandlerRegistry.Register(Set, MoMorphDataDelReappsHandler.Instance,
            new FieldWriteCapability("MoMorphData", "DelReapps", RecordWriteVerb.Set) { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.RegisterScalar(Set, SnapshotFields.MoMorphDataDelReapps);
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload <c>{ "value": n }</c> of the set operation.</summary>
public static class MoMorphDataDelReappsPayload
{
    public static int Parse(JsonElement after)
    {
        var kind = MoMorphDataDelReappsOperationKinds.Set;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["value"], kind);
        return ClosedPayloadParsing.GetRequiredInteger(after, "value", kind);
    }
}

/// <summary>A refusal of a deletion-reapplication count, carrying a registered code.</summary>
public sealed class DelReappsRefusal : ProposalRefusalException
{
    internal DelReappsRefusal(string code, string message)
        : base(code, FailureReason.Refused, message, new Dictionary<string, string>()) { }
}

/// <summary>
/// Reads and edits <c>HC/DelReapps</c> in ParserParameters. Every other element and attribute is kept in its order; a
/// missing <c>&lt;HC&gt;</c> or <c>&lt;DelReapps&gt;</c> element is appended.
/// </summary>
public static class DelReappsParserParameters
{
    /// <summary>The smallest deletion-reapplication count HermitCrab accepts.</summary>
    public const int Min = 0;

    /// <summary>The largest deletion-reapplication count Motif accepts.</summary>
    public const int Max = 10;

    /// <summary>The count the parser uses when the element is absent.</summary>
    public const int Default = 0;

    /// <summary>Throws for a count outside <see cref="Min"/> to <see cref="Max"/>.</summary>
    public static void RequireCount(int delReapps)
    {
        if (delReapps < Min || delReapps > Max)
            throw new DelReappsRefusal(RefusalCodes.DelReappsInvalidCount,
                $"delReapps must be a whole number from {Min} to {Max}, not {delReapps.ToString(CultureInfo.InvariantCulture)}.");
    }

    /// <summary>The stored count, null when the element is absent. Text FieldWorks cannot read as an integer throws <see cref="FormatException"/>.</summary>
    public static int? Read(string? parserParameters)
    {
        if (string.IsNullOrWhiteSpace(parserParameters)) return null;
        var element = XElement.Parse(parserParameters).Elements("HC").Elements("DelReapps").FirstOrDefault();
        if (element is null) return null;
        return int.TryParse(element.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? count
            : throw new FormatException($"DelReapps is '{element.Value}', which is not a whole number.");
    }

    /// <summary>The XML with the count set, returned as given when it already is.</summary>
    public static string Write(string? parserParameters, int delReapps)
    {
        AffixMaxAppsParserParameters.RequireRoot(parserParameters);
        if (Read(parserParameters) == delReapps) return parserParameters!;

        var root = string.IsNullOrWhiteSpace(parserParameters)
            ? new XElement("ParserParameters")
            : XElement.Parse(parserParameters, LoadOptions.PreserveWhitespace);
        var text = delReapps.ToString(CultureInfo.InvariantCulture);
        var existing = root.Elements("HC").Elements("DelReapps").FirstOrDefault();
        if (existing is not null) existing.Value = text;
        else
        {
            var hc = root.Element("HC");
            if (hc is null) root.Add(hc = new XElement("HC"));
            hc.Add(new XElement("DelReapps", text));
        }
        return AffixMaxAppsParserParameters.Serialize(root, parserParameters);
    }
}

internal sealed class MoMorphDataDelReappsHandler : IOperationHandler
{
    private const string Kind = MoMorphDataDelReappsOperationKinds.Set;
    internal static readonly MoMorphDataDelReappsHandler Instance = new();
    private MoMorphDataDelReappsHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        var desired = MoMorphDataDelReappsPayload.Parse(after);
        DelReappsParserParameters.RequireCount(desired);
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        touchedTargets.Add(id);

        var before = Alternatives(DelReappsParserParameters.Read(morphData.ParserParameters));
        morphData.ParserParameters = DelReappsParserParameters.Write(morphData.ParserParameters, desired);
        var afterValue = Alternatives(DelReappsParserParameters.Read(morphData.ParserParameters));
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataDelReapps, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        var current = Alternatives(DelReappsParserParameters.Read(morphData.ParserParameters));
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataDelReapps, current, current);
    }

    private static IReadOnlyDictionary<string, string> Alternatives(int? count)
    {
        var alternatives = new Dictionary<string, string>();
        if (count is { } held) alternatives["delReapps"] = held.ToString(CultureInfo.InvariantCulture);
        return alternatives;
    }
}
