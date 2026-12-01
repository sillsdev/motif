using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>The operation kind that moves an inflection class, with its subclasses, under another owner of the same category.</summary>
public static class MoInflClassMoveOperationKinds
{
    /// <summary>Moves the targeted <c>MoInflClass</c> to the end of another class's subclasses, or to its category's top level.</summary>
    public const string MoveToOwner = "grammar/moInflClass/moveToOwner";

    /// <summary>The slot field that says which class or category owns an inflection class.</summary>
    internal const string OwnerField = "grammar/moInflClass/owner";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(MoveToOwner);
        OperationHandlerRegistry.Register(MoveToOwner, MoInflClassMoveHandler.Instance);
        OperationSlotRegistry.RegisterMany(MoveToOwner, operation =>
        {
            var item = OperationSlotRegistry.Target(operation);
            var payload = MoInflClassMovePayload.Parse(OperationSlotRegistry.After(operation));
            var member = OperationSlotRegistry.MemberKey(item);
            return
            [
                new(item, OwnerField),
                new(payload.FromOwner, MoInflClassMoveHandler.FieldOf(payload.FromIsCategory), member, ReleasesMember: true),
                new(payload.ToOwner, MoInflClassMoveHandler.FieldOf(payload.ToIsCategory), member),
            ];
        });
    }
#pragma warning restore CA2255
}

/// <summary>
/// The closed payload of an inflection class move: the owner the class leaves, which a different owner makes stale, and
/// the owner it joins. An owner is a class unless <c>fromIsCategory</c> or <c>toIsCategory</c> says it is the part of speech.
/// </summary>
public sealed record MoInflClassMovePayload(CanonicalId FromOwner, bool FromIsCategory, CanonicalId ToOwner, bool ToIsCategory)
{
    /// <summary>Parses the closed payload, refusing any other property.</summary>
    public static MoInflClassMovePayload Parse(JsonElement after)
    {
        const string kind = MoInflClassMoveOperationKinds.MoveToOwner;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["fromOwner", "fromIsCategory", "toOwner", "toIsCategory"], kind);
        return new(
            CanonicalId.FromGuid(ClosedPayloadParsing.GetRequiredCanonicalId(after, "fromOwner", kind).ToGuid()),
            Flag(after, "fromIsCategory", kind),
            CanonicalId.FromGuid(ClosedPayloadParsing.GetRequiredCanonicalId(after, "toOwner", kind).ToGuid()),
            Flag(after, "toIsCategory", kind));
    }

    private static bool Flag(JsonElement after, string name, string kind) =>
        after.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new ContractParseException($"'{kind}' operation 'after.{name}' is required and must be true or false.");
}

/// <summary>
/// Moves an inflection class by changing its owner, as LibLCM allows. FieldWorks has no command that moves a class (its Inflection Class
/// editor only inserts a subclass, Parts/MorphologyParts.xml MoInflClass-Detail-SubClasses), but the result, a class owned by
/// a class, is the shape that insert makes: the class keeps its identity, name, stems and affixes, and its own subclasses move with it.
/// A class cannot move under itself or one of its own subclasses, nor to another part of speech.
/// </summary>
internal sealed class MoInflClassMoveHandler : ICompoundOperationHandler
{
    internal static readonly MoInflClassMoveHandler Instance = new();
    private const string Kind = MoInflClassMoveOperationKinds.MoveToOwner;

    private MoInflClassMoveHandler()
    {
    }

    internal static string FieldOf(bool isCategory) =>
        isCategory ? SnapshotFields.PartOfSpeechInflectionClasses : SnapshotFields.MoInflClassSubclasses;

    public ExpectedEffect ApplyAndCaptureEffect(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets) =>
        ApplyAndCaptureEffects(cache, operation, touchedTargets)[0];

    public IReadOnlyList<ExpectedEffect> ApplyAndCaptureEffects(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (id, item, payload) = ResolveSource(cache, operation);
        var from = Owner(cache, payload.FromOwner, payload.FromIsCategory);
        var to = Owner(cache, payload.ToOwner, payload.ToIsCategory);
        Require(item, to);
        var fromBefore = Members(from);
        var toBefore = Members(to);
        var preview = Preview(item, from, to, payload);
        switch (to)
        {
            case IMoInflClass parent: parent.SubclassesOC.Add(item); break;
            case IPartOfSpeech category: category.InflectionClassesOC.Add(item); break;
        }
        touchedTargets.Add(id);
        touchedTargets.Add(payload.FromOwner);
        touchedTargets.Add(payload.ToOwner);
        return
        [
            new(payload.FromOwner, FieldOf(payload.FromIsCategory), fromBefore, Members(from), preview),
            new(payload.ToOwner, FieldOf(payload.ToIsCategory), toBefore, Members(to), preview),
        ];
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation) =>
        ReadCurrentFootprintEffects(cache, operation)[0];

    public IReadOnlyList<ExpectedEffect> ReadCurrentFootprintEffects(LcmCache cache, OperationEnvelope operation)
    {
        var (_, item, payload) = ResolveSource(cache, operation);
        var from = Owner(cache, payload.FromOwner, payload.FromIsCategory);
        var fromMembers = Members(from);
        var to = cache.ServiceLocator.ObjectRepository.TryGetObject(payload.ToOwner.ToGuid(), out var found) ? found : null;
        var toMembers = to is null ? new Dictionary<string, string>() : Members(to);
        var preview = Preview(item, from, to, payload);
        return
        [
            new(payload.FromOwner, FieldOf(payload.FromIsCategory), fromMembers, fromMembers, preview),
            new(payload.ToOwner, FieldOf(payload.ToIsCategory), toMembers, toMembers),
        ];
    }

    private static (CanonicalId Id, IMoInflClass Item, MoInflClassMovePayload Payload) ResolveSource(
        LcmCache cache, OperationEnvelope operation)
    {
        var payload = MoInflClassMovePayload.Parse(operation.After ??
            throw new InvalidOperationException($"'{Kind}' operation requires 'after'."));
        var (id, item) = TargetResolution.Resolve<IMoInflClass>(cache, operation, Kind);
        if (item.Owner?.Guid != payload.FromOwner.ToGuid())
            throw new InvalidOperationException(
                $"'{Kind}' names an owner the inflection class no longer belongs to; recompute the Draft.");
        return (id, item, payload);
    }

    private static ICmObject Owner(LcmCache cache, CanonicalId id, bool isCategory)
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out var found) ||
            (isCategory ? found is not IPartOfSpeech : found is not IMoInflClass))
            throw new InvalidOperationException(
                $"'{Kind}' needs the {(isCategory ? "part of speech" : "inflection class")} '{id.Value}' to exist.");
        return found;
    }

    /// <summary>Throws when the move would change category, or put a class under itself or its own subclass.</summary>
    internal static void Require(IMoInflClass item, ICmObject to)
    {
        if (to.Guid == item.Owner?.Guid)
            throw new InvalidOperationException($"'{Kind}' moves a class to a different owner.");
        for (var current = to; current is not null; current = current.Owner)
            if (current.Guid == item.Guid)
                throw new InvalidOperationException($"'{Kind}' cannot put a class under itself or one of its own subclasses.");
        ICmObject? category = to;
        while (category is IMoInflClass) category = category.Owner;
        ICmObject? own = item.Owner;
        while (own is IMoInflClass) own = own.Owner;
        if (category?.Guid != own?.Guid)
            throw new InvalidOperationException($"'{Kind}' keeps a class within its own part of speech.");
    }

    private static Dictionary<string, string> Members(ICmObject owner)
    {
        var members = owner switch
        {
            IMoInflClass c => c.SubclassesOC.Cast<ICmObject>().ToArray(),
            IPartOfSpeech p => p.InflectionClassesOC.Cast<ICmObject>().ToArray(),
            _ => [],
        };
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < members.Length; i++)
            result[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = CanonicalId.FromGuid(members[i].Guid).Value;
        return result;
    }

    private static JsonElement Preview(IMoInflClass item, ICmObject from, ICmObject? to, MoInflClassMovePayload payload) =>
        JsonSerializer.SerializeToElement(new
        {
            movedClass = new { id = CanonicalId.FromGuid(item.Guid).Value, name = item.Name.BestAnalysisAlternative.Text,
                subclasses = item.SubclassesOC.Count },
            from = Describe(from, payload.FromOwner),
            to = to is null ? new { id = payload.ToOwner.Value, name = (string?)null } : Describe(to, payload.ToOwner),
            reversal = "move the class back to its old owner; its identity, subclasses, stems and affix restrictions are unchanged",
        });

    private static object Describe(ICmObject owner, CanonicalId id) => new
    {
        id = id.Value,
        name = owner switch { IMoInflClass c => c.Name.BestAnalysisAlternative.Text, IPartOfSpeech p => p.Name.BestAnalysisAlternative.Text, _ => null },
        kind = owner is IMoInflClass ? "class" : "part of speech",
    };
}
