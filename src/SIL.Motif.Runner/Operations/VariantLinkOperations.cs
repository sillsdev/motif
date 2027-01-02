using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the semantic edit, component removal, and deletion of a variant reference.</summary>
public static class VariantLinkOperationKinds
{
    public const string Set = "lexical/lexEntryRef/setVariantLink";
    public const string Delete = "lexical/lexEntry/deleteVariantRef";
    public const string RemoveComponent = "lexical/lexEntryRef/removeVariantComponent";

#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationHandlerRegistry.Register(Set, VariantLinkHandler.Instance);
        OperationSlotRegistry.RegisterMany(Set, operation =>
        [
            new(OperationSlotRegistry.Target(operation), SnapshotFields.LexEntryRefComponentLexemes, WholeField: true),
            new(OperationSlotRegistry.Target(operation), SnapshotFields.LexEntryRefVariantEntryTypes, WholeField: true),
        ]);

        OperationKindRegistry.Register(Delete);
        OperationHandlerRegistry.Register(Delete, VariantLinkDeleteHandler.Instance);
        OperationSlotRegistry.RegisterEntityDeletion(Delete);

        OperationKindRegistry.Register(RemoveComponent);
        OperationHandlerRegistry.Register(RemoveComponent, VariantLinkRemoveComponentHandler.Instance);
        OperationSlotRegistry.RegisterMany(RemoveComponent, operation =>
        [
            new(OperationSlotRegistry.Target(operation), SnapshotFields.LexEntryRefComponentLexemes, WholeField: true),
        ]);
    }
#pragma warning restore CA2255
}

/// <summary>Checks a variant link against the current project, including the reachable variant graph.</summary>
public static class VariantLinkSafety
{
    public static (ILexEntryRef Reference, ILexEntry Source) ResolveReference(LcmCache cache, CanonicalId referenceId)
    {
        var reference = ResolveObject<ILexEntryRef>(cache, referenceId, RefusalCodes.VariantInvalidReference,
            "The target must be a variant reference owned by an entry.");
        if (reference.RefType != LexEntryRefTags.krtVariant || reference.Owner is not ILexEntry source)
            throw Refuse(RefusalCodes.VariantInvalidReference, "The target must be a variant reference owned by an entry.");
        return (reference, source);
    }

    public static (ILexEntryRef Reference, ICmObject Component, ILexEntryType Type) Resolve(
        LcmCache cache, CanonicalId referenceId, CanonicalId componentId, CanonicalId typeId)
    {
        var (reference, source) = ResolveReference(cache, referenceId);
        var (component, type) = CheckLink(cache, source, componentId, typeId);
        return (reference, component, type);
    }

    /// <summary>Throws <see cref="RefusalCodes.VariantStaleReference"/> when the reference's components or types changed.</summary>
    public static void RequireExpected(ILexEntryRef reference,
        IReadOnlyList<CanonicalId> expectedComponents, IReadOnlyList<CanonicalId>? expectedTypes = null)
    {
        if (!reference.ComponentLexemesRS.Select(x => x.Guid).SequenceEqual(expectedComponents.Select(x => x.ToGuid())))
        {
            var actual = reference.ComponentLexemesRS.Select(x => CanonicalId.FromGuid(x.Guid).Value).ToArray();
            var wanted = expectedComponents.Select(x => x.Value).ToArray();
            throw Refuse(RefusalCodes.VariantStaleReference,
                $"The variant reference's components are [{string.Join(", ", actual)}], not expected [{string.Join(", ", wanted)}]; compose the change again.");
        }
        if (expectedTypes is not null &&
            !reference.VariantEntryTypesRS.Select(x => x.Guid).SequenceEqual(expectedTypes.Select(x => x.ToGuid())))
            throw Refuse(RefusalCodes.VariantStaleReference,
                "The variant reference has changed; compose the link again.");
    }

    /// <summary>Throws <see cref="RefusalCodes.VariantUnlinkLeavesSenseless"/> when removing a variant reference leaves the entry with no sense and no other entry ref.</summary>
    public static void RequireUnlinkKeepsMeaning(ILexEntry source, ILexEntryRef reference, bool allowSenseless)
    {
        if (allowSenseless) return;
        if (source.SensesOS.Count > 0) return;
        if (source.EntryRefsOS.Any(other => other.Guid != reference.Guid)) return;
        throw Refuse(RefusalCodes.VariantUnlinkLeavesSenseless,
            $"Removing variant reference '{CanonicalId.FromGuid(reference.Guid).Value}' would leave " +
            $"{SenseRemoval.Describe(source)} with no sense and no remaining variant or complex-form link. " +
            "Add a sense first, delete the entry with compose-delete-lexical-entry, or pass allowSenseless: true.");
    }


    /// <summary>Checks a proposed component and variant type for a variant entry: the component must be an entry or
    /// sense, the type must be in the variant types list, and the link must be neither a self-link nor a cycle.</summary>
    public static (ICmObject Component, ILexEntryType Type) CheckLink(
        LcmCache cache, ILexEntry source, CanonicalId componentId, CanonicalId typeId) =>
        CheckLink(cache, source, componentId, typeId, null);

    /// <summary>As <see cref="CheckLink(LcmCache, ILexEntry, CanonicalId, CanonicalId)"/>, also following variant
    /// links a bulk composer has staged but not applied, as entry to main-entry edges.</summary>
    public static (ICmObject Component, ILexEntryType Type) CheckLink(
        LcmCache cache, ILexEntry source, CanonicalId componentId, CanonicalId typeId,
        IReadOnlyDictionary<Guid, List<Guid>>? staged)
    {
        var component = ResolveObject<ICmObject>(cache, componentId, RefusalCodes.VariantInvalidComponent,
            "The component must be an entry or sense.");
        var type = ResolveObject<ILexEntryType>(cache, typeId, RefusalCodes.VariantInvalidType,
            "The type must belong to the variant types list.");
        CheckType(cache, type);
        CheckComponent(cache, source, component, staged);
        return (component, type);
    }

    /// <summary>Requires ancestry under the project's variant types list, including nested types.</summary>
    public static void CheckType(LcmCache cache, ILexEntryType type)
    {
        if (IsInList(type, cache.LangProject.LexDbOA.VariantEntryTypesOA)) return;
        if (IsInList(type, cache.LangProject.LexDbOA.ComplexEntryTypesOA))
        {
            var name = type.Name.BestAnalysisAlternative.Text;
            var label = string.IsNullOrWhiteSpace(name) || name == "***" ? CanonicalId.FromGuid(type.Guid).Value : $"'{name}'";
            throw Refuse(RefusalCodes.VariantInvalidType,
                $"The type {label} is a complex-form type, not a variant type. " +
                "To author a new complex-form entry, use compose-author-lexical-entry with 'components' and 'complexFormType'.");
        }
        throw Refuse(RefusalCodes.VariantInvalidType, "The type must belong to the variant types list.");
    }

    private static bool IsInList(ICmObject item, ICmPossibilityList? list)
    {
        if (list is null) return false;
        for (ICmObject? owner = item; owner is not null; owner = owner.Owner)
            if (owner.Guid == list.Guid) return true;
        return false;
    }

    /// <summary>Requires an entry or sense component without a self-link or a reachable variant cycle.</summary>
    public static void CheckComponent(LcmCache cache, ILexEntry source, ICmObject component,
        IReadOnlyDictionary<Guid, List<Guid>>? staged = null)
    {
        var destination = OwningEntry(component) ?? throw Refuse(RefusalCodes.VariantInvalidComponent, "The component must be an entry or sense.");
        if (destination.Guid == source.Guid)
            throw Refuse(RefusalCodes.VariantSelfLink,
                $"A variant cannot link to its own entry or sense: {SenseRemoval.Describe(source)} cannot be a " +
                $"variant of {SenseRemoval.Describe(component)}.");
        var pending = new Stack<ILexEntry>();
        var seen = new HashSet<Guid>();
        var through = new Dictionary<Guid, Guid>();
        pending.Push(destination);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current.Guid == source.Guid)
            {
                var between = new List<string>();
                for (var step = through.GetValueOrDefault(current.Guid); step != Guid.Empty && step != destination.Guid;
                     step = through.GetValueOrDefault(step))
                    between.Insert(0, SenseRemoval.Describe(cache.ServiceLocator.GetObject(step)));
                var route = between.Count == 0 ? "directly" : $"through {string.Join(" -> ", between)}";
                throw Refuse(RefusalCodes.VariantCycle,
                    $"The variant link would form a cycle: {SenseRemoval.Describe(destination)} is already, {route}, " +
                    $"a variant of {SenseRemoval.Describe(source)}.");
            }
            if (!seen.Add(current.Guid)) continue;
            if (staged is not null && staged.TryGetValue(current.Guid, out var stagedTargets))
                foreach (var target in stagedTargets)
                    if (cache.ServiceLocator.GetObject(target) is ILexEntry stagedEntry)
                    {
                        through.TryAdd(stagedEntry.Guid, current.Guid);
                        pending.Push(stagedEntry);
                    }
            foreach (var next in current.EntryRefsOS.Where(r => r.RefType == LexEntryRefTags.krtVariant)
                         .SelectMany(r => r.ComponentLexemesRS).Select(OwningEntry).OfType<ILexEntry>())
            {
                through.TryAdd(next.Guid, current.Guid);
                pending.Push(next);
            }
        }
    }

    /// <summary>Throws the already-linked error when the source entry is a variant of the component.</summary>
    public static void RequireNotLinked(ILexEntry source, ICmObject component)
    {
        if (source.EntryRefsOS.Any(r => r.RefType == LexEntryRefTags.krtVariant &&
                                        r.ComponentLexemesRS.Any(c => c.Guid == component.Guid)))
            throw Refuse(RefusalCodes.VariantAlreadyLinked,
                $"{SenseRemoval.Describe(source)} is already a variant of {SenseRemoval.Describe(component)}.");
    }

    internal static VariantLinkRefusalException Refuse(string code, string message) => new(code, message);

    internal static T ResolveObject<T>(LcmCache cache, CanonicalId id, string code, string message) where T : ICmObject
    {
        try { return ReferenceFieldLowering.Resolve<T>(cache, id, VariantLinkOperationKinds.Set); }
        catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException or ArgumentException)
        { throw Refuse(code, message); }
    }

    private static ILexEntry? OwningEntry(ICmObject item)
    {
        if (item is ILexEntry entry) return entry;
        if (item is not ILexSense) return null;
        ICmObject? current = item.Owner;
        while (current is ILexSense) current = current.Owner;
        return current as ILexEntry;
    }
}

internal sealed class VariantLinkHandler : ICompoundOperationHandler
{
    internal static readonly VariantLinkHandler Instance = new();
    private const string Kind = VariantLinkOperationKinds.Set;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets) =>
        ApplyAndCaptureEffects(cache, operation, touchedTargets)[0];

    public IReadOnlyList<ExpectedEffect> ApplyAndCaptureEffects(LcmCache cache, OperationEnvelope operation,
        List<CanonicalId> touchedTargets)
    {
        var (id, reference, component, type, beforeComponents, beforeTypes) = Resolve(cache, operation);
        touchedTargets.Add(id);
        reference.ComponentLexemesRS.Clear();
        reference.ComponentLexemesRS.Add(component);
        reference.VariantEntryTypesRS.Clear();
        reference.VariantEntryTypesRS.Add(type);
        return Effects(id, reference, beforeComponents, beforeTypes);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation) =>
        ReadCurrentFootprintEffects(cache, operation)[0];

    public IReadOnlyList<ExpectedEffect> ReadCurrentFootprintEffects(LcmCache cache, OperationEnvelope operation)
    {
        var (id, reference) = TargetResolution.Resolve<ILexEntryRef>(cache, operation, Kind);
        var beforeComponents = ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.ComponentLexemesRS);
        var beforeTypes = ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.VariantEntryTypesRS);
        return Effects(id, reference, beforeComponents, beforeTypes);
    }

    private static (CanonicalId, ILexEntryRef, ICmObject, ILexEntryType,
        IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var after = OperationSlotRegistry.After(operation);
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["component", "variantType", "expectedComponents", "expectedTypes"], Kind);
        var component = ClosedPayloadParsing.GetRequiredCanonicalId(after, "component", Kind);
        var type = ClosedPayloadParsing.GetRequiredCanonicalId(after, "variantType", Kind);
        var expectedComponents = RetargetPayloadParsing.Ids(after, "expectedComponents", Kind, allowEmpty: true);
        var expectedTypes = RetargetPayloadParsing.Ids(after, "expectedTypes", Kind, allowEmpty: true);
        var id = OperationSlotRegistry.Target(operation);
        var (reference, target, variantType) = VariantLinkSafety.Resolve(cache, id, component, type);
        VariantLinkSafety.RequireExpected(reference, expectedComponents, expectedTypes);
        return (id, reference, target, variantType,
            ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.ComponentLexemesRS),
            ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.VariantEntryTypesRS));
    }

    private static IReadOnlyList<ExpectedEffect> Effects(CanonicalId id, ILexEntryRef reference,
        IReadOnlyDictionary<string, string> components, IReadOnlyDictionary<string, string> types) =>
    [
        new(id, SnapshotFields.LexEntryRefComponentLexemes, components,
            ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.ComponentLexemesRS)),
        new(id, SnapshotFields.LexEntryRefVariantEntryTypes, types,
            ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.VariantEntryTypesRS)),
    ];
}

internal sealed class VariantLinkDeleteHandler : IOperationHandler
{
    internal static readonly VariantLinkDeleteHandler Instance = new();
    private const string Kind = VariantLinkOperationKinds.Delete;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = OperationSlotRegistry.After(operation);
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["expectedComponents", "expectedTypes", "allowSenseless"], Kind);
        var expectedComponents = RetargetPayloadParsing.Ids(after, "expectedComponents", Kind, allowEmpty: true);
        var expectedTypes = RetargetPayloadParsing.Ids(after, "expectedTypes", Kind, allowEmpty: true);
        var allowSenseless = false;
        if (after.TryGetProperty("allowSenseless", out var flag))
            allowSenseless = flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean()
                : throw new ContractParseException($"'{Kind}' operation 'after.allowSenseless' must be true or false.");
        var id = OperationSlotRegistry.Target(operation);
        var (reference, source) = VariantLinkSafety.ResolveReference(cache, id);
        VariantLinkSafety.RequireExpected(reference, expectedComponents, expectedTypes);
        VariantLinkSafety.RequireUnlinkKeepsMeaning(source, reference, allowSenseless);
        touchedTargets.Add(id);
        var before = ReferenceFieldAlternatives.ToAlternatives(id);
        source.EntryRefsOS.Remove(reference);
        return new ExpectedEffect(id, SnapshotFields.LexEntryEntryRefs, before, ReferenceFieldAlternatives.ToAlternatives(null));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, _) = TargetResolution.Resolve<ILexEntryRef>(cache, operation, Kind);
        var current = ReferenceFieldAlternatives.ToAlternatives(id);
        return new ExpectedEffect(id, SnapshotFields.LexEntryEntryRefs, current, current);
    }
}

internal sealed class VariantLinkRemoveComponentHandler : IOperationHandler
{
    internal static readonly VariantLinkRemoveComponentHandler Instance = new();
    private const string Kind = VariantLinkOperationKinds.RemoveComponent;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = OperationSlotRegistry.After(operation);
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["component", "expectedComponents", "expectedTypes"], Kind);
        var componentId = ClosedPayloadParsing.GetRequiredCanonicalId(after, "component", Kind);
        var expectedComponents = RetargetPayloadParsing.Ids(after, "expectedComponents", Kind, allowEmpty: true);
        var expectedTypes = RetargetPayloadParsing.Ids(after, "expectedTypes", Kind, allowEmpty: true);
        var id = OperationSlotRegistry.Target(operation);
        var (reference, _) = VariantLinkSafety.ResolveReference(cache, id);
        VariantLinkSafety.RequireExpected(reference, expectedComponents, expectedTypes);
        var component = reference.ComponentLexemesRS.FirstOrDefault(x => x.Guid == componentId.ToGuid())
            ?? throw VariantLinkSafety.Refuse(RefusalCodes.VariantStaleReference,
                $"Component '{componentId.Value}' is not on variant reference '{id.Value}'; compose the unlink again.");
        if (reference.ComponentLexemesRS.Count <= 1)
            throw VariantLinkSafety.Refuse(RefusalCodes.VariantStaleReference,
                $"Variant reference '{id.Value}' has only one component left; delete the reference instead.");
        touchedTargets.Add(id);
        var before = ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.ComponentLexemesRS);
        reference.ComponentLexemesRS.Remove(component);
        return new ExpectedEffect(id, SnapshotFields.LexEntryRefComponentLexemes, before,
            ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.ComponentLexemesRS));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, reference) = TargetResolution.Resolve<ILexEntryRef>(cache, operation, Kind);
        var current = ReferenceSequenceFieldSnapshotting.ReadAlternatives(reference.ComponentLexemesRS);
        return new ExpectedEffect(id, SnapshotFields.LexEntryRefComponentLexemes, current, current);
    }
}

internal sealed class VariantLinkRefusalException : ProposalRefusalException
{
    internal VariantLinkRefusalException(string code, string message)
        : base(code, FailureReason.Refused, message, new Dictionary<string, string>()) { }
}
