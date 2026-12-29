using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Resolution;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the operation kind that sets how many times one compound rule may apply to a word, stored as
/// <c>ParserParameters/CompoundRules/CompoundRule[@guid][@maxApps]</c>. FieldWorks reads it for endocentric rules only.
/// </summary>
public static class MoMorphDataCompoundRuleMaxAppsOperationKinds
{
    public const string Set = "grammar/moMorphData/setCompoundRuleMaxApps";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationHandlerRegistry.Register(Set, MoMorphDataCompoundRuleMaxAppsHandler.Instance,
            new FieldWriteCapability("MoMorphData", "CompoundRuleMaxApps", RecordWriteVerb.Set) { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.Register(Set, operation => new OperationSlot(
            OperationSlotRegistry.Target(operation), SnapshotFields.MoMorphDataCompoundRuleMaxApps,
            OperationSlotRegistry.MemberKey(ClosedPayloadParsing.GetRequiredCanonicalId(
                OperationSlotRegistry.After(operation), "rule", Set))));
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload <c>{ "rule": id, "maxApps": n }</c> of the set operation.</summary>
public sealed record MoMorphDataCompoundRuleMaxAppsPayload(CanonicalId Rule, int MaxApps)
{
    public static MoMorphDataCompoundRuleMaxAppsPayload Parse(JsonElement after)
    {
        var kind = MoMorphDataCompoundRuleMaxAppsOperationKinds.Set;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["rule", "maxApps"], kind);
        return new(ClosedPayloadParsing.GetRequiredCanonicalId(after, "rule", kind),
            ClosedPayloadParsing.GetRequiredInteger(after, "maxApps", kind));
    }
}

/// <summary>Validates a compound rule's repeat count and the rule it is for.</summary>
public static class CompoundRuleMaxApps
{
    /// <summary>The largest count FieldWorks's Compound Rules dialog accepts.</summary>
    public const int Cap = 9;

    /// <summary>The count of a rule the project does not mention: it applies once.</summary>
    public const int Default = 1;

    /// <summary>Throws for a count below 1 or above the cap.</summary>
    public static void RequireCount(int maxApps)
    {
        if (maxApps < Default || maxApps > Cap)
            throw new CompoundRuleRefusal(RefusalCodes.CompoundRuleInvalidMaxApps,
                $"maxApps must be a whole number from 1 to {Cap}, not {maxApps.ToString(CultureInfo.InvariantCulture)}. 1 is the default.");
    }

    /// <summary>The refusal for a count on an exocentric rule.</summary>
    internal static CompoundRuleRefusal Exocentric() => new(RefusalCodes.CompoundRuleMaxAppsExocentric,
        "maxApps cannot be set on an exocentric compound rule: FieldWorks' parser loader reads the count for endocentric " +
        "rules only, so an exocentric rule always applies once. If the compound must repeat, use an endocentric rule.");
}

/// <summary>
/// Reads and edits one compound rule's <c>maxApps</c> in ParserParameters. Every other element and attribute is kept. A
/// count of 1 removes an entry that holds nothing else; an entry with other options keeps <c>maxApps="1"</c>, because
/// FieldWorks's loader fails on an entry without the attribute.
/// </summary>
public static class CompoundRuleMaxAppsParserParameters
{
    private const string Group = "CompoundRules";
    private const string Item = "CompoundRule";
    private const string MaxApps = "maxApps";

    /// <summary>
    /// The count FieldWorks's loader uses for <paramref name="rule"/>: the last entry whose guid is exactly the rule's,
    /// else 1. A count that is not a whole number throws <see cref="FormatException"/>.
    /// </summary>
    public static int Read(string? parserParameters, Guid rule)
    {
        if (string.IsNullOrWhiteSpace(parserParameters)) return CompoundRuleMaxApps.Default;
        var text = XElement.Parse(parserParameters).Element(Group)?.Elements()
            .LastOrDefault(item => item.Attribute("guid")?.Value == rule.ToString())?.Attribute(MaxApps)?.Value;
        if (text is null) return CompoundRuleMaxApps.Default;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? count
            : throw new FormatException($"CompoundRule {rule} has maxApps '{text}', which is not a whole number.");
    }

    /// <summary>The XML with the count for <paramref name="rule"/> set, returned as given when it already is.</summary>
    public static string Write(string? parserParameters, Guid rule, int maxApps)
    {
        AffixMaxAppsParserParameters.RequireRoot(parserParameters);
        if (Read(parserParameters, rule) == maxApps) return parserParameters ?? "";

        var root = string.IsNullOrWhiteSpace(parserParameters)
            ? new XElement("ParserParameters")
            : XElement.Parse(parserParameters, LoadOptions.PreserveWhitespace);
        var group = root.Element(Group);
        var entries = group?.Elements(Item)
            .Where(item => Guid.TryParse(item.Attribute("guid")?.Value, out var guid) && guid == rule).ToArray() ?? [];
        var text = maxApps.ToString(CultureInfo.InvariantCulture);
        if (entries.Length == 0 && maxApps != CompoundRuleMaxApps.Default)
        {
            if (group is null) root.Add(group = new XElement(Group));
            group.Add(new XElement(Item, new XAttribute("guid", rule.ToString()), new XAttribute(MaxApps, text)));
        }
        foreach (var entry in entries)
        {
            entry.SetAttributeValue("guid", rule.ToString());
            entry.SetAttributeValue(MaxApps, text);
            if (maxApps == CompoundRuleMaxApps.Default && !entry.HasElements && string.IsNullOrWhiteSpace(entry.Value)
                && entry.Attributes().All(a => a.Name.LocalName is "guid" or MaxApps))
                CompoundRuleBeforeCompoundingParserParameters.Remove(entry);
        }
        if (entries.Length > 0 && !group!.Elements().Any()) CompoundRuleBeforeCompoundingParserParameters.Remove(group);
        return AffixMaxAppsParserParameters.Serialize(root, parserParameters);
    }
}

internal sealed class MoMorphDataCompoundRuleMaxAppsHandler : IOperationHandler
{
    private const string Kind = MoMorphDataCompoundRuleMaxAppsOperationKinds.Set;
    internal static readonly MoMorphDataCompoundRuleMaxAppsHandler Instance = new();
    private MoMorphDataCompoundRuleMaxAppsHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        var payload = MoMorphDataCompoundRuleMaxAppsPayload.Parse(after);
        CompoundRuleMaxApps.RequireCount(payload.MaxApps);
        var rule = ResolveRule(cache, payload.Rule);
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        touchedTargets.Add(id);

        var before = Alternatives(CompoundRuleMaxAppsParserParameters.Read(morphData.ParserParameters, rule.Guid));
        morphData.ParserParameters = CompoundRuleMaxAppsParserParameters.Write(morphData.ParserParameters, rule.Guid, payload.MaxApps);
        var afterValue = Alternatives(CompoundRuleMaxAppsParserParameters.Read(morphData.ParserParameters, rule.Guid));
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataCompoundRuleMaxApps, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var payload = MoMorphDataCompoundRuleMaxAppsPayload.Parse(OperationSlotRegistry.After(operation));
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        // Read by GUID so a compound rule created earlier in the same Proposal still probes cleanly.
        var current = Alternatives(CompoundRuleMaxAppsParserParameters.Read(morphData.ParserParameters, payload.Rule.ToGuid()));
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataCompoundRuleMaxApps, current, current);
    }

    private static IMoEndoCompound ResolveRule(LcmCache cache, CanonicalId id)
    {
        ICmObject? resolved;
        try { resolved = CanonicalIdResolver.Resolve(cache, id); }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException($"'{id.Value}' is not an object in this project; give the id of a compound rule.");
        }
        return resolved switch
        {
            IMoEndoCompound endocentric => endocentric,
            IMoExoCompound => throw CompoundRuleMaxApps.Exocentric(),
            _ => throw new InvalidOperationException(
                $"'{id.Value}' is a {resolved?.ClassName ?? "missing object"}, not a compound rule."),
        };
    }

    private static IReadOnlyDictionary<string, string> Alternatives(int count) =>
        new Dictionary<string, string> { ["maxApps"] = count.ToString(CultureInfo.InvariantCulture) };
}
