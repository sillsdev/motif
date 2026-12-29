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

/// <summary>How many stems a word may hold, and the value the project must hold now.</summary>
/// <param name="MaxRoots">The count to set, <see cref="MaxRootsParserParameters.Min"/> to <see cref="MaxRootsParserParameters.Max"/>.</param>
/// <param name="CheckExpected">Whether the intent states what the project holds now.</param>
/// <param name="ExpectedMaxRoots">The stored count the intent states; null states that the project sets none.</param>
public sealed record SetMaxRootsIntent(int MaxRoots, bool CheckExpected = false, int? ExpectedMaxRoots = null);

/// <summary>Parses the closed JSON intent for setting the stem count.</summary>
public static class SetMaxRootsIntentParser
{
    private const string ConstructName = "SetMaxRoots";

    /// <summary>Reads the required maxRoots and the optional expectedMaxRoots, where null means no setting; any other property is refused.</summary>
    public static SetMaxRootsIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "expectedMaxRoots", "maxRoots");
        var check = authored.TryGetProperty("expectedMaxRoots", out var expected);
        return new SetMaxRootsIntent(
            Integer(authored, "maxRoots"),
            check,
            check && expected.ValueKind != JsonValueKind.Null ? Integer(authored, "expectedMaxRoots") : null);
    }

    private static int Integer(JsonElement authored, string propertyName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var number))
            throw new ContractParseException($"'{ConstructName}': '{propertyName}' is required and must be an integer.");
        return number;
    }
}

/// <summary>Builds the operation that sets HC/MaxRoots, or none when the parser already reads that many stems.</summary>
public static class SetMaxRootsComposer
{
    private const string ConstructName = "SetMaxRoots";
    private const string Rationale =
        "Authored by the SetMaxRoots composer: the parser reads at most this many stems in one word, two unless the " +
        "project says otherwise, so a language with longer compounds needs a higher count.";

    /// <summary>Builds the one write for the project's morphology data, or nothing when it would change no parse.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetMaxRootsIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);

        MaxRootsParserParameters.RequireCount(intent.MaxRoots);
        var morphData = cache.LangProject.MorphologicalDataOA;
        int? current;
        try
        {
            AffixMaxAppsParserParameters.RequireRoot(morphData.ParserParameters);
            current = MaxRootsParserParameters.Read(morphData.ParserParameters);
        }
        catch (System.Xml.XmlException error)
        {
            throw BrokenParserSettings.Refusal(ConstructName, error);
        }
        catch (FormatException error)
        {
            throw new InvalidOperationException(
                $"'{ConstructName}': the project's MaxRoots is not a whole number, which FieldWorks cannot read either ({error.Message}); fix it in FieldWorks first.");
        }
        if (intent.CheckExpected && current != intent.ExpectedMaxRoots)
            throw new MaxRootsRefusal(RefusalCodes.MaxRootsStale,
                $"'{ConstructName}': the project has maxRoots={Text(current)}; the intent expected maxRoots={Text(intent.ExpectedMaxRoots)}.");
        if ((current ?? MaxRootsParserParameters.Default) == intent.MaxRoots) return [];

        return [new OperationEnvelope(
            operationId: CanonicalId.Mint(),
            kind: MoMorphDataMaxRootsOperationKinds.Set,
            target: CanonicalId.FromGuid(morphData.Guid),
            after: JsonSerializer.SerializeToElement(new { value = intent.MaxRoots }),
            rationale: Rationale)];
    }

    private static string Text(int? count) => count?.ToString(CultureInfo.InvariantCulture) ?? "null";
}
