using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Resolution;

namespace SIL.Motif.Runner.Operations;

/// <summary>The two per-rule options that let a compound rule's non-head carry affixes; both are off unless the project says otherwise.</summary>
public enum BeforeCompoundingOption
{
    /// <summary>A non-final inflectional template may apply to the non-head first (FieldWorks LT-22721).</summary>
    InflectBeforeCompounding,
    /// <summary>Derivational affixes may apply to the non-head first (sillsdev/machine#676).</summary>
    DeriveBeforeCompounding,
}

/// <summary>
/// Names the operation kinds that set one compound rule's <c>inflectBeforeCompounding</c> or <c>deriveBeforeCompounding</c>,
/// stored as attributes of <c>ParserParameters/CompoundRules/CompoundRule[@guid]</c>, the element that already holds the rule's <c>maxApps</c>.
/// FieldWorks stores neither option and does not read them; its loader does require <c>maxApps</c> on every element, so a created element carries <c>maxApps="1"</c>.
/// </summary>
public static class MoMorphDataCompoundRuleBeforeCompoundingOperationKinds
{
    public const string SetInflect = "grammar/moMorphData/setCompoundRuleInflectBeforeCompounding";
    public const string SetDerive = "grammar/moMorphData/setCompoundRuleDeriveBeforeCompounding";

    /// <summary>The operation kind that sets <paramref name="option"/>.</summary>
    public static string For(BeforeCompoundingOption option) =>
        option == BeforeCompoundingOption.InflectBeforeCompounding ? SetInflect : SetDerive;

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        Register(SetInflect, BeforeCompoundingOption.InflectBeforeCompounding, "InflectBeforeCompounding",
            SnapshotFields.MoMorphDataCompoundRuleInflectBeforeCompounding);
        Register(SetDerive, BeforeCompoundingOption.DeriveBeforeCompounding, "DeriveBeforeCompounding",
            SnapshotFields.MoMorphDataCompoundRuleDeriveBeforeCompounding);
    }
#pragma warning restore CA2255

    private static void Register(string kind, BeforeCompoundingOption option, string fieldName, string snapshotField)
    {
        OperationKindRegistry.Register(kind);
        OperationHandlerRegistry.Register(kind, new MoMorphDataCompoundRuleBeforeCompoundingHandler(kind, option, snapshotField),
            new FieldWriteCapability("MoMorphData", "CompoundRule" + fieldName, RecordWriteVerb.Set) { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.Register(kind, operation => new OperationSlot(
            OperationSlotRegistry.Target(operation), snapshotField,
            OperationSlotRegistry.MemberKey(ClosedPayloadParsing.GetRequiredCanonicalId(
                OperationSlotRegistry.After(operation), "rule", kind))));
    }
}

/// <summary>The closed <c>after</c> payload <c>{ "rule": id, "value": true|false }</c> of the set operations.</summary>
public sealed record MoMorphDataCompoundRuleBeforeCompoundingPayload(CanonicalId Rule, bool Value)
{
    public static MoMorphDataCompoundRuleBeforeCompoundingPayload Parse(JsonElement after, string kind)
    {
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["rule", "value"], kind);
        return new(ClosedPayloadParsing.GetRequiredCanonicalId(after, "rule", kind),
            ClosedPayloadParsing.GetRequiredBoolean(after, "value", kind));
    }
}

/// <summary>
/// Reads and edits one compound rule's before-compounding options in ParserParameters. Every other element, attribute and
/// text is kept as XML; a false option removes its attribute, and an element left with only its guid is removed, then an empty
/// <c>CompoundRules</c> with it.
/// </summary>
public static class CompoundRuleBeforeCompoundingParserParameters
{
    private const string Group = "CompoundRules";
    private const string Item = "CompoundRule";
    private const string MaxApps = "maxApps";

    /// <summary>The attribute name PanGloss reads for <paramref name="option"/>.</summary>
    public static string Attribute(BeforeCompoundingOption option) =>
        option == BeforeCompoundingOption.InflectBeforeCompounding ? "inflectBeforeCompounding" : "deriveBeforeCompounding";

    /// <summary>
    /// The option for <paramref name="rule"/>: false when absent. Only the exact text <c>true</c> and <c>false</c> are values, as PanGloss
    /// reads them (it treats <c>1</c>, <c>True</c> or a padded value as false and warns); anything else throws <see cref="FormatException"/>.
    /// </summary>
    public static bool Read(string? parserParameters, Guid rule, BeforeCompoundingOption option)
    {
        if (string.IsNullOrWhiteSpace(parserParameters)) return false;
        var text = Find(XElement.Parse(parserParameters), rule)?.Attribute(Attribute(option))?.Value;
        return text switch
        {
            null or "false" => false,
            "true" => true,
            _ => throw new FormatException($"The compound rule's {Attribute(option)} is '{text}'; PanGloss reads only true or false."),
        };
    }

    /// <summary>The XML with the option set, returned as given when it already holds that value.</summary>
    public static string Write(string? parserParameters, Guid rule, BeforeCompoundingOption option, bool value)
    {
        AffixMaxAppsParserParameters.RequireRoot(parserParameters);
        var attribute = Attribute(option);
        if (Read(parserParameters, rule, option) == value &&
            (!value || Find(XElement.Parse(parserParameters!), rule) is { } held && held.Attribute(attribute) is not null &&
                held.Attribute(MaxApps) is not null))
            return parserParameters ?? "";

        var root = string.IsNullOrWhiteSpace(parserParameters)
            ? new XElement("ParserParameters")
            : XElement.Parse(parserParameters, LoadOptions.PreserveWhitespace);
        var existing = Find(root, rule);
        if (!value)
        {
            if (existing is null) return parserParameters ?? "";
            existing.SetAttributeValue(attribute, null);
            if (existing.Attributes().All(a => a.Name.LocalName == "guid" || a.Name.LocalName == MaxApps && a.Value == "1") &&
                !existing.HasElements && string.IsNullOrWhiteSpace(existing.Value))
            {
                var group = existing.Parent!;
                Remove(existing);
                if (!group.Elements().Any()) Remove(group);
            }
        }
        else
        {
            if (existing is null)
            {
                var group = root.Element(Group);
                if (group is null) root.Add(group = new XElement(Group));
                group.Add(existing = new XElement(Item, new XAttribute("guid", rule.ToString())));
            }
            existing.SetAttributeValue(attribute, "true");
            // FieldWorks' HCLoader parses maxApps of every CompoundRule element and throws on a missing one; 1 is the default it writes no entry for.
            if (existing.Attribute(MaxApps) is null) existing.SetAttributeValue(MaxApps, "1");
        }
        return Serialize(root, parserParameters?.Contains("\r\n", StringComparison.Ordinal) == true ? "\r\n" : "\n");
    }

    private static string Serialize(XElement root, string newLine)
    {
        var text = new System.IO.StringWriter();
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true, Indent = false, NewLineHandling = NewLineHandling.Replace, NewLineChars = newLine,
        };
        using (var writer = XmlWriter.Create(text, settings)) root.Save(writer);
        return text.ToString();
    }

    private static XElement? Find(XElement root, Guid rule) =>
        root.Element(Group)?.Elements(Item).FirstOrDefault(item =>
            Guid.TryParse(item.Attribute("guid")?.Value, out var guid) && guid == rule);

    private static void Remove(XElement element)
    {
        if (element.PreviousNode is XText { Value: var text } previous && string.IsNullOrWhiteSpace(text)) previous.Remove();
        element.Remove();
    }
}

internal sealed class MoMorphDataCompoundRuleBeforeCompoundingHandler(string kind, BeforeCompoundingOption option, string snapshotField)
    : IOperationHandler
{
    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{kind}' requires 'after'.");
        var payload = MoMorphDataCompoundRuleBeforeCompoundingPayload.Parse(after, kind);
        var rule = ResolveRule(cache, payload.Rule);
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, kind);
        touchedTargets.Add(id);

        var before = BooleanFieldAlternatives.ToAlternatives(CompoundRuleBeforeCompoundingParserParameters.Read(morphData.ParserParameters, rule.Guid, option));
        morphData.ParserParameters = CompoundRuleBeforeCompoundingParserParameters.Write(morphData.ParserParameters, rule.Guid, option, payload.Value);
        var afterValue = BooleanFieldAlternatives.ToAlternatives(CompoundRuleBeforeCompoundingParserParameters.Read(morphData.ParserParameters, rule.Guid, option));
        return new ExpectedEffect(id, snapshotField, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var payload = MoMorphDataCompoundRuleBeforeCompoundingPayload.Parse(OperationSlotRegistry.After(operation), kind);
        var rule = ResolveRule(cache, payload.Rule);
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, kind);
        var current = BooleanFieldAlternatives.ToAlternatives(CompoundRuleBeforeCompoundingParserParameters.Read(morphData.ParserParameters, rule.Guid, option));
        return new ExpectedEffect(id, snapshotField, current, current);
    }

    private static IMoCompoundRule ResolveRule(LcmCache cache, CanonicalId id)
    {
        ICmObject? resolved;
        try { resolved = CanonicalIdResolver.Resolve(cache, id); }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException($"'{id.Value}' is not an object in this project; give the id of a compound rule.");
        }
        return resolved as IMoCompoundRule ?? throw new InvalidOperationException(
            $"'{id.Value}' is a {resolved?.ClassName ?? "missing object"}, not a compound rule.");
    }
}
