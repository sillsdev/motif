using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// The operation that writes a typed source (#1280): an item of the "Guide Sources" list, under the item for its kind, whose
/// Discussion holds one <c>motif-source</c> block. The list and the kind item are made when the project lacks them.
/// FieldWorks owns the item; Send/Receive merges it by identity.
/// </summary>
public static class GuideSourceOperationKinds
{
    /// <summary>
    /// Adds a source: {kind, kindEntity, listEntity, title, ws, lines}. The target is the language project and the entity is the new item.
    /// <c>kind</c> is a <see cref="GuideSourceKind.Id"/>; <c>kindEntity</c> is the identity the kind's list item takes when it
    /// has to be made (an existing item of that name is used instead); <c>listEntity</c> is the identity the list takes when it has to be
    /// made, chosen at staging so Trial and Apply agree; <c>title</c> is the item's name in <c>ws</c>; <c>lines</c>
    /// are the paragraphs of its <c>motif-source</c> block. Only this kind may create, change or delete an item of the list.
    /// </summary>
    public const string Create = "guide/source/create";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationHandlerRegistry.Register(Create, GuideSourceCreateHandler.Instance);
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.GuideSections, false);
    }
#pragma warning restore CA2255
}

internal sealed class GuideSourceCreateHandler : IOperationHandler
{
    internal static readonly GuideSourceCreateHandler Instance = new();
    private GuideSourceCreateHandler() { }

    private const string Kind = GuideSourceOperationKinds.Create;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}': storage GUID overrides are not supported for this create.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var after = operation.After ?? throw new InvalidOperationException($"'{Kind}' requires after.");
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["kind", "kindEntity", "listEntity", "title", "ws", "lines"], Kind);
        var kind = GuideSourceKind.Find(ClosedPayloadParsing.GetRequiredString(after, "kind", Kind)) ??
            throw new InvalidOperationException($"'{Kind}': the kind is not one of {string.Join(", ", GuideSourceKind.All.Select(k => k.Id))}.");
        var kindEntity = ClosedPayloadParsing.GetRequiredCanonicalId(after, "kindEntity", Kind);
        var title = ClosedPayloadParsing.GetRequiredString(after, "title", Kind).Normalize(NormalizationForm.FormD);
        if (title.Trim().Length == 0 || title.Contains('\n') || title.Contains('\r'))
            throw new InvalidOperationException($"'{Kind}': a source needs a one-line title.");
        var ws = cache.WritingSystemFactory.GetWsFromStr(ClosedPayloadParsing.GetRequiredString(after, "ws", Kind));
        if (ws == 0) throw new InvalidOperationException($"'{Kind}': the writing system is not known to this project.");
        if (!after.TryGetProperty("lines", out var linesElement) || linesElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"'{Kind}' requires 'lines'.");
        var lines = linesElement.EnumerateArray().Select(line => line.GetString() ?? "").ToArray();
        if (lines.Length == 0 || !GuideSourceBlock.Opens(lines[0]))
            throw new InvalidOperationException($"'{Kind}': the lines do not open a motif-source block.");
        var (id, _) = TargetResolution.Resolve<ILangProject>(cache, operation, Kind);
        CreateIdentity.RequireFresh(cache, entityId, Kind, "CmPossibility");

        var before = Read(cache, entityId);
        var analysis = cache.DefaultAnalWs;
        var list = GdrSectionSupport.FindSourcesList(cache);
        if (list is null)
        {
            list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>().CreateUnowned(CreateIdentity.StagedListGuid(cache, operation.OperationId, after, Kind, "guide source add"), GuideSourceBlock.ListName, analysis);
            GdrSectionSupport.ConfigureNewList(list);
        }
        var parent = list.PossibilitiesOS.FirstOrDefault(item => GdrSectionSupport.HasName(item.Name, kind.Label));
        if (parent is null)
        {
            CreateIdentity.RequireFresh(cache, kindEntity, Kind, "CmPossibility");
            parent = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(kindEntity.ToGuid(), list);
            parent.Name.set_String(analysis, TsStringUtils.MakeString(kind.Label, analysis));
        }
        if (parent.SubPossibilitiesOS.Any(item => GdrSectionSupport.HasName(item.Name, title)))
            throw new InvalidOperationException($"'{Kind}': the {kind.Label} list already holds a source titled '{title}'.");
        var item = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(entityId.ToGuid(), parent);
        item.Name.set_String(ws, TsStringUtils.MakeString(title, ws));
        var text = cache.ServiceLocator.GetInstance<IStTextFactory>().Create(Minted(operation, "text"));
        item.DiscussionOA = text;
        for (var index = 0; index < lines.Length; index++)
        {
            var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create(Minted(operation, $"paragraph/{index}"));
            text.ParagraphsOS.Add(paragraph);
            paragraph.Contents = TsStringUtils.MakeString(lines[index], analysis);
        }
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
            ? new Dictionary<string, string>(StringComparer.Ordinal) { ["source"] = entityId.Value }
            : new Dictionary<string, string>(StringComparer.Ordinal);

    // A new object's identity, the same on every run, so Dry Run and Apply capture one effect.
    private static Guid Minted(OperationEnvelope operation, string role)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{operation.OperationId.Value}/{role}")).AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
