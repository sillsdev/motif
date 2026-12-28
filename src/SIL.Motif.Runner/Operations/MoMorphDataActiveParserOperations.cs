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

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the operation kind that sets the project's active parser, the <c>ActiveParser</c> element directly under the
/// <c>ParserParameters</c> root that LibLCM exposes as <c>IMoMorphData.ActiveParser</c>. FieldWorks reads it to choose
/// between the XAmple and HermitCrab engines; a project that never set it runs XAmple.
/// </summary>
public static class MoMorphDataActiveParserOperationKinds
{
    public const string Set = "grammar/moMorphData/setActiveParser";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationHandlerRegistry.Register(Set, MoMorphDataActiveParserHandler.Instance,
            new FieldWriteCapability("MoMorphData", "ActiveParser", RecordWriteVerb.Set) { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.RegisterScalar(Set, SnapshotFields.MoMorphDataActiveParser);
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload <c>{ "value": "XAmple"|"HC" }</c> of the set operation.</summary>
public static class MoMorphDataActiveParserPayload
{
    public static string Parse(JsonElement after)
    {
        var kind = MoMorphDataActiveParserOperationKinds.Set;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["value"], kind);
        var value = ClosedPayloadParsing.GetRequiredString(after, "value", kind);
        if (!ActiveParserParameters.IsKnown(value))
            throw new InvalidOperationException(
                $"Operation kind '{kind}': 'value' must be '{ActiveParserParameters.XAmple}' or '{ActiveParserParameters.HermitCrab}', the only parsers FieldWorks runs.");
        return value;
    }
}

/// <summary>
/// Reads and edits the one <c>ActiveParser</c> element of ParserParameters. Every other element, attribute and text in
/// the XML is kept; a missing element is appended to the root.
/// </summary>
public static class ActiveParserParameters
{
    /// <summary>The XAmple engine's name as FieldWorks stores it, and the value it assumes when none is stored.</summary>
    public const string XAmple = "XAmple";

    /// <summary>The HermitCrab engine's name as FieldWorks stores it.</summary>
    public const string HermitCrab = "HC";

    private const string Element = "ActiveParser";

    /// <summary>True for the two names FieldWorks's parser worker accepts.</summary>
    public static bool IsKnown(string value) => value is XAmple or HermitCrab;

    /// <summary>The stored name, or <see cref="XAmple"/> when the XML is empty or has no ActiveParser element, as LibLCM reads it. Throws <see cref="System.Xml.XmlException"/> on malformed XML.</summary>
    public static string Read(string? parserParameters)
    {
        if (string.IsNullOrWhiteSpace(parserParameters)) return XAmple;
        return Named(XElement.Parse(parserParameters)) ?? XAmple;
    }

    /// <summary>
    /// The name the XML holds, null when it names none. False, without throwing, when the text is not a
    /// ParserParameters document, so nothing can safely be read from it or written to it.
    /// </summary>
    public static bool TryReadStored(string? parserParameters, out string? stored)
    {
        stored = null;
        if (string.IsNullOrWhiteSpace(parserParameters)) return true;
        try
        {
            var root = XElement.Parse(parserParameters);
            stored = Named(root);
            return root.Name.LocalName == "ParserParameters";
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static string? Named(XElement root) =>
        root.Name.LocalName == "ParserParameters" && root.Element(Element) is { } element &&
        !string.IsNullOrWhiteSpace(element.Value) ? element.Value : null;

    /// <summary>The XML with the parser set to <paramref name="value"/>, unchanged byte for byte when the element already holds it.</summary>
    public static string Write(string? parserParameters, string value)
    {
        if (string.IsNullOrWhiteSpace(parserParameters))
            return Serialize(new XElement("ParserParameters", new XElement(Element, value)));
        var root = XElement.Parse(parserParameters, LoadOptions.PreserveWhitespace);
        var element = root.Element(Element);
        if (element is not null && element.Value == value) return parserParameters;
        if (element is null) root.Add(new XElement(Element, value));
        else element.Value = value;
        return Serialize(root);
    }

    // Keeps newlines as read, as FieldWorks' XmlDocument.OuterXml does.
    private static string Serialize(XElement root)
    {
        var text = new StringWriter();
        var settings = new XmlWriterSettings { OmitXmlDeclaration = true, Indent = false, NewLineHandling = NewLineHandling.None };
        using (var writer = XmlWriter.Create(text, settings)) root.Save(writer);
        return text.ToString();
    }
}

internal sealed class MoMorphDataActiveParserHandler : IOperationHandler
{
    private const string Kind = MoMorphDataActiveParserOperationKinds.Set;
    internal static readonly MoMorphDataActiveParserHandler Instance = new();
    private MoMorphDataActiveParserHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        var desired = MoMorphDataActiveParserPayload.Parse(after);
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        touchedTargets.Add(id);

        var before = Alternatives(ActiveParserParameters.Read(morphData.ParserParameters));
        morphData.ParserParameters = ActiveParserParameters.Write(morphData.ParserParameters, desired);
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataActiveParser, before, Alternatives(morphData.ActiveParser));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, morphData) = TargetResolution.Resolve<IMoMorphData>(cache, operation, Kind);
        var current = Alternatives(ActiveParserParameters.Read(morphData.ParserParameters));
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataActiveParser, current, current);
    }

    private static IReadOnlyDictionary<string, string> Alternatives(string value) =>
        new Dictionary<string, string> { ["value"] = value };
}
