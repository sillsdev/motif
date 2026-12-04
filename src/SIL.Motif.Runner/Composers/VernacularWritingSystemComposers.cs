using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>A writing system to add to the project's vernacular writing systems.</summary>
/// <param name="WritingSystem">The language tag, such as <c>ta-Latn</c>.</param>
/// <param name="Name">The language name to give a new writing system, or null to keep the registry's own.</param>
public sealed record AddVernacularWritingSystemIntent(string WritingSystem, string? Name);

/// <summary>The writing system to make the project's default vernacular, the one FieldWorks' parser reads.</summary>
/// <param name="WritingSystem">The language tag of a current vernacular writing system.</param>
public sealed record SetDefaultVernacularIntent(string WritingSystem);

/// <summary>Parses the closed JSON intents of the two vernacular writing-system composers.</summary>
public static class VernacularWritingSystemIntentParser
{
    /// <summary>Reads <c>ws</c> and the optional <c>name</c>.</summary>
    public static AddVernacularWritingSystemIntent ParseAdd(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "AddVernacularWritingSystem", "ws", "name");
        var (tag, name) = VernacularWritingSystemPayload.ParseAdd(authored);
        return new AddVernacularWritingSystemIntent(tag, name);
    }

    /// <summary>Reads <c>ws</c>.</summary>
    public static SetDefaultVernacularIntent ParseDefault(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "SetDefaultVernacular", "ws");
        return new SetDefaultVernacularIntent(VernacularWritingSystemPayload.ParseDefault(authored));
    }
}

/// <summary>Builds the one operation that adds a vernacular writing system, as FieldWorks' Writing Systems dialog does.</summary>
public static class AddVernacularWritingSystemComposer
{
    private const string Rationale =
        "Authored by the AddVernacularWritingSystem composer: FieldWorks adds a vernacular writing system through Writing Systems, " +
        "Add; a script that cannot be a phoneme code is kept beside a phonemic writing system a converter fills (ADR 0037).";

    /// <summary>Builds the one write for the project's root.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, AddVernacularWritingSystemIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var after = intent.Name is null
            ? JsonSerializer.SerializeToElement(new { ws = intent.WritingSystem })
            : JsonSerializer.SerializeToElement(new { ws = intent.WritingSystem, name = intent.Name });
        VernacularWritingSystemPayload.ParseAdd(after);
        return [new OperationEnvelope(CanonicalId.Mint(), LangProjectVernacularWritingSystemOperationKinds.AddVernacular,
            target: CanonicalId.FromGuid(cache.LangProject.Guid), after: after, rationale: Rationale)];
    }
}

/// <summary>Builds the one operation that makes a current vernacular writing system the default.</summary>
public static class SetDefaultVernacularComposer
{
    private const string Rationale =
        "Authored by the SetDefaultVernacular composer: FieldWorks' parser reads the first current vernacular writing system, " +
        "so ordering it first is how a phonemic writing system becomes the one the grammar sees (ADR 0037).";

    /// <summary>
    /// Builds the one write, refusing a writing system that is not a current vernacular one unless an earlier step adds it,
    /// and one whose phoneme codes would stop the parser (<see cref="SetDefaultVernacularPreflight"/>).
    /// </summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetDefaultVernacularIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var after = JsonSerializer.SerializeToElement(new { ws = intent.WritingSystem });
        VernacularWritingSystemPayload.ParseDefault(after);
        SetDefaultVernacularPreflight.Require(cache, intent.WritingSystem);
        return [new OperationEnvelope(CanonicalId.Mint(), LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular,
            target: CanonicalId.FromGuid(cache.LangProject.Guid), after: after, rationale: Rationale)];
    }
}
