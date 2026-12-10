using System.Runtime.CompilerServices;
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
/// The operations that write ambiguity patterns: an item owned by a Grammar Guide section whose Discussion holds one
/// <c>motif-pattern</c> block, with one child item per concurrent form. FieldWorks owns the items; Send/Receive merges them by identity.
/// </summary>
public static class GuidePatternOperationKinds
{
    /// <summary>
    /// Adds a pattern with its forms: {parent, name, ws, paragraphs, forms}, where each form is {entity, name, paragraphs}. The entity is the
    /// new pattern item; <c>parent</c> is the canonical id of the Guide section that owns it; <c>paragraphs</c> is a <c>text/setParagraphs</c>
    /// payload for its Discussion, and a form's is the payload for its own. No generic write route may change these items once they exist.
    /// </summary>
    public const string Create = "guide/pattern/create";

    /// <summary>
    /// Retires a pattern: the target is the pattern item and <c>after</c> is <c>{by, at}</c>. It inserts one <c>retired: by time</c> line
    /// before the closing fence, in place, so Send/Receive merges it with other edits and nothing is deleted. A retired pattern counts for nothing.
    /// </summary>
    public const string Retire = "guide/pattern/retire";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationHandlerRegistry.Register(Create, GuidePatternCreateHandler.Instance);
        OperationSlotRegistry.RegisterMany(Create, operation =>
        {
            var member = operation.EntityId ?? throw new ContractParseException($"'{Create}' requires 'entityId'.");
            var slots = new List<OperationSlot>
            {
                new(OperationSlotRegistry.Target(operation), SnapshotFields.GuideSections, OperationSlotRegistry.MemberKey(member)),
                new(member, "$identity"),
            };
            if (OperationSlotRegistry.After(operation).TryGetProperty("forms", out var forms) && forms.ValueKind == JsonValueKind.Array)
                foreach (var form in forms.EnumerateArray())
                    slots.Add(new OperationSlot(ClosedPayloadParsing.GetRequiredCanonicalId(form, "entity", Create), "$identity"));
            return slots;
        });
        OperationKindRegistry.Register(Retire);
        OperationHandlerRegistry.Register(Retire, GuidePatternRetireHandler.Instance);
        OperationSlotRegistry.Register(Retire, operation => new OperationSlot(OperationSlotRegistry.Target(operation), SnapshotFields.GuideSections, "retired"));
    }
#pragma warning restore CA2255
}

internal sealed class GuidePatternCreateHandler : IOperationHandler
{
    internal static readonly GuidePatternCreateHandler Instance = new();
    private GuidePatternCreateHandler() { }

    private const string Kind = GuidePatternOperationKinds.Create;
    private const string Field = "CmPossibility.Discussion";

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}': storage GUID overrides are not supported for this create.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var after = operation.After ?? throw new InvalidOperationException($"'{Kind}' requires after.");
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["parent", "name", "ws", "paragraphs", "forms"], Kind);
        var parentId = ClosedPayloadParsing.GetRequiredString(after, "parent", Kind);
        var name = ClosedPayloadParsing.GetRequiredString(after, "name", Kind);
        if (!name.StartsWith(GuidePatternBlock.NamePrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"'{Kind}': the name of a pattern item starts '{GuidePatternBlock.NamePrefix}'.");
        if (!after.TryGetProperty("paragraphs", out var paragraphs))
            throw new InvalidOperationException($"'{Kind}' requires 'paragraphs'.");
        if (!after.TryGetProperty("forms", out var forms) || forms.ValueKind != JsonValueKind.Array || forms.GetArrayLength() < GuidePatternBlock.MinForms)
            throw new InvalidOperationException($"'{Kind}' requires at least {GuidePatternBlock.MinForms} 'forms'.");
        var ws = cache.WritingSystemFactory.GetWsFromStr(ClosedPayloadParsing.GetRequiredString(after, "ws", Kind));
        if (ws == 0) throw new InvalidOperationException($"'{Kind}': the writing system is not known to this project.");
        var (id, _) = TargetResolution.Resolve<ILangProject>(cache, operation, Kind);
        CreateIdentity.RequireFresh(cache, entityId, Kind, "CmPossibility");
        var section = GdrSectionSupport.FindAny(cache, parentId) ??
            throw new InvalidOperationException($"'{Kind}': the section '{parentId}' is not in the Grammar Guide.");
        var before = Read(cache, entityId, []);
        var item = NewChild(cache, entityId.ToGuid(), section, ws, name);

        // The forms go in first: once the pattern's block is written, a generic paragraph write to a child is refused.
        var formIds = new List<CanonicalId>();
        foreach (var form in forms.EnumerateArray())
        {
            ClosedPayloadParsing.RequireObject(form, Kind);
            ClosedPayloadParsing.RejectUnknownProperties(form, ["entity", "name", "paragraphs"], Kind);
            var formId = ClosedPayloadParsing.GetRequiredCanonicalId(form, "entity", Kind);
            CreateIdentity.RequireFresh(cache, formId, Kind, "CmPossibility");
            var formItem = NewChild(cache, formId.ToGuid(), item, ws, ClosedPayloadParsing.GetRequiredString(form, "name", Kind));
            if (!form.TryGetProperty("paragraphs", out var formParagraphs))
                throw new InvalidOperationException($"'{Kind}': a form requires 'paragraphs'.");
            WriteDiscussion(cache, CanonicalId.FromGuid(formId.ToGuid()), formId, formParagraphs);
            formIds.Add(formId);
        }
        WriteDiscussion(cache, operation.OperationId, entityId, paragraphs);
        if (!GdrSectionSupport.IsPatternItem(item))
            throw new InvalidOperationException($"'{Kind}': the paragraphs do not open a motif-pattern block.");
        // A pattern that does not read back ok (an analysis deleted since staging) is refused.
        if (GuidePatternReading.Problems(cache, item) is { Count: > 0 } problems)
            throw new InvalidOperationException($"'{Kind}': the ambiguity pattern does not read back ok: {string.Join("; ", problems)}.");
        touchedTargets.Add(id);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, before, Read(cache, entityId, formIds));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var (id, _) = TargetResolution.Resolve<ILangProject>(cache, operation, Kind);
        var forms = operation.After is { } after && after.TryGetProperty("forms", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(form => ClosedPayloadParsing.GetRequiredCanonicalId(form, "entity", Kind)).ToList() : [];
        var current = Read(cache, entityId, forms);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, current, current);
    }

    private static ICmPossibility NewChild(LcmCache cache, Guid guid, ICmPossibility owner, int ws, string name)
    {
        ICmPossibility item = owner is ICmCustomItem custom
            ? cache.ServiceLocator.GetInstance<ICmCustomItemFactory>().Create(guid, custom)
            : cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(guid, owner);
        item.Name.set_String(ws, TsStringUtils.MakeString(name, ws));
        return item;
    }

    // Writes a Discussion through the paragraph handler, so rich-text rules apply.
    private static void WriteDiscussion(LcmCache cache, CanonicalId operationId, CanonicalId target, JsonElement paragraphs)
    {
        if (TextParagraphsPayload.Parse(paragraphs).Field != Field)
            throw new InvalidOperationException($"'{Kind}': the paragraphs are written to the item's Discussion.");
        var write = new OperationEnvelope(operationId, TextParagraphsOperationKinds.Set, target: target, after: paragraphs);
        TextParagraphsHandler.Instance.Apply(cache, write, new List<CanonicalId>(), motifBlockWrite: true);
    }

    private static Dictionary<string, string> Read(LcmCache cache, CanonicalId entityId, IReadOnlyList<CanonicalId> forms)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var read = new Dictionary<string, string>(StringComparer.Ordinal);
        if (repository.IsValidObjectId(entityId.ToGuid())) read["pattern"] = entityId.Value;
        foreach (var form in forms)
            if (repository.IsValidObjectId(form.ToGuid())) read["form/" + form.Value] = form.Value;
        return read;
    }
}

internal sealed class GuidePatternRetireHandler : IOperationHandler
{
    internal static readonly GuidePatternRetireHandler Instance = new();
    private GuidePatternRetireHandler() { }

    private const string Kind = GuidePatternOperationKinds.Retire;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (id, item) = Resolve(cache, operation);
        var retirement = Retirement(operation);
        var before = Read(item);
        var paragraphs = item.DiscussionOA!.ParagraphsOS;
        var closing = paragraphs.OfType<IStTxtPara>().LastOrDefault(paragraph => (paragraph.Contents?.Text ?? "").Trim() == GuidePatternBlock.ClosingFence) ??
            throw new InvalidOperationException($"'{Kind}': the pattern '{id.Value}' has no closing fence to retire before.");
        var ws = closing.Contents.get_WritingSystem(0);
        var line = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
        paragraphs.Insert(paragraphs.IndexOf(closing), line);
        line.StyleRules = closing.StyleRules;
        line.Contents = TsStringUtils.MakeString(retirement.Line(), ws);
        touchedTargets.Add(id);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, before, Read(item));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, item) = Resolve(cache, operation);
        var current = Read(item);
        return new ExpectedEffect(id, SnapshotFields.GuideSections, current, current);
    }

    private static GuidePatternRetirement Retirement(OperationEnvelope operation)
    {
        var after = operation.After ?? throw new InvalidOperationException($"'{Kind}' requires after.");
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["by", "at"], Kind);
        var by = ClosedPayloadParsing.GetRequiredString(after, "by", Kind);
        var at = ClosedPayloadParsing.GetRequiredString(after, "at", Kind);
        if (!DateTimeOffset.TryParseExact(at, GuidePatternBlock.TimeFormat, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var time))
            throw new InvalidOperationException($"'{Kind}': 'at' is not a time like 2026-12-09T10:30:00Z: {at}");
        return new GuidePatternRetirement(by, time);
    }

    // The block's paragraph texts in order, so the effect shows exactly the line that was added.
    private static Dictionary<string, string> Read(ICmPossibility item) => new(StringComparer.Ordinal)
    {
        ["block"] = string.Join("\n", item.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>().Select(paragraph => paragraph.Contents?.Text ?? "") ?? []),
    };

    private static (CanonicalId Id, ICmPossibility Item) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var (id, item) = TargetResolution.Resolve<ICmPossibility>(cache, operation, Kind);
        if (!GdrSectionSupport.IsPatternItem(item))
            throw new InvalidOperationException($"'{Kind}': '{id.Value}' is not a Guide ambiguity pattern.");
        return (id, item);
    }
}
