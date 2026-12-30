using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>How many extra times a deletion rule may reapply, and the value the project must hold now.</summary>
/// <param name="DelReapps">The count to set, <see cref="DelReappsParserParameters.Min"/> to <see cref="DelReappsParserParameters.Max"/>.</param>
/// <param name="CheckExpected">Whether the intent states what the project holds now.</param>
/// <param name="ExpectedDelReapps">The stored count the intent states; null states that the project sets none.</param>
public sealed record SetDelReappsIntent(int DelReapps, bool CheckExpected = false, int? ExpectedDelReapps = null);

/// <summary>Parses the closed JSON intent for setting the deletion-reapplication count.</summary>
public static class SetDelReappsIntentParser
{
    private const string ConstructName = "SetDelReapps";

    /// <summary>Reads the required delReapps and the optional expectedDelReapps, where null means no setting; any other property is refused.</summary>
    public static SetDelReappsIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "expectedDelReapps", "delReapps");
        var check = authored.TryGetProperty("expectedDelReapps", out var expected);
        return new SetDelReappsIntent(
            Integer(authored, "delReapps"),
            check,
            check && expected.ValueKind != JsonValueKind.Null ? Integer(authored, "expectedDelReapps") : null);
    }

    private static int Integer(JsonElement authored, string propertyName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var number))
            throw new ContractParseException($"'{ConstructName}': '{propertyName}' is required and must be an integer.");
        return number;
    }
}

/// <summary>Builds the operation that sets HC/DelReapps, or none when the parser already uses that count.</summary>
public static class SetDelReappsComposer
{
    private const string ConstructName = "SetDelReapps";
    private const string Rationale =
        "Authored by the SetDelReapps composer: HermitCrab allows a deletion rule to reapply this many extra times " +
        "(0 by default), so rules that must delete multiple matching segments in one word need a higher count.";

    /// <summary>Builds the one write for the project's morphology data, or nothing when it would change no parse.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetDelReappsIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);

        DelReappsParserParameters.RequireCount(intent.DelReapps);
        var morphData = cache.LangProject.MorphologicalDataOA;
        int? current;
        try
        {
            AffixMaxAppsParserParameters.RequireRoot(morphData.ParserParameters);
            current = DelReappsParserParameters.Read(morphData.ParserParameters);
        }
        catch (System.Xml.XmlException error)
        {
            throw BrokenParserSettings.Refusal(ConstructName, error);
        }
        catch (FormatException error)
        {
            throw new InvalidOperationException(
                $"'{ConstructName}': the project's DelReapps is not a whole number, which FieldWorks cannot read either ({error.Message}); fix it in FieldWorks first.");
        }
        if (intent.CheckExpected && current != intent.ExpectedDelReapps)
            throw new DelReappsRefusal(RefusalCodes.DelReappsStale,
                $"'{ConstructName}': the project has delReapps={Text(current)}; the intent expected delReapps={Text(intent.ExpectedDelReapps)}.");
        if ((current ?? DelReappsParserParameters.Default) == intent.DelReapps) return [];

        return [new OperationEnvelope(
            operationId: CanonicalId.Mint(),
            kind: MoMorphDataDelReappsOperationKinds.Set,
            target: CanonicalId.FromGuid(morphData.Guid),
            after: JsonSerializer.SerializeToElement(new { value = intent.DelReapps }),
            rationale: Rationale)];
    }

    private static string Text(int? count) => count?.ToString(CultureInfo.InvariantCulture) ?? "null";
}
