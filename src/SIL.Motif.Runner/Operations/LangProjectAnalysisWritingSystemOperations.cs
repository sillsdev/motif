using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the operation kind that adds a writing system to the project's analysis writing systems. It targets the
/// project root and follows the same shape and save boundary as
/// <see cref="LangProjectVernacularWritingSystemOperationKinds.AddVernacular"/> (ADR 0014).
/// </summary>
/// <remarks>
/// The closed <c>after</c> payload is <c>{ "ws": tag, "name": text? }</c>. The writing-system definition sits outside
/// the unit of work, so undo does not remove a created definition; the analysis writing-system lists are inside the
/// unit of work and roll back with it. Tags are canonical (<c>fr-fr</c> is <c>fr-FR</c>).
/// </remarks>
public static class LangProjectAnalysisWritingSystemOperationKinds
{
    public const string AddAnalysis = "writingSystems/langProject/addAnalysis";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(AddAnalysis);
        OperationHandlerRegistry.Register(AddAnalysis, AddAnalysisHandler.Instance);
        OperationSlotRegistry.Register(AddAnalysis, operation => new OperationSlot(
            OperationSlotRegistry.Target(operation), SnapshotFields.LangProjectWritingSystemAnalysis,
            AnalysisWritingSystemPayload.ParseAdd(OperationSlotRegistry.After(operation)).WritingSystem));
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload of the analysis writing-system add operation.</summary>
public static class AnalysisWritingSystemPayload
{
    /// <summary>Reads <c>{ "ws": tag, "name": text? }</c>; a blank or spaced tag or blank name is refused.</summary>
    public static (string WritingSystem, string? Name) ParseAdd(JsonElement after) =>
        VernacularWritingSystemPayload.ParseAdd(after, LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis);
}

internal static class AnalysisWritingSystems
{
    /// <summary>The effect value for one tag: its position in the ordered current analysis list, or <c>absent</c>.</summary>
    public static IReadOnlyDictionary<string, string> Position(LcmCache cache, string tag)
    {
        var current = cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems.ToList();
        var index = current.FindIndex(system => string.Equals(system.Id, tag, StringComparison.Ordinal));
        var known = cache.ServiceLocator.WritingSystems.AnalysisWritingSystems
            .Any(system => string.Equals(system.Id, tag, StringComparison.Ordinal));
        var value = index >= 0 ? $"current@{index}" : known ? "listed" : "absent";
        return new Dictionary<string, string> { [tag] = value };
    }
}

internal sealed class AddAnalysisHandler : IOperationHandler
{
    private const string Kind = LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis;
    internal static readonly AddAnalysisHandler Instance = new();
    private AddAnalysisHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (tag, name) = AnalysisWritingSystemPayload.ParseAdd(operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var (id, _) = VernacularWritingSystems.Project(cache, operation, Kind);
        touchedTargets.Add(id);
        var before = AnalysisWritingSystems.Position(cache, tag);
        var definition = VernacularWritingSystems.EnsureDefinition(cache, tag, name, Kind);
        if (!cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems
            .Any(system => string.Equals(system.Id, definition.Id, StringComparison.Ordinal)))
            cache.ServiceLocator.WritingSystems.AddToCurrentAnalysisWritingSystems(definition);
        return new ExpectedEffect(id, SnapshotFields.LangProjectWritingSystemAnalysis, before,
            AnalysisWritingSystems.Position(cache, tag));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (tag, _) = AnalysisWritingSystemPayload.ParseAdd(operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var (id, _) = VernacularWritingSystems.Project(cache, operation, Kind);
        var current = AnalysisWritingSystems.Position(cache, tag);
        return new ExpectedEffect(id, SnapshotFields.LangProjectWritingSystemAnalysis, current, current);
    }
}
