using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>The operation kind that moves a part of speech, with everything it owns, under another part of speech or to the top level.</summary>
public static class PartOfSpeechMoveOperationKinds
{
    /// <summary>Moves the targeted <c>PartOfSpeech</c> to the end of another category's subcategories, or to the end of the category list.</summary>
    public const string MoveToOwner = "grammar/partOfSpeech/moveToOwner";

    /// <summary>The slot field that says which category or list owns a part of speech.</summary>
    internal const string OwnerField = "grammar/partOfSpeech/owner";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(MoveToOwner);
        OperationHandlerRegistry.Register(MoveToOwner, PartOfSpeechMoveHandler.Instance);
        OperationSlotRegistry.RegisterMany(MoveToOwner, operation =>
        {
            var item = OperationSlotRegistry.Target(operation);
            var payload = PartOfSpeechMovePayload.Parse(OperationSlotRegistry.After(operation));
            var member = OperationSlotRegistry.MemberKey(item);
            return
            [
                new(item, OwnerField),
                new(payload.FromOwner, PartOfSpeechMoveHandler.FieldOf(payload.FromIsList), member, ReleasesMember: true),
                new(payload.ToOwner, PartOfSpeechMoveHandler.FieldOf(payload.ToIsList), member),
            ];
        });
    }
#pragma warning restore CA2255
}

/// <summary>
/// The closed payload of a part of speech move: the owner the category leaves, which a different owner makes stale, and the
/// owner it joins. An owner is a part of speech unless <c>fromIsList</c> or <c>toIsList</c> says it is the project's category list.
/// </summary>
public sealed record PartOfSpeechMovePayload(CanonicalId FromOwner, bool FromIsList, CanonicalId ToOwner, bool ToIsList)
{
    /// <summary>Parses the closed payload, refusing any other property.</summary>
    public static PartOfSpeechMovePayload Parse(JsonElement after)
    {
        const string kind = PartOfSpeechMoveOperationKinds.MoveToOwner;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["fromOwner", "fromIsList", "toOwner", "toIsList"], kind);
        return new(
            CanonicalId.FromGuid(ClosedPayloadParsing.GetRequiredCanonicalId(after, "fromOwner", kind).ToGuid()),
            Flag(after, "fromIsList", kind),
            CanonicalId.FromGuid(ClosedPayloadParsing.GetRequiredCanonicalId(after, "toOwner", kind).ToGuid()),
            Flag(after, "toIsList", kind));
    }

    private static bool Flag(JsonElement after, string name, string kind) =>
        after.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new ContractParseException($"'{kind}' operation 'after.{name}' is required and must be true or false.");
}

/// <summary>
/// Moves a part of speech by changing its owner, as LibLCM allows. FieldWorks does it by dragging the category in the
/// Categories list (xWorks RecordBarTreeHandler.tree_DragDrop, DomainDataByFlid.MoveOwnSeq into the target's
/// SubPossibilities or the list's Possibilities). The category keeps its identity, name, features, inflection classes,
/// affix slots and templates, and its own subcategories move with it; every analysis that names it keeps naming it.
/// A category cannot move under itself or one of its own subcategories, nor leave the project's category list.
/// </summary>
internal sealed class PartOfSpeechMoveHandler : ICompoundOperationHandler
{
    internal static readonly PartOfSpeechMoveHandler Instance = new();
    private const string Kind = PartOfSpeechMoveOperationKinds.MoveToOwner;

    private PartOfSpeechMoveHandler()
    {
    }

    internal static string FieldOf(bool isList) =>
        isList ? SnapshotFields.CmPossibilityListPossibilities : SnapshotFields.CmPossibilitySubPossibilities;

    public ExpectedEffect ApplyAndCaptureEffect(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets) =>
        ApplyAndCaptureEffects(cache, operation, touchedTargets)[0];

    public IReadOnlyList<ExpectedEffect> ApplyAndCaptureEffects(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (id, item, payload) = ResolveSource(cache, operation);
        var from = Owner(cache, payload.FromOwner, payload.FromIsList);
        var to = Owner(cache, payload.ToOwner, payload.ToIsList);
        Require(cache, item, to);
        var fromBefore = Members(from);
        var toBefore = Members(to);
        var preview = Preview(item, from, to, payload);
        switch (to)
        {
            case IPartOfSpeech parent: parent.SubPossibilitiesOS.Add(item); break;
            case ICmPossibilityList list: list.PossibilitiesOS.Add(item); break;
        }
        touchedTargets.Add(id);
        touchedTargets.Add(payload.FromOwner);
        touchedTargets.Add(payload.ToOwner);
        return
        [
            new(payload.FromOwner, FieldOf(payload.FromIsList), fromBefore, Members(from), preview),
            new(payload.ToOwner, FieldOf(payload.ToIsList), toBefore, Members(to), preview),
        ];
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation) =>
        ReadCurrentFootprintEffects(cache, operation)[0];

    public IReadOnlyList<ExpectedEffect> ReadCurrentFootprintEffects(LcmCache cache, OperationEnvelope operation)
    {
        var (_, item, payload) = ResolveSource(cache, operation);
        var from = Owner(cache, payload.FromOwner, payload.FromIsList);
        var fromMembers = Members(from);
        var to = cache.ServiceLocator.ObjectRepository.TryGetObject(payload.ToOwner.ToGuid(), out var found) ? found : null;
        var toMembers = to is null ? new Dictionary<string, string>() : Members(to);
        var preview = Preview(item, from, to, payload);
        return
        [
            new(payload.FromOwner, FieldOf(payload.FromIsList), fromMembers, fromMembers, preview),
            new(payload.ToOwner, FieldOf(payload.ToIsList), toMembers, toMembers),
        ];
    }

    private static (CanonicalId Id, IPartOfSpeech Item, PartOfSpeechMovePayload Payload) ResolveSource(
        LcmCache cache, OperationEnvelope operation)
    {
        var payload = PartOfSpeechMovePayload.Parse(operation.After ??
            throw new InvalidOperationException($"'{Kind}' operation requires 'after'."));
        var (id, item) = TargetResolution.Resolve<IPartOfSpeech>(cache, operation, Kind);
        if (item.Owner?.Guid != payload.FromOwner.ToGuid())
            throw new InvalidOperationException(
                $"'{Kind}' names an owner the part of speech no longer belongs to; recompute the Draft.");
        return (id, item, payload);
    }

    private static ICmObject Owner(LcmCache cache, CanonicalId id, bool isList)
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out var found) ||
            (isList ? found is not ICmPossibilityList : found is not IPartOfSpeech))
            throw new InvalidOperationException(
                $"'{Kind}' needs the {(isList ? "category list" : "part of speech")} '{id.Value}' to exist.");
        return found;
    }

    /// <summary>Throws when the move keeps the same owner, leaves the project's category list, or puts a category under itself or its own subcategory.</summary>
    internal static void Require(LcmCache cache, IPartOfSpeech item, ICmObject to)
    {
        if (to.Guid == item.Owner?.Guid)
            throw new InvalidOperationException($"'{Kind}' moves a part of speech to a different owner.");
        for (var current = to; current is not null; current = current.Owner)
            if (current.Guid == item.Guid)
                throw new InvalidOperationException($"'{Kind}' cannot put a part of speech under itself or one of its own subcategories.");
        var root = cache.LanguageProject.PartsOfSpeechOA;
        var home = to;
        while (home is IPartOfSpeech) home = home.Owner;
        if (root is null || home?.Guid != root.Guid)
            throw new InvalidOperationException($"'{Kind}' keeps a part of speech within the project's category list.");
    }

    private static Dictionary<string, string> Members(ICmObject owner)
    {
        var members = owner switch
        {
            IPartOfSpeech p => p.SubPossibilitiesOS.Cast<ICmObject>().ToArray(),
            ICmPossibilityList l => l.PossibilitiesOS.Cast<ICmObject>().ToArray(),
            _ => [],
        };
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < members.Length; i++)
            result[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = CanonicalId.FromGuid(members[i].Guid).Value;
        return result;
    }

    private static JsonElement Preview(IPartOfSpeech item, ICmObject from, ICmObject? to, PartOfSpeechMovePayload payload) =>
        JsonSerializer.SerializeToElement(new
        {
            movedPartOfSpeech = new { id = CanonicalId.FromGuid(item.Guid).Value, name = item.Name.BestAnalysisAlternative.Text,
                subcategories = item.SubPossibilitiesOS.Count },
            from = Describe(from, payload.FromOwner),
            to = to is null ? new OwnerView(payload.ToOwner.Value, null, null) : Describe(to, payload.ToOwner),
            reversal = "move the part of speech back to its old owner; its identity, subcategories, inflection classes, slots and the analyses that name it are unchanged",
        });

    private sealed record OwnerView(string Id, string? Name, string? Kind);

    private static OwnerView Describe(ICmObject owner, CanonicalId id) => new(id.Value,
        owner switch { IPartOfSpeech p => p.Name.BestAnalysisAlternative.Text, ICmPossibilityList l => l.Name.BestAnalysisAlternative.Text, _ => null },
        owner is IPartOfSpeech ? "part of speech" : "category list");
}
