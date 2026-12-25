using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the hand-written operation kinds that create an irregularly inflected variant type and manage its <c>InflFeats</c>.</summary>
public static class LexEntryInflTypeOperationKinds
{
    public const string Create = "lexical/lexEntryInflType/create";
    public const string CreateInflFeats = "lexical/lexEntryInflType/createInflFeats";
    public const string DeleteInflFeats = "lexical/lexEntryInflType/deleteInflFeats";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationKindRegistry.Register(CreateInflFeats);
        OperationKindRegistry.Register(DeleteInflFeats);

        OperationHandlerRegistry.Register(Create, LexEntryInflTypeCreateHandler.Instance);
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.LexEntryTypeMembers, false);

        OperationHandlerRegistry.Register(CreateInflFeats, LexEntryInflTypeInflFeatsCreateHandler.Instance,
            new FieldWriteCapability("LexEntryInflType", "InflFeats", RecordWriteVerb.AddObject)
            { Payload = FieldWritePayload.Generic, ChildClasses = ["FsFeatStruc"] });
        OperationSlotRegistry.RegisterOwningCreate(CreateInflFeats, SnapshotFields.LexEntryInflTypeInflFeats, true);

        OperationHandlerRegistry.Register(DeleteInflFeats, LexEntryInflTypeInflFeatsDeleteHandler.Instance,
            new FieldWriteCapability("LexEntryInflType", "InflFeats", RecordWriteVerb.RemoveObject)
            { Payload = FieldWritePayload.Generic, ChildClasses = ["FsFeatStruc"] });
        OperationSlotRegistry.RegisterScalar(DeleteInflFeats, SnapshotFields.LexEntryInflTypeInflFeats);
    }
#pragma warning restore CA2255
}

/// <summary>Closed <c>{}</c> payload shared by <c>lexical/lexEntryInflType/*</c> create/delete kinds.</summary>
public static class LexEntryInflTypeEmptyPayload
{
    private static readonly string[] AllowedProperties = [];

    /// <summary>Accepts only an empty JSON object.</summary>
    public static void Parse(JsonElement after, string kind)
    {
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, AllowedProperties, kind);
    }
}

internal sealed class LexEntryInflTypeCreateHandler : IOperationHandler
{
    private const string Kind = LexEntryInflTypeOperationKinds.Create;
    internal static readonly LexEntryInflTypeCreateHandler Instance = new();
    private LexEntryInflTypeCreateHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}': storage GUID overrides are not supported for this create.");
        if (operation.Placement is not null)
            throw new InvalidOperationException($"'{Kind}': placement applies only to a sequence.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'entityId'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException($"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        LexEntryInflTypeEmptyPayload.Parse(after, Kind);

        var (ownerId, owner, members) = ResolveOwner(cache, operation);
        touchedTargets.Add(ownerId);
        CreateIdentity.RequireFresh(cache, entityId, Kind, "LexEntryInflType");

        var before = ReadMembers(members);
        var created = cache.ServiceLocator.GetInstance<ILexEntryInflTypeFactory>().Create(entityId.ToGuid());
        members.Add(created);
        if (created.Guid != entityId.ToGuid() || created.Owner?.Guid != owner.Guid)
            throw new InvalidOperationException("LexEntryInflType creation did not preserve its authored identity and owner.");
        return new ExpectedEffect(ownerId, SnapshotFields.LexEntryTypeMembers, before, ReadMembers(members));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var entityId = operation.EntityId ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'entityId'.");
        var (ownerId, _, members) = ResolveOwner(cache, operation);
        var current = new Dictionary<string, string>(ReadMembers(members), StringComparer.Ordinal);
        CreateIdentity.AddCollision(cache, entityId, null, current);
        return new ExpectedEffect(ownerId, SnapshotFields.LexEntryTypeMembers, current, current);
    }

    private static (CanonicalId Id, ICmObject Owner, ILcmOwningSequence<ICmPossibility> Members) ResolveOwner(
        LcmCache cache, OperationEnvelope operation)
    {
        var (id, owner) = TargetResolution.Resolve<ICmObject>(cache, operation, Kind);
        var list = cache.LangProject.LexDbOA?.VariantEntryTypesOA ??
            throw new InvalidOperationException($"'{Kind}': the project has no Variant Entry Types list.");
        if (owner is ICmPossibilityList targetList && targetList.Guid == list.Guid)
            return (id, list, list.PossibilitiesOS);
        if (owner is ILexEntryType parentType && IsUnder(parentType, list))
            return (id, parentType, parentType.SubPossibilitiesOS);
        throw new InvalidOperationException(
            $"'{Kind}': target '{id.Value}' must be the project's Variant Entry Types list or a variant type inside it.");
    }

    internal static bool IsUnder(ICmObject item, ICmPossibilityList list)
    {
        ICmObject? current = item;
        while (current is not null)
        {
            if (current.Guid == list.Guid) return true;
            current = current.Owner;
        }
        return false;
    }

    private static IReadOnlyDictionary<string, string> ReadMembers(ILcmOwningSequence<ICmPossibility> members)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < members.Count; i++)
            result[i.ToString(CultureInfo.InvariantCulture)] = CanonicalId.FromGuid(members[i].Guid).Value;
        return result;
    }
}

internal sealed class LexEntryInflTypeInflFeatsCreateHandler : IOperationHandler
{
    private const string Kind = LexEntryInflTypeOperationKinds.CreateInflFeats;
    internal static readonly LexEntryInflTypeInflFeatsCreateHandler Instance = new();
    private LexEntryInflTypeInflFeatsCreateHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}': storage GUID overrides are not supported for this create.");
        if (operation.Placement is not null)
            throw new InvalidOperationException($"'{Kind}': placement applies only to a sequence.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'entityId'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException($"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        LexEntryInflTypeEmptyPayload.Parse(after, Kind);

        var (id, inflType) = TargetResolution.Resolve<ILexEntryInflType>(cache, operation, Kind);
        if (inflType.InflFeatsOA is not null)
            throw new InvalidOperationException(
                $"'{Kind}': the inflection features slot of variant type '{inflType.Guid}' is occupied; creation cannot replace it.");
        touchedTargets.Add(id);
        CreateIdentity.RequireFresh(cache, entityId, Kind, "FsFeatStruc");

        var before = ReferenceFieldSnapshotting.ReadAlternatives(inflType.InflFeatsOA);
        var created = cache.ServiceLocator.GetInstance<IFsFeatStrucFactory>().Create(entityId.ToGuid());
        inflType.InflFeatsOA = created;
        if (created.Guid != entityId.ToGuid() || created.Owner?.Guid != inflType.Guid)
            throw new InvalidOperationException("Variant type InflFeats creation did not preserve its authored identity and owner.");
        return new ExpectedEffect(id, SnapshotFields.LexEntryInflTypeInflFeats, before,
            ReferenceFieldSnapshotting.ReadAlternatives(inflType.InflFeatsOA));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var entityId = operation.EntityId ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'entityId'.");
        var (id, inflType) = TargetResolution.Resolve<ILexEntryInflType>(cache, operation, Kind);
        var current = new Dictionary<string, string>(ReferenceFieldSnapshotting.ReadAlternatives(inflType.InflFeatsOA));
        CreateIdentity.AddCollision(cache, entityId, inflType.InflFeatsOA?.Guid, current);
        return new ExpectedEffect(id, SnapshotFields.LexEntryInflTypeInflFeats, current, current);
    }
}

internal sealed class LexEntryInflTypeInflFeatsDeleteHandler : IOperationHandler
{
    private const string Kind = LexEntryInflTypeOperationKinds.DeleteInflFeats;
    internal static readonly LexEntryInflTypeInflFeatsDeleteHandler Instance = new();
    private LexEntryInflTypeInflFeatsDeleteHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.After is not { } after)
            throw new InvalidOperationException($"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        LexEntryInflTypeEmptyPayload.Parse(after, Kind);

        var (id, inflType) = TargetResolution.Resolve<ILexEntryInflType>(cache, operation, Kind);
        if (inflType.InflFeatsOA is not { } featStruc)
            throw new InvalidOperationException(
                $"'{Kind}' operation: variant type '{inflType.Guid}' has no feature structure to delete.");
        touchedTargets.Add(id);
        var before = ReferenceFieldSnapshotting.ReadAlternatives(inflType.InflFeatsOA);
        featStruc.Delete();
        return new ExpectedEffect(id, SnapshotFields.LexEntryInflTypeInflFeats, before,
            ReferenceFieldSnapshotting.ReadAlternatives(inflType.InflFeatsOA));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, inflType) = TargetResolution.Resolve<ILexEntryInflType>(cache, operation, Kind);
        var current = ReferenceFieldSnapshotting.ReadAlternatives(inflType.InflFeatsOA);
        return new ExpectedEffect(id, SnapshotFields.LexEntryInflTypeInflFeats, current, current);
    }
}
