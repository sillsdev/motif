using System.Runtime.CompilerServices;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// The operations that write evidence sub-items (#1274): an item owned by a Grammar Guide section whose Discussion holds one
/// <c>motif-evidence</c> block. FieldWorks owns the item; Send/Receive merges it by its identity.
/// </summary>
public static class GuideEvidenceOperationKinds
{
    /// <summary>
    /// Adds an evidence sub-item with its block: {parent, name, ws, paragraphs}. The entity is the new item; <c>parent</c> is the
    /// canonical id of the Guide section that owns it; <c>paragraphs</c> is a <c>text/setParagraphs</c> payload for its Discussion.
    /// No generic write route may change an evidence item once it exists.
    /// </summary>
    public const string Create = "guide/evidence/create";

    /// <summary>Removes one evidence sub-item; the target is the item. Refused for anything that is not an evidence item.</summary>
    public const string Delete = "guide/evidence/delete";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationHandlerRegistry.Register(Create, GuideEvidenceCreateHandler.Instance);
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.GuideSections, false);
        OperationKindRegistry.Register(Delete);
        OperationHandlerRegistry.Register(Delete, GuideEvidenceDeleteHandler.Instance);
        OperationSlotRegistry.RegisterEntityDeletion(Delete);
    }
#pragma warning restore CA2255
}

internal sealed class GuideEvidenceCreateHandler : IOperationHandler
{
    internal static readonly GuideEvidenceCreateHandler Instance = new();
    private GuideEvidenceCreateHandler() { }

    private const string Kind = GuideEvidenceOperationKinds.Create;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}': storage GUID overrides are not supported for this create.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var after = operation.After ?? throw new InvalidOperationException($"'{Kind}' requires after.");
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["parent", "name", "ws", "paragraphs"], Kind);
        var parentId = ClosedPayloadParsing.GetRequiredString(after, "parent", Kind);
        var name = ClosedPayloadParsing.GetRequiredString(after, "name", Kind);
        if (!after.TryGetProperty("paragraphs", out var paragraphs))
            throw new InvalidOperationException($"'{Kind}' requires 'paragraphs'.");
        var ws = cache.WritingSystemFactory.GetWsFromStr(ClosedPayloadParsing.GetRequiredString(after, "ws", Kind));
        if (ws == 0) throw new InvalidOperationException($"'{Kind}': the writing system is not known to this project.");
        var (id, _) = TargetResolution.Resolve<ILangProject>(cache, operation, Kind);
        CreateIdentity.RequireFresh(cache, entityId, Kind, "CmPossibility");
        var list = GdrSectionSupport.FindList(cache, Kind) ??
            throw new InvalidOperationException($"'{Kind}': the project has no Grammar Guide list.");
        var section = GdrSectionSupport.Find(cache, list, parentId) ??
            throw new InvalidOperationException($"'{Kind}': the section '{parentId}' is not in the Grammar Guide.");
        var before = Read(cache, entityId);
        ICmPossibility item = section is ICmCustomItem custom
            ? cache.ServiceLocator.GetInstance<ICmCustomItemFactory>().Create(entityId.ToGuid(), custom)
            : cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(entityId.ToGuid(), section);
        if (!name.StartsWith(GuideEvidenceBlock.NamePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"'{Kind}': the name of an evidence item starts '{GuideEvidenceBlock.NamePrefix}'.");
        item.Name.set_String(ws, TsStringUtils.MakeString(name, ws));
        var write = new OperationEnvelope(operation.OperationId, TextParagraphsOperationKinds.Set, target: entityId, after: paragraphs);
        if (TextParagraphsPayload.Parse(paragraphs).Field != "CmPossibility.Discussion")
            throw new InvalidOperationException($"'{Kind}': the block is written to the item's Discussion.");
        TextParagraphsHandler.Instance.Apply(cache, write, new List<CanonicalId>(), evidenceWrite: true);
        if (!GdrSectionSupport.IsEvidenceItem(item))
            throw new InvalidOperationException($"'{Kind}': the paragraphs do not open a motif-evidence block.");
        touchedTargets.Add(id);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, before, Read(cache, entityId));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var (id, _) = TargetResolution.Resolve<ILangProject>(cache, operation, Kind);
        var current = Read(cache, entityId);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, current, current);
    }

    private static Dictionary<string, string> Read(LcmCache cache, CanonicalId entityId) =>
        cache.ServiceLocator.GetInstance<ICmObjectRepository>().IsValidObjectId(entityId.ToGuid())
            ? new Dictionary<string, string>(StringComparer.Ordinal) { ["evidence"] = entityId.Value }
            : new Dictionary<string, string>(StringComparer.Ordinal);
}

internal sealed class GuideEvidenceDeleteHandler : IOperationHandler
{
    internal static readonly GuideEvidenceDeleteHandler Instance = new();
    private GuideEvidenceDeleteHandler() { }

    private const string Kind = GuideEvidenceOperationKinds.Delete;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.After is { } payload)
        {
            ClosedPayloadParsing.RequireObject(payload, Kind);
            ClosedPayloadParsing.RejectUnknownProperties(payload, [], Kind);
        }
        var (id, item) = Resolve(cache, operation);
        var before = new Dictionary<string, string>(StringComparer.Ordinal) { ["evidence"] = id.Value };
        touchedTargets.Add(id);
        item.Delete();
        return new ExpectedEffect(id, SnapshotFields.GuideSections, before, new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, _) = Resolve(cache, operation);
        var current = new Dictionary<string, string>(StringComparer.Ordinal) { ["evidence"] = id.Value };
        return new ExpectedEffect(id, SnapshotFields.GuideSections, current, current);
    }

    private static (CanonicalId Id, ICmPossibility Item) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var (id, item) = TargetResolution.Resolve<ICmPossibility>(cache, operation, Kind);
        if (!GdrSectionSupport.IsEvidenceItem(item))
            throw new InvalidOperationException($"'{Kind}': '{id.Value}' is not an evidence sub-item of a Guide section.");
        return (id, item);
    }
}
