using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.WritingSystems;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the two operation kinds that change which writing systems are the project's vernacular ones and which is
/// first: adding one, and making one the default. Both target the project root. FieldWorks does the same two things in
/// its Writing Systems dialog (Add, then Move Up), and its parser reads only the first vernacular writing system
/// (<c>DefaultVernacularWritingSystem</c> is the first of the ordered <c>CurVernWss</c> list), so a project whose
/// script cannot be a phoneme code keeps the script as a second vernacular writing system and a converter fills a
/// phonemic first one (ADR 0014, ADR 0037).
/// </summary>
/// <remarks>
/// The closed <c>after</c> payloads are <c>{ "ws": tag, "name": text? }</c> and <c>{ "ws": tag }</c>. The writing
/// definition sits outside the unit of work, as <see cref="LangProjectWritingSystemOperationKinds.SetCharacterClass"/>
/// does, so undo does not remove a definition that was created; the lists of current vernacular writing systems are in
/// the unit of work and roll back with it. Both are saved with the project. Tags are canonical (<c>ta-latn</c> is
/// <c>ta-Latn</c>), so the receipt and every later comparison name the writing system the way LibLCM stores it.
/// </remarks>
public static class LangProjectVernacularWritingSystemOperationKinds
{
    public const string AddVernacular = "writingSystems/langProject/addVernacular";
    public const string SetDefaultVernacular = "writingSystems/langProject/setDefaultVernacular";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(AddVernacular);
        OperationKindRegistry.Register(SetDefaultVernacular);
        OperationHandlerRegistry.Register(AddVernacular, AddVernacularHandler.Instance);
        OperationHandlerRegistry.Register(SetDefaultVernacular, SetDefaultVernacularHandler.Instance);
        OperationSlotRegistry.Register(AddVernacular, operation => new OperationSlot(
            OperationSlotRegistry.Target(operation), SnapshotFields.LangProjectWritingSystemVernacular,
            VernacularWritingSystemPayload.ParseAdd(OperationSlotRegistry.After(operation), VernacularWritingSystemPayload.CaseNormalized).WritingSystem));
        OperationSlotRegistry.Register(SetDefaultVernacular, operation => new OperationSlot(
            OperationSlotRegistry.Target(operation), SnapshotFields.LangProjectWritingSystemDefaultVernacular, ""));
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payloads of the two vernacular writing-system operations.</summary>
public static class VernacularWritingSystemPayload
{
    /// <summary>Reads <c>{ "ws": tag, "name": text? }</c>; a blank tag or name is refused.</summary>
    public static (string WritingSystem, string? Name) ParseAdd(JsonElement after) => ParseAdd(after, Canonical);

    /// <summary>
    /// Reads the payload with <paramref name="normalize"/> as the tag's canonical form. The slot key passes
    /// <see cref="CaseNormalized"/>, which needs no SLDR, because a Draft is finalized in a process that has opened
    /// no project cache and so has not initialized SLDR.
    /// </summary>
    internal static (string WritingSystem, string? Name) ParseAdd(JsonElement after, Func<string, string> normalize)
    {
        var kind = LangProjectVernacularWritingSystemOperationKinds.AddVernacular;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["ws", "name"], kind);
        var tag = ClosedPayloadParsing.GetRequiredString(after, "ws", kind);
        if (string.IsNullOrWhiteSpace(tag) || tag != tag.Trim() || tag.Any(char.IsWhiteSpace))
            throw new ContractParseException($"'{kind}' operation 'after.ws' must be one language tag with no spaces.");
        tag = normalize(tag);
        string? name = null;
        if (after.TryGetProperty("name", out var value))
        {
            name = value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : null;
            if (string.IsNullOrEmpty(name))
                throw new ContractParseException($"'{kind}' operation 'after.name' must be a non-blank string when given.");
        }
        return (tag, name);
    }

    /// <summary>The canonical form of a valid language tag (<c>ta-latn</c> becomes <c>ta-Latn</c>); any other text unchanged.</summary>
    public static string Canonical(string tag) =>
        SIL.WritingSystems.IetfLanguageTag.IsValid(tag) ? SIL.WritingSystems.IetfLanguageTag.Canonicalize(tag) : tag;

    /// <summary>
    /// A valid tag in BCP 47 letter case (<c>ta-latn</c> becomes <c>ta-Latn</c>), with no SLDR lookup; any other text
    /// unchanged. Enough to tell two spellings of one tag apart from two tags.
    /// </summary>
    internal static string CaseNormalized(string tag)
    {
        if (!SIL.WritingSystems.IetfLanguageTag.IsValid(tag)) return tag;
        var parts = tag.Split('-');
        var privateUse = false;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (privateUse || i == 0) parts[i] = part.ToLowerInvariant();
            else if (part.Length == 1) { privateUse = true; parts[i] = part.ToLowerInvariant(); }
            else if (part.Length == 4 && part.All(char.IsLetter))
                parts[i] = char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant();
            else if (part.Length == 2 && part.All(char.IsLetter)) parts[i] = part.ToUpperInvariant();
            else parts[i] = part.ToLowerInvariant();
        }
        return string.Join('-', parts);
    }

    /// <summary>Reads <c>{ "ws": tag }</c>.</summary>
    public static string ParseDefault(JsonElement after)
    {
        var kind = LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["ws"], kind);
        var tag = ClosedPayloadParsing.GetRequiredString(after, "ws", kind);
        if (string.IsNullOrWhiteSpace(tag))
            throw new ContractParseException($"'{kind}' operation 'after.ws' must name a writing system.");
        return Canonical(tag.Trim());
    }
}

internal static class VernacularWritingSystems
{
    public static (CanonicalId Id, ILangProject Project) Project(LcmCache cache, OperationEnvelope operation, string kind)
    {
        var (id, project) = TargetResolution.Resolve<ILangProject>(cache, operation, kind);
        if (project.Guid != cache.LangProject.Guid)
            throw new InvalidOperationException($"'{kind}': a writing system is changed only in this project.");
        return (id, project);
    }

    /// <summary>The effect value for one tag: its position in the ordered current vernacular list, or <c>absent</c>.</summary>
    public static IReadOnlyDictionary<string, string> Position(LcmCache cache, string tag)
    {
        var current = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.ToList();
        var index = current.FindIndex(system => string.Equals(system.Id, tag, StringComparison.Ordinal));
        var known = cache.ServiceLocator.WritingSystems.VernacularWritingSystems
            .Any(system => string.Equals(system.Id, tag, StringComparison.Ordinal));
        var value = index >= 0 ? $"current@{index}" : known ? "listed" : "absent";
        return new Dictionary<string, string> { [tag] = value };
    }

    /// <summary>The first current vernacular writing system's tag, as the one default the effect records.</summary>
    public static IReadOnlyDictionary<string, string> Default(LcmCache cache) =>
        new Dictionary<string, string>
        {
            ["default"] = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.FirstOrDefault()?.Id ?? "",
        };
}

internal sealed class AddVernacularHandler : IOperationHandler
{
    private const string Kind = LangProjectVernacularWritingSystemOperationKinds.AddVernacular;
    internal static readonly AddVernacularHandler Instance = new();
    private AddVernacularHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (tag, name) = VernacularWritingSystemPayload.ParseAdd(operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var (id, _) = VernacularWritingSystems.Project(cache, operation, Kind);
        touchedTargets.Add(id);
        var before = VernacularWritingSystems.Position(cache, tag);
        Add(cache, tag, name);
        return new ExpectedEffect(id, SnapshotFields.LangProjectWritingSystemVernacular, before,
            VernacularWritingSystems.Position(cache, tag));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (tag, _) = VernacularWritingSystemPayload.ParseAdd(operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var (id, _) = VernacularWritingSystems.Project(cache, operation, Kind);
        var current = VernacularWritingSystems.Position(cache, tag);
        return new ExpectedEffect(id, SnapshotFields.LangProjectWritingSystemVernacular, current, current);
    }

    // Lists the tag last among the current ones; a name applies only to a new definition, a rename is refused.
    private static void Add(LcmCache cache, string tag, string? name)
    {
        var manager = cache.ServiceLocator.WritingSystemManager;
        if (manager.TryGet(tag, out var definition))
        {
            if (name is not null && !string.Equals(definition.Language.Name, name, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"'{Kind}': '{tag}' already exists as '{definition.Language.Name}'; a name is applied only when the " +
                    "writing system is created, and renaming one is not a Proposal operation.");
        }
        else
        {
            if (!SIL.WritingSystems.IetfLanguageTag.IsValid(tag))
                throw new InvalidOperationException($"'{Kind}': '{tag}' is not a valid language tag.");
            manager.GetOrSet(tag, out definition);
            if (name is not null && !string.Equals(definition.Language.Name, name, StringComparison.Ordinal))
                definition.Language = new SIL.WritingSystems.LanguageSubtag(definition.Language, name);
        }
        cache.LangProject.AddToCurrentVernacularWritingSystems(definition);
    }
}

internal sealed class SetDefaultVernacularHandler : IOperationHandler
{
    private const string Kind = LangProjectVernacularWritingSystemOperationKinds.SetDefaultVernacular;
    internal static readonly SetDefaultVernacularHandler Instance = new();
    private SetDefaultVernacularHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var tag = VernacularWritingSystemPayload.ParseDefault(operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var (id, _) = VernacularWritingSystems.Project(cache, operation, Kind);
        touchedTargets.Add(id);
        var before = VernacularWritingSystems.Default(cache);
        MoveFirst(cache, tag);
        return new ExpectedEffect(id, SnapshotFields.LangProjectWritingSystemDefaultVernacular, before,
            VernacularWritingSystems.Default(cache));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, _) = VernacularWritingSystems.Project(cache, operation, Kind);
        var current = VernacularWritingSystems.Default(cache);
        return new ExpectedEffect(id, SnapshotFields.LangProjectWritingSystemDefaultVernacular, current, current);
    }

    /// <summary>The named current vernacular writing system; any other is refused.</summary>
    internal static CoreWritingSystemDefinition Find(LcmCache cache, string tag) =>
        cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems
            .FirstOrDefault(system => string.Equals(system.Id, tag, StringComparison.Ordinal))
        ?? throw new InvalidOperationException(
            $"'{Kind}': '{tag}' is not one of this project's current vernacular writing systems; add it first.");

    private static void MoveFirst(LcmCache cache, string tag) =>
        cache.LangProject.DefaultVernacularWritingSystem = Find(cache, tag);
}
