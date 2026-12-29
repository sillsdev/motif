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
/// Names the operation kind that sets <c>HC/MaxRoots</c> in the project's <c>ParserParameters</c> XML: how many stems
/// HermitCrab lets one word hold. <c>XAmple/MaxRoots</c> is another parser's setting.
/// </summary>
public static class MoMorphDataMaxRootsOperationKinds
{
    public const string Set = "grammar/moMorphData/setMaxRoots";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationHandlerRegistry.Register(Set, MoMorphDataMaxRootsHandler.Instance,
            new FieldWriteCapability("MoMorphData", "MaxRoots", RecordWriteVerb.Set) { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.RegisterScalar(Set, SnapshotFields.MoMorphDataMaxRoots);
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload <c>{ "value": n }</c> of the set operation.</summary>
public static class MoMorphDataMaxRootsPayload
{
    public static int Parse(JsonElement after)
    {
        var kind = MoMorphDataMaxRootsOperationKinds.Set;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["value"], kind);
        return ClosedPayloadParsing.GetRequiredInteger(after, "value", kind);
    }
}

/// <summary>A refusal of a stem count, carrying a registered code.</summary>
public sealed class MaxRootsRefusal : ProposalRefusalException
{
    internal MaxRootsRefusal(string code, string message)
        : base(code, FailureReason.Refused, message, new Dictionary<string, string>()) { }
}

/// <summary>
/// Reads and edits <c>HC/MaxRoots</c> in ParserParameters. Every other element and attribute is kept in its order; a
/// missing <c>&lt;HC&gt;</c> or <c>&lt;MaxRoots&gt;</c> element is appended.
/// </summary>
public static class MaxRootsParserParameters
{
    /// <summary>The fewest stems FieldWorks's parser parameters dialog accepts.</summary>
    public const int Min = 1;

    /// <summary>The most stems FieldWorks's parser parameters dialog accepts.</summary>
    public const int Max = 10;

    /// <summary>The count the parser uses when the element is absent.</summary>
    public const int Default = 2;

    /// <summary>Throws for a count outside <see cref="Min"/> to <see cref="Max"/>.</summary>
    public static void RequireCount(int maxRoots)
    {
        if (maxRoots < Min || maxRoots > Max)
            throw new MaxRootsRefusal(RefusalCodes.MaxRootsInvalidCount,
                $"maxRoots must be a whole number from {Min} to {Max}, not {maxRoots.ToString(CultureInfo.InvariantCulture)}.");
    }

    /// <summary>The stored count, null when the element is absent. Text FieldWorks cannot read as an integer throws <see cref="FormatException"/>.</summary>
    public static int? Read(string? parserParameters)
    {
        if (string.IsNullOrWhiteSpace(parserParameters)) return null;
        var element = XElement.Parse(parserParameters).Elements("HC").Elements("MaxRoots").FirstOrDefault();
        if (element is null) return null;
        return int.TryParse(element.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? count
            : throw new FormatException($"MaxRoots is '{element.Value}', which is not a whole number.");
    }

    /// <summary>The XML with the count set, returned as given when it already is.</summary>
    public static string Write(string? parserParameters, int maxRoots)
    {
        AffixMaxAppsParserParameters.RequireRoot(parserParameters);
        if (Read(parserParameters) == maxRoots) return parserParameters!;

        var root = string.IsNullOrWhiteSpace(parserParameters)
            ? new XElement("ParserParameters")
            : XElement.Parse(parserParameters, LoadOptions.PreserveWhitespace);
        var text = maxRoots.ToString(CultureInfo.InvariantCulture);
        var existing = root.Elements("HC").Elements("MaxRoots").FirstOrDefault();
        if (existing is not null) existing.Value = text;
        else
        {
            var hc = root.Element("HC");
            if (hc is null) root.Add(hc = new XElement("HC"));
            hc.Add(new XElement("MaxRoots", text));
        }
        return AffixMaxAppsParserParameters.Serialize(root, parserParameters);
    }
}

internal sealed class MoMorphDataMaxRootsHandler : IOperationHandler
{
    private const string Kind = MoMorphDataMaxRootsOperationKinds.Set;
    internal static readonly MoMorphDataMaxRootsHandler Instance = new();
    private MoMorphDataMaxRootsHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        var desired = MoMorphDataMaxRootsPayload.Parse(after);
        MaxRootsParserParameters.RequireCount(desired);
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        touchedTargets.Add(id);

        var before = Alternatives(MaxRootsParserParameters.Read(morphData.ParserParameters));
        morphData.ParserParameters = MaxRootsParserParameters.Write(morphData.ParserParameters, desired);
        var afterValue = Alternatives(MaxRootsParserParameters.Read(morphData.ParserParameters));
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataMaxRoots, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        var current = Alternatives(MaxRootsParserParameters.Read(morphData.ParserParameters));
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataMaxRoots, current, current);
    }

    private static IReadOnlyDictionary<string, string> Alternatives(int? count)
    {
        var alternatives = new Dictionary<string, string>();
        if (count is { } held) alternatives["maxRoots"] = held.ToString(CultureInfo.InvariantCulture);
        return alternatives;
    }
}
