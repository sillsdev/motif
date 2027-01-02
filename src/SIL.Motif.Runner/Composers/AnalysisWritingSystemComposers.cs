using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>A writing system to add to the project's analysis writing systems.</summary>
/// <param name="WritingSystem">The language tag, such as <c>fr</c> or <c>en-x-uniq</c>.</param>
/// <param name="Name">The language name to give a new writing system, or null to keep the registry's own.</param>
public sealed record AddAnalysisWritingSystemIntent(string WritingSystem, string? Name);

/// <summary>Parses the closed JSON intent of the analysis writing-system composer.</summary>
public static class AnalysisWritingSystemIntentParser
{
    /// <summary>Reads <c>ws</c> and the optional <c>name</c>.</summary>
    public static AddAnalysisWritingSystemIntent ParseAdd(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "AddAnalysisWritingSystem", "ws", "name");
        var (tag, name) = AnalysisWritingSystemPayload.ParseAdd(authored);
        return new AddAnalysisWritingSystemIntent(tag, name);
    }
}

/// <summary>Builds the one operation that adds an analysis writing system, as FieldWorks' Writing Systems dialog does.</summary>
public static class AddAnalysisWritingSystemComposer
{
    private const string Rationale =
        "Authored by the AddAnalysisWritingSystem composer: FieldWorks adds an analysis writing system through Writing Systems, " +
        "Add, leaving the vernacular writing systems and the default analysis writing system untouched.";

    /// <summary>Builds the one write for the project's root.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, AddAnalysisWritingSystemIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var after = intent.Name is null
            ? JsonSerializer.SerializeToElement(new { ws = intent.WritingSystem })
            : JsonSerializer.SerializeToElement(new { ws = intent.WritingSystem, name = intent.Name });
        var (tag, name) = AnalysisWritingSystemPayload.ParseAdd(after);
        var manager = cache.ServiceLocator.WritingSystemManager;
        if (manager.TryGet(tag, out var existing))
        {
            if (name is not null && !string.Equals(existing.Language.Name, name, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"'{LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis}': '{tag}' already exists as " +
                    $"'{existing.Language.Name}'; a name is applied only when the writing system is created, and " +
                    "renaming one is not a Proposal operation.");
        }
        else if (!SIL.WritingSystems.IetfLanguageTag.IsValid(tag))
        {
            throw new InvalidOperationException(
                $"'{LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis}': '{tag}' is not a valid language tag.");
        }
        return [new OperationEnvelope(CanonicalId.Mint(), LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis,
            target: CanonicalId.FromGuid(cache.LangProject.Guid), after: after, rationale: Rationale)];
    }
}
