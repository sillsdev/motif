using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Runner.Operations;

/// <summary>The operation kind that moves a stem name, with its regions, under another part of speech.</summary>
public static class MoStemNameMoveOperationKinds
{
    /// <summary>Moves the targeted <c>MoStemName</c> to another part of speech's <c>StemNames</c> collection.</summary>
    public const string MoveToOwner = "grammar/moStemName/moveToOwner";

    /// <summary>The slot field that says which part of speech owns a stem name.</summary>
    internal const string OwnerField = "grammar/moStemName/owner";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(MoveToOwner);
        OperationHandlerRegistry.Register(MoveToOwner, MoStemNameMoveHandler.Instance);
        OperationSlotRegistry.RegisterMany(MoveToOwner, operation =>
        {
            var item = OperationSlotRegistry.Target(operation);
            var payload = MoStemNameMovePayload.Parse(OperationSlotRegistry.After(operation));
            var member = OperationSlotRegistry.MemberKey(item);
            return
            [
                new(item, OwnerField),
                new(payload.FromOwner, SnapshotFields.PartOfSpeechStemNames, member, ReleasesMember: true),
                new(payload.ToOwner, SnapshotFields.PartOfSpeechStemNames, member),
            ];
        });
    }
#pragma warning restore CA2255
}

/// <summary>The closed payload of a stem-name move: old owner, new owner and guarded name.</summary>
public sealed record MoStemNameMovePayload(CanonicalId FromOwner, CanonicalId ToOwner, string ExpectedName)
{
    /// <summary>Parses the closed payload, refusing any other property.</summary>
    public static MoStemNameMovePayload Parse(JsonElement after)
    {
        const string kind = MoStemNameMoveOperationKinds.MoveToOwner;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["fromOwner", "toOwner", "expectedName"], kind);
        return new(
            CanonicalId.FromGuid(ClosedPayloadParsing.GetRequiredCanonicalId(after, "fromOwner", kind).ToGuid()),
            CanonicalId.FromGuid(ClosedPayloadParsing.GetRequiredCanonicalId(after, "toOwner", kind).ToGuid()),
            ClosedPayloadParsing.GetRequiredString(after, "expectedName", kind));
    }
}

/// <summary>Moves a stem name to another <see cref="IPartOfSpeech"/> while keeping its id, regions and users.</summary>
internal sealed class MoStemNameMoveHandler : ICompoundOperationHandler
{
    internal static readonly MoStemNameMoveHandler Instance = new();
    private const string Kind = MoStemNameMoveOperationKinds.MoveToOwner;

    private MoStemNameMoveHandler()
    {
    }

    public ExpectedEffect ApplyAndCaptureEffect(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets) =>
        ApplyAndCaptureEffects(cache, operation, touchedTargets)[0];

    public IReadOnlyList<ExpectedEffect> ApplyAndCaptureEffects(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (id, item, payload) = ResolveSource(cache, operation);
        var from = Owner(cache, payload.FromOwner);
        var to = Owner(cache, payload.ToOwner);
        StemNameUse.RequireName(item, payload.ExpectedName, id, Kind);
        Require(cache, item, to, id, Kind);
        foreach (var wsId in item.Name.AvailableWritingSystemIds)
        {
            var text = item.Name.get_String(wsId)?.Text;
            if (!string.IsNullOrEmpty(text))
                InflectionAuthoring.UniqueName(to.StemNamesOC.Where(other => other != item),
                    other => other.Name.get_String(wsId)?.Text, text.Normalize(System.Text.NormalizationForm.FormD));
        }
        var fromBefore = Members(from);
        var toBefore = Members(to);
        var preview = Preview(item, from, to, payload);
        to.StemNamesOC.Add(item);
        touchedTargets.Add(id);
        touchedTargets.Add(payload.FromOwner);
        touchedTargets.Add(payload.ToOwner);
        return
        [
            new(payload.FromOwner, SnapshotFields.PartOfSpeechStemNames, fromBefore, Members(from), preview),
            new(payload.ToOwner, SnapshotFields.PartOfSpeechStemNames, toBefore, Members(to), preview),
        ];
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation) =>
        ReadCurrentFootprintEffects(cache, operation)[0];

    public IReadOnlyList<ExpectedEffect> ReadCurrentFootprintEffects(LcmCache cache, OperationEnvelope operation)
    {
        var (_, item, payload) = ResolveSource(cache, operation);
        var from = Owner(cache, payload.FromOwner);
        var fromMembers = Members(from);
        var to = cache.ServiceLocator.ObjectRepository.TryGetObject(payload.ToOwner.ToGuid(), out var found) &&
            found is IPartOfSpeech target ? target : null;
        var toMembers = to is null ? new Dictionary<string, string>() : Members(to);
        var preview = Preview(item, from, to, payload);
        return
        [
            new(payload.FromOwner, SnapshotFields.PartOfSpeechStemNames, fromMembers, fromMembers, preview),
            new(payload.ToOwner, SnapshotFields.PartOfSpeechStemNames, toMembers, toMembers),
        ];
    }

    /// <summary>Throws when the target owner is outside the project's category list, unchanged, or leaves an existing user outside the new category.</summary>
    internal static void Require(LcmCache cache, IMoStemName stemName, IPartOfSpeech to, CanonicalId id, string construct)
    {
        if (cache.LangProject.PartsOfSpeechOA is null ||
            !cache.LangProject.PartsOfSpeechOA.ReallyReallyAllPossibilities.Contains(to))
            throw new InvalidOperationException($"'{construct}' keeps a stem name within the project's parts-of-speech list.");

        if (to.Guid == stemName.Owner?.Guid)
            throw new InflectionReferenceRefusal(RefusalCodes.InflectionStemNameWrongCategory, construct, "stemName",
                id.Value, $"stem name '{id.Value}' is already owned by part of speech '{CanonicalId.FromGuid(to.Guid).Value}'. " +
                "Choose a different part of speech or omit ownerPartOfSpeech.",
                ("ownerPartOfSpeech", CanonicalId.FromGuid(to.Guid).Value));

        var incompatible = stemName.ReferringObjects
            .Where(user => !ReferenceEquals(user, stemName) && !UserFits(user, to))
            .Select(user => new
            {
                kind = user.ClassName,
                id = CanonicalId.FromGuid(user.Guid).Value,
            })
            .OrderBy(user => user.kind, StringComparer.Ordinal)
            .ThenBy(user => user.id, StringComparer.Ordinal)
            .ToArray();
        if (incompatible.Length == 0) return;

        const int shown = 10;
        var list = string.Join(", ", incompatible.Take(shown).Select(user => $"{user.kind} {user.id}"));
        var more = incompatible.Length > shown ? $" and {incompatible.Length - shown} more" : string.Empty;
        throw new InflectionReferenceRefusal(RefusalCodes.InflectionStemNameWrongCategory, construct, "stemName",
            id.Value,
            $"stem name '{id.Value}' cannot move to '{CanonicalId.FromGuid(to.Guid).Value}' because {incompatible.Length} existing " +
            $"user(s) would not sit under that part of speech: {list}{more}. " +
            "Choose a part of speech that sits at or above each user's category, or update those users first.",
            ("ownerPartOfSpeech", CanonicalId.FromGuid(to.Guid).Value),
            ("incompatibleUserCount", incompatible.Length.ToString(CultureInfo.InvariantCulture)),
            ("incompatibleUsers", JsonSerializer.Serialize(incompatible.Take(shown))));
    }

    private static bool UserFits(ICmObject user, IPartOfSpeech newOwner) => user switch
    {
        IMoStemAllomorph allomorph => allomorph.OwnerOfClass<ILexEntry>() is { } entry &&
            entry.MorphoSyntaxAnalysesOC.OfType<IMoStemMsa>()
                .Select(msa => msa.PartOfSpeechRA)
                .OfType<IPartOfSpeech>()
                .Any(category => LexicalFormAuthoring.InCategoryOrAncestor(newOwner, category)),
        IMoDerivAffMsa msa => msa.FromPartOfSpeechRA is not { } fromPos ||
            LexicalFormAuthoring.InCategoryOrAncestor(newOwner, fromPos),
        IMoStemName other => other.Owner is IPartOfSpeech otherPos &&
            LexicalFormAuthoring.InCategoryOrAncestor(newOwner, otherPos),
        _ => true,
    };

    private static (CanonicalId Id, IMoStemName Item, MoStemNameMovePayload Payload) ResolveSource(
        LcmCache cache, OperationEnvelope operation)
    {
        var payload = MoStemNameMovePayload.Parse(operation.After ??
            throw new InvalidOperationException($"'{Kind}' operation requires 'after'."));
        var (id, item) = TargetResolution.Resolve<IMoStemName>(cache, operation, Kind);
        if (item.Owner?.Guid != payload.FromOwner.ToGuid())
            throw new InvalidOperationException(
                $"'{Kind}' names an owner the stem name no longer belongs to; recompute the Draft.");
        return (id, item, payload);
    }

    private static IPartOfSpeech Owner(LcmCache cache, CanonicalId id)
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out var found) || found is not IPartOfSpeech category)
            throw new InvalidOperationException($"'{Kind}' needs the part of speech '{id.Value}' to exist.");
        return category;
    }

    private static Dictionary<string, string> Members(IPartOfSpeech owner)
    {
        var ids = owner.StemNamesOC.Select(member => CanonicalId.FromGuid(member.Guid).Value)
            .Order(StringComparer.Ordinal).ToArray();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < ids.Length; i++)
            result[i.ToString(CultureInfo.InvariantCulture)] = ids[i];
        return result;
    }

    private static JsonElement Preview(IMoStemName item, IPartOfSpeech from, IPartOfSpeech? to, MoStemNameMovePayload payload) =>
        JsonSerializer.SerializeToElement(new
        {
            movedStemName = new
            {
                id = CanonicalId.FromGuid(item.Guid).Value,
                name = item.Name.BestAnalysisAlternative.Text,
                regions = item.RegionsOC.Count,
            },
            from = Describe(from, payload.FromOwner),
            to = to is null ? new OwnerView(payload.ToOwner.Value, null) : Describe(to, payload.ToOwner),
            reversal = "move the stem name back to its old part of speech; its id, regions and users are unchanged",
        });

    private sealed record OwnerView(string Id, string? Name);

    private static OwnerView Describe(IPartOfSpeech owner, CanonicalId id) => new(id.Value, owner.Name.BestAnalysisAlternative.Text);
}
