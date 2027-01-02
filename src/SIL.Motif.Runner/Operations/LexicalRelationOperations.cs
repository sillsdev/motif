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
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the creation, target removal, and deletion of a lexical relation link.</summary>
public static class LexicalRelationOperationKinds
{
    public const string Create = "lexical/lexRefType/createLexReference";
    public const string RemoveLink = "lexical/lexReference/removeLink";
    public const string Delete = "lexical/lexRefType/deleteLexReference";

    /// <summary>The field named on create and delete effects.</summary>
    public const string MembersField = "lexical/lexRefType/members";

    /// <summary>The field named on target-removal effects.</summary>
    public const string TargetsField = "lexical/lexReference/targets";

#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationHandlerRegistry.Register(Create, LexicalRelationCreateHandler.Instance);
        OperationSlotRegistry.RegisterOwningCreate(Create, MembersField, false);

        OperationKindRegistry.Register(RemoveLink);
        OperationHandlerRegistry.Register(RemoveLink, LexicalRelationRemoveLinkHandler.Instance);
        OperationSlotRegistry.RegisterMany(RemoveLink, operation =>
        [
            new(OperationSlotRegistry.Target(operation), TargetsField, WholeField: true),
        ]);

        OperationKindRegistry.Register(Delete);
        OperationHandlerRegistry.Register(Delete, LexicalRelationDeleteHandler.Instance);
        OperationSlotRegistry.RegisterEntityDeletion(Delete);
    }
#pragma warning restore CA2255
}

/// <summary>Mapping-type classification, target checks, and duplicate matching for <see cref="ILexRefType"/> and <see cref="ILexReference"/>.</summary>
public static class LexicalRelationMapping
{
    /// <summary>Readable kebab-case name of a <see cref="LexRefTypeTags.MappingTypes"/> value.</summary>
    public static string Name(int mappingType) => (LexRefTypeTags.MappingTypes)mappingType switch
    {
        LexRefTypeTags.MappingTypes.kmtSenseCollection => "sense-collection",
        LexRefTypeTags.MappingTypes.kmtSensePair => "sense-pair",
        LexRefTypeTags.MappingTypes.kmtSenseAsymmetricPair => "sense-asymmetric-pair",
        LexRefTypeTags.MappingTypes.kmtSenseTree => "sense-tree",
        LexRefTypeTags.MappingTypes.kmtSenseSequence => "sense-sequence",
        LexRefTypeTags.MappingTypes.kmtEntryCollection => "entry-collection",
        LexRefTypeTags.MappingTypes.kmtEntryPair => "entry-pair",
        LexRefTypeTags.MappingTypes.kmtEntryAsymmetricPair => "entry-asymmetric-pair",
        LexRefTypeTags.MappingTypes.kmtEntryTree => "entry-tree",
        LexRefTypeTags.MappingTypes.kmtEntrySequence => "entry-sequence",
        LexRefTypeTags.MappingTypes.kmtEntryOrSenseCollection => "entry-or-sense-collection",
        LexRefTypeTags.MappingTypes.kmtEntryOrSensePair => "entry-or-sense-pair",
        LexRefTypeTags.MappingTypes.kmtEntryOrSenseAsymmetricPair => "entry-or-sense-asymmetric-pair",
        LexRefTypeTags.MappingTypes.kmtEntryOrSenseTree => "entry-or-sense-tree",
        LexRefTypeTags.MappingTypes.kmtEntryOrSenseSequence => "entry-or-sense-sequence",
        LexRefTypeTags.MappingTypes.kmtSenseUnidirectional => "sense-unidirectional",
        LexRefTypeTags.MappingTypes.kmtEntryUnidirectional => "entry-unidirectional",
        LexRefTypeTags.MappingTypes.kmtEntryOrSenseUnidirectional => "entry-or-sense-unidirectional",
        _ => $"unknown-{mappingType}",
    };

    /// <summary>Whether <paramref name="mappingType"/> is one of the 18 defined <see cref="LexRefTypeTags.MappingTypes"/> values.</summary>
    public static bool IsDefined(int mappingType) =>
        Enum.IsDefined(typeof(LexRefTypeTags.MappingTypes), mappingType);

    /// <summary>Which object kinds a mapping type accepts: <c>sense</c>, <c>entry</c>, <c>entry-or-sense</c>, or <c>unknown</c>.</summary>
    public static string TargetKind(int mappingType) => (LexRefTypeTags.MappingTypes)mappingType switch
    {
        LexRefTypeTags.MappingTypes.kmtSenseCollection
            or LexRefTypeTags.MappingTypes.kmtSensePair
            or LexRefTypeTags.MappingTypes.kmtSenseAsymmetricPair
            or LexRefTypeTags.MappingTypes.kmtSenseTree
            or LexRefTypeTags.MappingTypes.kmtSenseSequence
            or LexRefTypeTags.MappingTypes.kmtSenseUnidirectional => "sense",
        LexRefTypeTags.MappingTypes.kmtEntryCollection
            or LexRefTypeTags.MappingTypes.kmtEntryPair
            or LexRefTypeTags.MappingTypes.kmtEntryAsymmetricPair
            or LexRefTypeTags.MappingTypes.kmtEntryTree
            or LexRefTypeTags.MappingTypes.kmtEntrySequence
            or LexRefTypeTags.MappingTypes.kmtEntryUnidirectional => "entry",
        LexRefTypeTags.MappingTypes.kmtEntryOrSenseCollection
            or LexRefTypeTags.MappingTypes.kmtEntryOrSensePair
            or LexRefTypeTags.MappingTypes.kmtEntryOrSenseAsymmetricPair
            or LexRefTypeTags.MappingTypes.kmtEntryOrSenseTree
            or LexRefTypeTags.MappingTypes.kmtEntryOrSenseSequence
            or LexRefTypeTags.MappingTypes.kmtEntryOrSenseUnidirectional => "entry-or-sense",
        _ => "unknown",
    };

    /// <summary>Whether the mapping type permits <see cref="ILexEntry"/> targets.</summary>
    public static bool AllowsEntry(int mappingType) => TargetKind(mappingType) is "entry" or "entry-or-sense";

    /// <summary>Whether the mapping type permits <see cref="ILexSense"/> targets.</summary>
    public static bool AllowsSense(int mappingType) => TargetKind(mappingType) is "sense" or "entry-or-sense";

    /// <summary>Whether order matters for this mapping type (asymmetric pairs, trees, unidirectional links, and sequences).</summary>
    public static bool IsDirected(int mappingType)
    {
        var type = (LexRefTypeTags.MappingTypes)mappingType;
        return LexRefTypeTags.IsAsymmetric(type) || LexRefTypeTags.IsSequence(type);
    }

    /// <summary>Whether the mapping type is an asymmetric pair where only the first two positions define the relation.</summary>
    public static bool IsAsymmetricPair(int mappingType) => (LexRefTypeTags.MappingTypes)mappingType is
        LexRefTypeTags.MappingTypes.kmtSenseAsymmetricPair
        or LexRefTypeTags.MappingTypes.kmtEntryAsymmetricPair
        or LexRefTypeTags.MappingTypes.kmtEntryOrSenseAsymmetricPair;

    /// <summary>Whether the mapping type is a tree or unidirectional relation where the first target is the owner/whole.</summary>
    public static bool IsRooted(int mappingType) => (LexRefTypeTags.MappingTypes)mappingType is
        LexRefTypeTags.MappingTypes.kmtSenseTree
        or LexRefTypeTags.MappingTypes.kmtEntryTree
        or LexRefTypeTags.MappingTypes.kmtEntryOrSenseTree
        or LexRefTypeTags.MappingTypes.kmtSenseUnidirectional
        or LexRefTypeTags.MappingTypes.kmtEntryUnidirectional
        or LexRefTypeTags.MappingTypes.kmtEntryOrSenseUnidirectional;

    /// <summary>Whether <paramref name="reference"/> already represents the relation from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static bool Matches(int mappingType, ILexReference reference, Guid from, Guid to)
    {
        var targets = reference.TargetsRS;
        if (targets.Count < 2) return false;
        if (!IsDirected(mappingType))
        {
            var hasFrom = false;
            var hasTo = false;
            foreach (var item in targets)
            {
                if (item.Guid == from) hasFrom = true;
                else if (item.Guid == to) hasTo = true;
            }
            return hasFrom && hasTo;
        }
        if (IsAsymmetricPair(mappingType))
            return targets[0].Guid == from && targets[1].Guid == to;
        if (IsRooted(mappingType))
            return targets[0].Guid == from && targets.Skip(1).Any(item => item.Guid == to);

        // Sequence: ordered relation where 'from' precedes 'to'.
        var fromIndex = -1;
        var toIndex = -1;
        for (var i = 0; i < targets.Count; i++)
        {
            if (targets[i].Guid == from && fromIndex < 0) fromIndex = i;
            if (targets[i].Guid == to) toIndex = i;
        }
        return fromIndex >= 0 && toIndex > fromIndex;
    }

    /// <summary>Finds an existing <see cref="ILexReference"/> matching (<paramref name="from"/>, <paramref name="to"/>), preferring an exact two-target relation.</summary>
    public static ILexReference? FindMatching(ILexRefType type, Guid from, Guid to)
    {
        ILexReference? multi = null;
        foreach (var member in type.MembersOC.OrderBy(item => item.Guid))
        {
            if (!Matches(type.MappingType, member, from, to)) continue;
            if (member.TargetsRS.Count == 2) return member;
            multi ??= member;
        }
        return multi;
    }

    /// <summary>Enumerates all <see cref="ILexRefType"/> items under <c>LexDbOA.ReferencesOA</c>, including nested possibilities.</summary>
    public static IEnumerable<ILexRefType> AllTypes(LcmCache cache)
    {
        var list = cache.LangProject.LexDbOA.ReferencesOA;
        if (list is null) yield break;
        foreach (var item in Walk(list.PossibilitiesOS))
            if (item is ILexRefType relationType)
                yield return relationType;
    }

    private static IEnumerable<ICmPossibility> Walk(IEnumerable<ICmPossibility> items)
    {
        foreach (var item in items)
        {
            yield return item;
            foreach (var child in Walk(item.SubPossibilitiesOS))
                yield return child;
        }
    }

    /// <summary>Resolves <paramref name="typeId"/> and verifies it belongs to <c>LexDbOA.ReferencesOA</c>.</summary>
    public static ILexRefType ResolveType(LcmCache cache, CanonicalId typeId)
    {
        ILexRefType type;
        try { type = ReferenceFieldLowering.Resolve<ILexRefType>(cache, typeId, LexicalRelationOperationKinds.Create); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw Refuse(RefusalCodes.LexicalRelationInvalidType,
                $"'{typeId.Value}' is not a lexical relation type in this project. " +
                "Run 'query lexical-relation-types' to list available types.");
        }
        ICmObject? owner = type;
        var list = cache.LangProject.LexDbOA.ReferencesOA;
        while (owner is not null && owner.Guid != list?.Guid) owner = owner.Owner;
        if (owner is null)
            throw Refuse(RefusalCodes.LexicalRelationInvalidType,
                $"'{typeId.Value}' does not belong to the project's lexical relations list.");
        if (!IsDefined(type.MappingType))
            throw Refuse(RefusalCodes.LexicalRelationInvalidType,
                $"Relation type '{TypeName(type)}' has unrecognized mapping type {type.MappingType}.");
        return type;
    }

    /// <summary>Resolves <paramref name="referenceId"/> as a lexical relation owned by a project relation type.</summary>
    public static (ILexReference Reference, ILexRefType Type) ResolveReference(LcmCache cache, CanonicalId referenceId)
    {
        ILexReference reference;
        try { reference = ReferenceFieldLowering.Resolve<ILexReference>(cache, referenceId, LexicalRelationOperationKinds.Delete); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw Refuse(RefusalCodes.LexicalRelationNotFound,
                $"'{referenceId.Value}' is not a lexical relation in this project.");
        }
        if (reference.Owner is not ILexRefType type)
            throw Refuse(RefusalCodes.LexicalRelationNotFound,
                $"Lexical relation '{referenceId.Value}' is not owned by a lexical relation type.");
        return (reference, type);
    }

    /// <summary>Resolves <paramref name="targetId"/> as an entry or sense allowed by <paramref name="type"/>'s mapping type.</summary>
    public static ICmObject ResolveTarget(LcmCache cache, ILexRefType type, CanonicalId targetId, string role)
    {
        ICmObject target;
        try { target = ReferenceFieldLowering.Resolve<ICmObject>(cache, targetId, LexicalRelationOperationKinds.Create); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw Refuse(RefusalCodes.LexicalRelationInvalidTarget,
                $"The '{role}' target '{targetId.Value}' must be an existing lexical entry or sense.");
        }
        var isEntry = target is ILexEntry;
        var isSense = target is ILexSense;
        if (!isEntry && !isSense)
            throw Refuse(RefusalCodes.LexicalRelationInvalidTarget,
                $"The '{role}' target '{targetId.Value}' must be a lexical entry or sense, not {target.ClassName}.");
        if (isEntry && !AllowsEntry(type.MappingType))
            throw Refuse(RefusalCodes.LexicalRelationIncompatibleTarget,
                $"Relation type '{TypeName(type)}' ({Name(type.MappingType)}) accepts only senses, " +
                $"but '{role}' target '{targetId.Value}' is a lexical entry ({DescribeTarget(target)}).");
        if (isSense && !AllowsSense(type.MappingType))
            throw Refuse(RefusalCodes.LexicalRelationIncompatibleTarget,
                $"Relation type '{TypeName(type)}' ({Name(type.MappingType)}) accepts only entries, " +
                $"but '{role}' target '{targetId.Value}' is a sense ({DescribeTarget(target)}).");
        return target;
    }

    /// <summary>Requires that <paramref name="from"/> and <paramref name="to"/> are distinct objects.</summary>
    public static void RequireDistinct(ICmObject from, ICmObject to)
    {
        if (from.Guid == to.Guid)
            throw Refuse(RefusalCodes.LexicalRelationSelfLink,
                $"A lexical relation cannot link {DescribeTarget(from)} to itself.");
    }

    /// <summary>Requires that a relation reference still has the exact expected targets in order.</summary>
    public static void RequireExpectedTargets(ILexReference reference, IReadOnlyList<CanonicalId> expectedTargets)
    {
        if (reference.TargetsRS.Select(item => item.Guid).SequenceEqual(expectedTargets.Select(item => item.ToGuid())))
            return;
        var actual = reference.TargetsRS.Select(item => CanonicalId.FromGuid(item.Guid).Value).ToArray();
        var wanted = expectedTargets.Select(item => item.Value).ToArray();
        throw Refuse(RefusalCodes.LexicalRelationStale,
            $"Lexical relation '{CanonicalId.FromGuid(reference.Guid).Value}' targets are " +
            $"[{string.Join(", ", actual)}], not expected [{string.Join(", ", wanted)}]; compose the edit again.");
    }

    /// <summary>Best display name of a lexical relation type.</summary>
    public static string TypeName(ILexRefType type) =>
        type.Name.BestAnalysisAlternative?.Text is { Length: > 0 } name ? name : CanonicalId.FromGuid(type.Guid).Value;

    /// <summary>Readable label for an entry or sense target.</summary>
    public static string DescribeTarget(ICmObject target) => target switch
    {
        ILexEntry entry => entry.HeadWord?.Text is { Length: > 0 } hw ? hw : CanonicalId.FromGuid(entry.Guid).Value,
        ILexSense sense => DescribeSense(sense),
        _ => CanonicalId.FromGuid(target.Guid).Value,
    };

    private static string DescribeSense(ILexSense sense)
    {
        var headword = sense.Entry?.HeadWord?.Text;
        var gloss = sense.Gloss?.BestAnalysisAlternative?.Text;
        if (!string.IsNullOrEmpty(headword) && !string.IsNullOrEmpty(gloss)) return $"{headword} '{gloss}'";
        if (!string.IsNullOrEmpty(headword)) return $"{headword} (sense {sense.LexSenseOutline?.Text})";
        if (!string.IsNullOrEmpty(gloss)) return gloss;
        return CanonicalId.FromGuid(sense.Guid).Value;
    }

    internal static ProposalRefusalException Refuse(string code, string message) =>
        new LexicalRelationRefusalException(code, message);
}

internal sealed class LexicalRelationCreateHandler : IOperationHandler
{
    internal static readonly LexicalRelationCreateHandler Instance = new();
    private const string Kind = LexicalRelationOperationKinds.Create;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Placement is not null || operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}' takes no placement or storage GUID.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var after = OperationSlotRegistry.After(operation);
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["targets"], Kind);
        var targetIds = RetargetPayloadParsing.Ids(after, "targets", Kind);
        if (targetIds.Count != 2)
            throw new ContractParseException($"'{Kind}' operation 'after.targets' must contain exactly 2 ids.");

        var (typeId, relationType) = TargetResolution.Resolve<ILexRefType>(cache, operation, Kind);
        LexicalRelationMapping.ResolveType(cache, typeId);
        CreateIdentity.RequireFresh(cache, entityId, Kind, "LexReference");
        var from = LexicalRelationMapping.ResolveTarget(cache, relationType, targetIds[0], "from");
        var to = LexicalRelationMapping.ResolveTarget(cache, relationType, targetIds[1], "to");
        LexicalRelationMapping.RequireDistinct(from, to);

        if (LexicalRelationMapping.FindMatching(relationType, from.Guid, to.Guid) is { } existing)
            throw LexicalRelationMapping.Refuse(RefusalCodes.LexicalRelationAlreadyExists,
                $"Relation type '{LexicalRelationMapping.TypeName(relationType)}' already links " +
                $"{LexicalRelationMapping.DescribeTarget(from)} and {LexicalRelationMapping.DescribeTarget(to)} " +
                $"(relation '{CanonicalId.FromGuid(existing.Guid).Value}').");

        var before = Read(relationType, entityId);
        var reference = cache.ServiceLocator.GetInstance<ILexReferenceFactory>().Create(entityId.ToGuid());
        relationType.MembersOC.Add(reference);
        reference.TargetsRS.Add(from);
        reference.TargetsRS.Add(to);
        touchedTargets.Add(typeId);
        return new ExpectedEffect(typeId, LexicalRelationOperationKinds.MembersField, before, Read(relationType, entityId));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var (typeId, relationType) = TargetResolution.Resolve<ILexRefType>(cache, operation, Kind);
        var current = Read(relationType, entityId);
        return new ExpectedEffect(typeId, LexicalRelationOperationKinds.MembersField, current, current);
    }

    private static Dictionary<string, string> Read(ILexRefType relationType, CanonicalId entityId)
    {
        var member = relationType.MembersOC.FirstOrDefault(item => item.Guid == entityId.ToGuid());
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        if (member is null) return state;
        state["id"] = entityId.Value;
        for (var i = 0; i < member.TargetsRS.Count; i++)
            state[$"target:{i}"] = CanonicalId.FromGuid(member.TargetsRS[i].Guid).Value;
        return state;
    }
}

internal sealed class LexicalRelationDeleteHandler : IOperationHandler
{
    internal static readonly LexicalRelationDeleteHandler Instance = new();
    private const string Kind = LexicalRelationOperationKinds.Delete;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Placement is not null || operation.EntityId is not null || operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}' takes no placement, entityId or storage GUID.");
        var after = OperationSlotRegistry.After(operation);
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["expectedTargets"], Kind);
        var expectedTargets = RetargetPayloadParsing.Ids(after, "expectedTargets", Kind, allowEmpty: true);

        var id = OperationSlotRegistry.Target(operation);
        var (reference, _) = LexicalRelationMapping.ResolveReference(cache, id);
        LexicalRelationMapping.RequireExpectedTargets(reference, expectedTargets);
        var before = ReadState(id, reference);
        touchedTargets.Add(id);
        reference.Delete();
        return new ExpectedEffect(id, LexicalRelationOperationKinds.MembersField, before,
            ReferenceFieldAlternatives.ToAlternatives(null));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, reference) = TargetResolution.Resolve<ILexReference>(cache, operation, Kind);
        var current = ReadState(id, reference);
        return new ExpectedEffect(id, LexicalRelationOperationKinds.MembersField, current, current);
    }

    private static Dictionary<string, string> ReadState(CanonicalId id, ILexReference reference)
    {
        var state = new Dictionary<string, string>(ReferenceFieldAlternatives.ToAlternatives(id), StringComparer.Ordinal);
        for (var i = 0; i < reference.TargetsRS.Count; i++)
            state[$"target:{i}"] = CanonicalId.FromGuid(reference.TargetsRS[i].Guid).Value;
        return state;
    }
}

internal sealed class LexicalRelationRemoveLinkHandler : IOperationHandler
{
    internal static readonly LexicalRelationRemoveLinkHandler Instance = new();
    private const string Kind = LexicalRelationOperationKinds.RemoveLink;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Placement is not null || operation.EntityId is not null || operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}' takes no placement, entityId or storage GUID.");
        var after = OperationSlotRegistry.After(operation);
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["remove", "expectedTargets"], Kind);
        var removeId = ClosedPayloadParsing.GetRequiredCanonicalId(after, "remove", Kind);
        var expectedTargets = RetargetPayloadParsing.Ids(after, "expectedTargets", Kind, allowEmpty: true);

        var id = OperationSlotRegistry.Target(operation);
        var (reference, _) = LexicalRelationMapping.ResolveReference(cache, id);
        LexicalRelationMapping.RequireExpectedTargets(reference, expectedTargets);
        var target = reference.TargetsRS.FirstOrDefault(item => item.Guid == removeId.ToGuid())
            ?? throw LexicalRelationMapping.Refuse(RefusalCodes.LexicalRelationStale,
                $"Target '{removeId.Value}' is not in lexical relation '{id.Value}'; compose the edit again.");
        if (reference.TargetsRS.Count <= 2)
            throw LexicalRelationMapping.Refuse(RefusalCodes.LexicalRelationStale,
                $"Lexical relation '{id.Value}' has only {reference.TargetsRS.Count} target(s); delete the relation instead.");

        touchedTargets.Add(id);
        var before = ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.TargetsRS);
        reference.TargetsRS.Remove(target);
        // LibLCM auto-deletes a LexReference if removing a target leaves fewer than 2 items.
        var afterState = reference.IsValidObject
            ? ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.TargetsRS)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        return new ExpectedEffect(id, LexicalRelationOperationKinds.TargetsField, before, afterState);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, reference) = TargetResolution.Resolve<ILexReference>(cache, operation, Kind);
        var current = ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.TargetsRS);
        return new ExpectedEffect(id, LexicalRelationOperationKinds.TargetsField, current, current);
    }
}

internal sealed class LexicalRelationRefusalException : ProposalRefusalException
{
    internal LexicalRelationRefusalException(string code, string message)
        : base(code, FailureReason.Refused, message, new Dictionary<string, string>()) { }
}
