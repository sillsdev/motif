using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the operation kinds that set or clear <c>CatalogSourceId</c> on a <c>PartOfSpeech</c>,
/// <c>FsFeatDefn</c> (including <c>FsClosedFeature</c> and <c>FsComplexFeature</c>),
/// <c>FsFeatStrucType</c>, or <c>FsSymFeatVal</c>.
/// </summary>
public static class CatalogSourceIdOperationKinds
{
    public const string Set = "grammar/catalogSourceId/set";
    public const string Clear = "grammar/catalogSourceId/clear";

    private static readonly string[] DeclaringClasses =
    [
        "PartOfSpeech",
        "FsFeatDefn",
        "FsFeatStrucType",
        "FsSymFeatVal",
    ];

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationKindRegistry.Register(Clear);
        OperationHandlerRegistry.Register(Set, CatalogSourceIdSetHandler.Instance,
            DeclaringClasses.Select(cls =>
                new FieldWriteCapability(cls, "CatalogSourceId", RecordWriteVerb.Set) { Payload = FieldWritePayload.Generic }).ToArray());
        OperationHandlerRegistry.Register(Clear, CatalogSourceIdClearHandler.Instance,
            DeclaringClasses.Select(cls =>
                new FieldWriteCapability(cls, "CatalogSourceId", RecordWriteVerb.Clear) { Payload = FieldWritePayload.Generic }).ToArray());
        OperationSlotRegistry.RegisterScalar(Set, SnapshotFields.CatalogSourceId);
        OperationSlotRegistry.RegisterScalar(Clear, SnapshotFields.CatalogSourceId);
    }
#pragma warning restore CA2255
}

/// <summary>A refusal for a CatalogSourceId edit, carrying a registered code.</summary>
public sealed class CatalogSourceIdRefusal : ProposalRefusalException
{
    internal CatalogSourceIdRefusal(string code, string message)
        : base(code, FailureReason.InvalidArgument, message, new Dictionary<string, string>()) { }
}

/// <summary>The closed <c>after</c> payloads of <see cref="CatalogSourceIdOperationKinds"/>.</summary>
public static class CatalogSourceIdPayload
{
    /// <summary>Reads <c>{ "value": "&lt;non-empty string&gt;" }</c>.</summary>
    public static string ParseSet(JsonElement after)
    {
        const string kind = CatalogSourceIdOperationKinds.Set;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["value"], kind);
        var value = ClosedPayloadParsing.GetRequiredString(after, "value", kind).Trim();
        if (value.Length == 0)
            throw new ContractParseException($"'{kind}' operation 'after.value' must be non-empty; use '{CatalogSourceIdOperationKinds.Clear}' to clear it.");
        return value;
    }

    /// <summary>Validates that <c>after</c>, when supplied, is an empty object <c>{}</c>.</summary>
    public static void ParseClear(JsonElement? after)
    {
        if (after is not { } element) return;
        const string kind = CatalogSourceIdOperationKinds.Clear;
        ClosedPayloadParsing.RequireObject(element, kind);
        ClosedPayloadParsing.RejectUnknownProperties(element, [], kind);
    }
}

/// <summary>Reads and writes <c>CatalogSourceId</c> on the four LibLCM declaring classes that expose it.</summary>
public static class CatalogSourceIdAccess
{
    /// <summary>True when <paramref name="obj"/> is a supported CatalogSourceId owner.</summary>
    public static bool IsSupported(ICmObject obj) =>
        obj is IPartOfSpeech or IFsFeatDefn or IFsFeatStrucType or IFsSymFeatVal;

    /// <summary>Resolves <paramref name="target"/> and verifies it is a valid supported object.</summary>
    public static ICmObject Resolve(LcmCache cache, CanonicalId target, string constructName)
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(target.ToGuid(), out var found) ||
            found is null || !found.IsValidObject)
            throw new CatalogSourceIdRefusal(RefusalCodes.CatalogSourceIdInvalidTarget,
                $"'{constructName}': no object with id '{target.Value}' exists in this project.");
        if (!IsSupported(found))
            throw new CatalogSourceIdRefusal(RefusalCodes.CatalogSourceIdInvalidTarget,
                $"'{constructName}': object '{target.Value}' is a '{found.ClassName}', which does not support CatalogSourceId. " +
                "Supported classes are PartOfSpeech, FsComplexFeature, FsClosedFeature, FsFeatStrucType, and FsSymFeatVal.");
        return found;
    }

    /// <summary>Reads the current <c>CatalogSourceId</c>, or <see cref="string.Empty"/> when unset.</summary>
    public static string Read(ICmObject target) => target switch
    {
        IPartOfSpeech pos => pos.CatalogSourceId ?? string.Empty,
        IFsFeatDefn feat => feat.CatalogSourceId ?? string.Empty,
        IFsFeatStrucType type => type.CatalogSourceId ?? string.Empty,
        IFsSymFeatVal val => val.CatalogSourceId ?? string.Empty,
        _ => throw new CatalogSourceIdRefusal(RefusalCodes.CatalogSourceIdInvalidTarget,
            $"Object '{CanonicalId.FromGuid(target.Guid).Value}' is a '{target.ClassName}', which does not support CatalogSourceId."),
    };

    /// <summary>Sets or clears <c>CatalogSourceId</c> on <paramref name="target"/>.</summary>
    public static void Write(ICmObject target, string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        switch (target)
        {
            case IPartOfSpeech pos:
                pos.CatalogSourceId = normalized;
                break;
            case IFsFeatDefn feat:
                feat.CatalogSourceId = normalized;
                break;
            case IFsFeatStrucType type:
                type.CatalogSourceId = normalized;
                break;
            case IFsSymFeatVal val:
                val.CatalogSourceId = normalized;
                break;
            default:
                throw new CatalogSourceIdRefusal(RefusalCodes.CatalogSourceIdInvalidTarget,
                    $"Object '{CanonicalId.FromGuid(target.Guid).Value}' is a '{target.ClassName}', which does not support CatalogSourceId.");
        }
    }

    internal static IReadOnlyDictionary<string, string> Alternatives(string? value)
    {
        var alternatives = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(value)) alternatives["catalogSourceId"] = value;
        return alternatives;
    }
}

internal sealed class CatalogSourceIdSetHandler : IOperationHandler
{
    private const string Kind = CatalogSourceIdOperationKinds.Set;
    internal static readonly CatalogSourceIdSetHandler Instance = new();
    private CatalogSourceIdSetHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        var desired = CatalogSourceIdPayload.ParseSet(after);
        var id = operation.Target ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'target'.");
        var target = CatalogSourceIdAccess.Resolve(cache, id, Kind);
        touchedTargets.Add(id);

        var before = CatalogSourceIdAccess.Alternatives(CatalogSourceIdAccess.Read(target));
        CatalogSourceIdAccess.Write(target, desired);
        var afterValue = CatalogSourceIdAccess.Alternatives(CatalogSourceIdAccess.Read(target));
        return new ExpectedEffect(id, SnapshotFields.CatalogSourceId, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var id = operation.Target ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'target'.");
        var target = CatalogSourceIdAccess.Resolve(cache, id, Kind);
        var current = CatalogSourceIdAccess.Alternatives(CatalogSourceIdAccess.Read(target));
        return new ExpectedEffect(id, SnapshotFields.CatalogSourceId, current, current);
    }
}

internal sealed class CatalogSourceIdClearHandler : IOperationHandler
{
    private const string Kind = CatalogSourceIdOperationKinds.Clear;
    internal static readonly CatalogSourceIdClearHandler Instance = new();
    private CatalogSourceIdClearHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        CatalogSourceIdPayload.ParseClear(operation.After);
        var id = operation.Target ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'target'.");
        var target = CatalogSourceIdAccess.Resolve(cache, id, Kind);
        touchedTargets.Add(id);

        var before = CatalogSourceIdAccess.Alternatives(CatalogSourceIdAccess.Read(target));
        CatalogSourceIdAccess.Write(target, null);
        var afterValue = CatalogSourceIdAccess.Alternatives(CatalogSourceIdAccess.Read(target));
        return new ExpectedEffect(id, SnapshotFields.CatalogSourceId, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var id = operation.Target ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'target'.");
        var target = CatalogSourceIdAccess.Resolve(cache, id, Kind);
        var current = CatalogSourceIdAccess.Alternatives(CatalogSourceIdAccess.Read(target));
        return new ExpectedEffect(id, SnapshotFields.CatalogSourceId, current, current);
    }
}
