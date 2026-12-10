using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Which parser engine FieldWorks is to run for the project, and the one the project must hold now.</summary>
/// <param name="ExpectedActiveParser">The parser as the project holds it when the Draft is composed: XAmple or HC.</param>
/// <param name="ActiveParser">The parser FieldWorks is to run: XAmple or HC.</param>
public sealed record SetActiveParserIntent(string? ExpectedActiveParser, string ActiveParser);

/// <summary>Parses the closed JSON intent for choosing the project's active parser.</summary>
public static class SetActiveParserIntentParser
{
    private const string ConstructName = "SetActiveParser";

    /// <summary>Reads the required activeParser and the optional expectedActiveParser, each exactly XAmple or HC; any other property is refused.</summary>
    public static SetActiveParserIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "expectedActiveParser", "activeParser");
        var expected = authored.TryGetProperty("expectedActiveParser", out var value) && value.ValueKind != JsonValueKind.Null
            ? Parser(authored, "expectedActiveParser") : null;
        return new SetActiveParserIntent(expected, Parser(authored, "activeParser"));
    }

    private static string Parser(JsonElement authored, string propertyName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String ||
            !ActiveParserParameters.IsKnown(value.GetString()!))
            throw new ContractParseException(
                $"'{ConstructName}': '{propertyName}' is required and must be '{ActiveParserParameters.XAmple}' or '{ActiveParserParameters.HermitCrab}'.");
        return value.GetString()!;
    }
}

/// <summary>Builds one operation that sets the active parser in the project's ParserParameters without changing the cache.</summary>
public static class SetActiveParserComposer
{
    private const string ConstructName = "SetActiveParser";
    private const string Rationale =
        "Authored by the SetActiveParser composer: FieldWorks runs the parser the project names as active, " +
        "so a project built for one engine is switched to the other here.";

    /// <summary>Builds the one write for the project's morphology data.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetActiveParserIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);

        var morphData = cache.LangProject.MorphologicalDataOA;
        string current;
        try { current = ActiveParserParameters.Read(morphData.ParserParameters); }
        catch (System.Xml.XmlException error)
        {
            throw new InvalidOperationException(
                $"'{ConstructName}': the project's ParserParameters is not well-formed XML ({error.Message}); fix it in FieldWorks first.");
        }
        if (intent.ExpectedActiveParser is { } expected && current != expected)
            throw new InvalidOperationException(
                $"'{ConstructName}': the project has ActiveParser={current}; " +
                $"the intent expected ActiveParser={expected}.");

        return [new OperationEnvelope(
            operationId: CanonicalId.Mint(),
            kind: MoMorphDataActiveParserOperationKinds.Set,
            target: CanonicalId.FromGuid(morphData.Guid),
            after: JsonSerializer.SerializeToElement(new { value = intent.ActiveParser }),
            rationale: Rationale)];
    }
}
