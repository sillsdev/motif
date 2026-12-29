using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the creation of a complex-form reference on an existing or earlier-staged entry.</summary>
public static class ComplexFormRefCreateOperationKinds
{
    public const string Create = "lexical/lexEntry/createComplexFormRef";

#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationHandlerRegistry.Register(Create, ComplexFormRefCreateHandler.Instance,
            new FieldWriteCapability("LexEntry", "EntryRefs", RecordWriteVerb.AddObject, Shape: FieldWriteShape.ComplexFormReference)
            { Payload = FieldWritePayload.Generic, ChildClasses = ["LexEntryRef"] });
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.LexEntryEntryRefs, false);
    }
#pragma warning restore CA2255
}

/// <summary>
/// Builds the complex-form reference the way FieldWorks does. InsertEntryDlg.CreateNewEntryInternal (its m_fComplexForm branch)
/// makes a LexEntryRef with RefType krtComplexForm and ComplexEntryTypes; the lexicon editor then adds each component to
/// ComponentLexemes (EntrySequenceReferenceLauncher.AddNewObjectsToProperty, mirrored by DetailComposer.ApplyComponentLexemesAddCoupling),
/// which also lists the component in ShowComplexFormsIn unless the type is a derivation; LibLCM lists every new primary lexeme there
/// whatever the type. This payload names the components, the optional primary lexemes (a subset of the components) and the optional
/// ShowComplexFormsIn, which defaults to the components, or for a derivation to the primary lexemes.
/// </summary>
internal sealed class ComplexFormRefCreateHandler : IOperationHandler
{
    internal static readonly ComplexFormRefCreateHandler Instance = new();
    private const string Kind = ComplexFormRefCreateOperationKinds.Create;
    private static readonly MethodInfo SetVectorProperty = ResolveSetVectorProperty();
    private static readonly PropertyInfo UnitOfWorkServiceProperty = ResolveUnitOfWorkServiceProperty();
    private static readonly MethodInfo RegisterVirtualVectorModified = ResolveRegisterVirtualVectorModified();

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}': storage GUID overrides are not supported for this create.");
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var after = OperationSlotRegistry.After(operation);
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after,
            ["complexTypes", "components", "primaryLexemes", "showComplexFormsIn", "hideMinorEntry"], Kind);
        var typeIds = RetargetPayloadParsing.Ids(after, "complexTypes", Kind, allowEmpty: true);
        var componentIds = RetargetPayloadParsing.Ids(after, "components", Kind);
        var primaryIds = after.TryGetProperty("primaryLexemes", out _) ? RetargetPayloadParsing.Ids(after, "primaryLexemes", Kind, allowEmpty: true) : [];
        var showIds = after.TryGetProperty("showComplexFormsIn", out _)
            ? RetargetPayloadParsing.Ids(after, "showComplexFormsIn", Kind, allowEmpty: true) : null;
        var hideMinorEntry = false;
        if (after.TryGetProperty("hideMinorEntry", out var hide))
            hideMinorEntry = hide.ValueKind is JsonValueKind.True or JsonValueKind.False ? hide.GetBoolean()
                : throw new ContractParseException($"'{Kind}' operation 'after.hideMinorEntry' must be true or false.");
        var (id, entry) = TargetResolution.Resolve<ILexEntry>(cache, operation, Kind);
        CreateIdentity.RequireFresh(cache, entityId, Kind, "LexEntryRef");

        var types = typeIds.Select(type => CheckType(cache, type)).ToList();
        var components = componentIds.Select(component => CheckComponent(cache, entry, component)).ToList();
        var primaries = primaryIds.Select(item => Subset(cache, components, item, "primary lexemes")).ToList();
        var shows = showIds?.Select(item => Subset(cache, components, item, "ShowComplexFormsIn")).ToList();
        if (shows is null)
        {
            var derivation = cache.ServiceLocator.GetInstance<ILexEntryTypeRepository>()
                .TryGetObject(LexEntryTypeTags.kguidLexTypDerivation, out var found) ? found : null;
            shows = derivation is not null && types.Any(type => type.Guid == derivation.Guid) ? primaries : components;
        }

        if (entry.EntryRefsOS.Where(item => item.RefType == LexEntryRefTags.krtComplexForm)
            .SelectMany(item => item.ComponentLexemesRS).Any(linked => components.Any(component => component.Guid == linked.Guid)))
            throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent,
                "The entry already has a complex-form link to this component.");

        var before = Read(entry, entityId);
        touchedTargets.Add(id);
        var reference = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create(entityId.ToGuid());
        entry.EntryRefsOS.Add(reference);
        reference.RefType = LexEntryRefTags.krtComplexForm;
        reference.HideMinorEntry = hideMinorEntry ? 1 : 0;
        foreach (var type in types) reference.ComplexEntryTypesRS.Add(type);
        // In a DeferredWrites batch, write sequences without eager per-add virtual scans and flush once at Complete.
        var batch = DeferredWrites.Current(cache);
        if (batch is not null)
        {
            SetReferenceSequence(reference, LexEntryRefTags.kflidComponentLexemes, components);
            SetReferenceSequence(reference, LexEntryRefTags.kflidPrimaryLexemes, primaries);
            SetReferenceSequence(reference, LexEntryRefTags.kflidShowComplexFormsIn, shows);
            PendingVirtuals.Record(cache, batch, components, primaries, shows);
        }
        else
        {
            try
            {
                foreach (var component in components) reference.ComponentLexemesRS.Add(component);
                foreach (var primary in primaries) reference.PrimaryLexemesRS.Add(primary);
                ListExactly(reference.ShowComplexFormsInRS, shows);
            }
            catch (ArgumentException exception)
            {
                entry.EntryRefsOS.Remove(reference);
                throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent,
                    "FieldWorks does not take these components for a complex form: " + exception.Message);
            }
        }
        return new ExpectedEffect(id, SnapshotFields.LexEntryEntryRefs, before, Read(entry, entityId));
    }

    private static MethodInfo ResolveSetVectorProperty()
    {
        var contract = typeof(LcmCache).Assembly.GetType("SIL.LCModel.ICmObjectInternal")
            ?? throw new MissingMethodException("SIL.LCModel.ICmObjectInternal was not found; check the SIL.LCModel pin.");
        return contract.GetMethod("SetProperty", [typeof(int), typeof(Guid[]), typeof(bool)])
            ?? throw new MissingMethodException("SIL.LCModel.ICmObjectInternal.SetProperty(int, Guid[], bool) was not found; check the SIL.LCModel pin.");
    }

    private static PropertyInfo ResolveUnitOfWorkServiceProperty()
    {
        var locatorInternal = typeof(LcmCache).Assembly.GetType("SIL.LCModel.IServiceLocatorInternal")
            ?? throw new MissingMethodException("SIL.LCModel.IServiceLocatorInternal was not found; check the SIL.LCModel pin.");
        return locatorInternal.GetProperty("UnitOfWorkService")
            ?? throw new MissingMethodException("SIL.LCModel.IServiceLocatorInternal.UnitOfWorkService was not found; check the SIL.LCModel pin.");
    }

    private static MethodInfo ResolveRegisterVirtualVectorModified() =>
        UnitOfWorkServiceProperty.PropertyType.GetMethod("RegisterVirtualAsModified", [typeof(ICmObject), typeof(int), typeof(Guid[]), typeof(Guid[])])
            ?? throw new MissingMethodException("IUnitOfWorkService.RegisterVirtualAsModified(ICmObject, int, Guid[], Guid[]) was not found; check the SIL.LCModel pin.");

    // Only call on a freshly created LexEntryRef: ReplaceAll(..., false) skips RegisterObjectAsModified.
    private static void SetReferenceSequence(ILexEntryRef reference, int flid, IReadOnlyList<ICmObject> items)
    {
        if (items.Count == 0) return;
        var guids = new Guid[items.Count];
        for (var index = 0; index < items.Count; index++) guids[index] = items[index].Guid;
        SetVectorProperty.Invoke(reference, [flid, guids, false]);
    }

    // What already matches stays, such as the primary lexeme FieldWorks listed itself: a removal scans every entry.
    internal static void ListExactly<T>(IList<T> listed, IReadOnlyList<T> wanted)
    {
        if (!listed.SequenceEqual(wanted.Take(listed.Count))) listed.Clear();
        for (var index = listed.Count; index < wanted.Count; index++) listed.Add(wanted[index]);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var entityId = operation.EntityId ?? throw new InvalidOperationException($"'{Kind}' requires entityId.");
        var (id, entry) = TargetResolution.Resolve<ILexEntry>(cache, operation, Kind);
        var current = Read(entry, entityId);
        if (!entry.EntryRefsOS.Any(item => item.Guid == entityId.ToGuid()))
            CreateIdentity.AddCollision(cache, entityId, null, current);
        return new ExpectedEffect(id, SnapshotFields.LexEntryEntryRefs, current, current);
    }

    private static ILexEntryType CheckType(LcmCache cache, CanonicalId id)
    {
        var type = VariantLinkSafety.ResolveObject<ILexEntryType>(cache, id, RefusalCodes.VariantInvalidType,
            "The type must belong to the complex form types list.");
        ICmObject? owner = type;
        var list = cache.LangProject.LexDbOA.ComplexEntryTypesOA;
        while (owner is not null && owner.Guid != list?.Guid) owner = owner.Owner;
        if (owner is null)
            throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidType, "The type must belong to the complex form types list.");
        return type;
    }

    // An entry or sense other than the form itself or its senses, not already leading back to it.
    private static ICmObject CheckComponent(LcmCache cache, ILexEntry source, CanonicalId id)
    {
        var component = VariantLinkSafety.ResolveObject<ICmObject>(cache, id, RefusalCodes.VariantInvalidComponent,
            "The component must be an entry or sense.");
        var owning = OwningEntry(component) ?? throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent,
            "The component must be an entry or sense.");
        if (owning.Guid == source.Guid)
            throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent, "A complex form cannot have its own entry or sense as a component.");
        var pending = new Stack<ILexEntry>([owning]);
        var seen = new HashSet<Guid>();
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current.Guid == source.Guid)
                throw VariantLinkSafety.Refuse(RefusalCodes.VariantCycle,
                    "The complex-form link would form a cycle: the component is already, through its own components, a complex form of the new entry.");
            if (!seen.Add(current.Guid)) continue;
            foreach (var next in current.EntryRefsOS.Where(item => item.RefType == LexEntryRefTags.krtComplexForm)
                         .SelectMany(item => item.ComponentLexemesRS).Select(OwningEntry).OfType<ILexEntry>())
                pending.Push(next);
        }
        // Match LibLCM's AllComponents check (krtComplexForm and krtVariant edges) with a visited set.
        CheckLibLcmComponentCycle(source, owning);
        return component;
    }

    private static void CheckLibLcmComponentCycle(ILexEntry source, ILexEntry start)
    {
        var pending = new Stack<ILexEntry>([start]);
        var seen = new HashSet<Guid>();
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current.Guid)) continue;
            foreach (var item in current.EntryRefsOS)
            {
                if (item.RefType != LexEntryRefTags.krtComplexForm && item.RefType != LexEntryRefTags.krtVariant)
                    continue;
                foreach (var linked in item.ComponentLexemesRS)
                {
                    var target = OwningEntry(linked);
                    if (target is null) continue;
                    if (target.Guid == source.Guid)
                        throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent,
                            "FieldWorks does not take these components for a complex form: components can't have circular references.");
                    if (linked is ILexEntry nextEntry && !seen.Contains(nextEntry.Guid))
                        pending.Push(nextEntry);
                }
            }
        }
    }

    private static ICmObject Subset(LcmCache cache, List<ICmObject> components, CanonicalId id, string what)
    {
        var item = VariantLinkSafety.ResolveObject<ICmObject>(cache, id, RefusalCodes.VariantInvalidComponent,
            "The " + what + " must be components of the complex form.");
        return components.FirstOrDefault(component => component.Guid == item.Guid) ??
            throw VariantLinkSafety.Refuse(RefusalCodes.VariantInvalidComponent, "The " + what + " must be components of the complex form.");
    }

    private static ILexEntry? OwningEntry(ICmObject item)
    {
        if (item is ILexEntry entry) return entry;
        if (item is not ILexSense) return null;
        ICmObject? current = item.Owner;
        while (current is ILexSense) current = current.Owner;
        return current as ILexEntry;
    }

    private static Dictionary<string, string> Read(ILexEntry entry, CanonicalId entityId) =>
        entry.EntryRefsOS.Any(item => item.Guid == entityId.ToGuid())
            ? new(StringComparer.Ordinal) { ["ref"] = entityId.Value } : new(StringComparer.Ordinal);

    [Flags]
    private enum PendingFlags : byte
    {
        None = 0,
        ComplexFormEntries = 1,
        Subentries = 2,
        AllSubentries = 4,
        VisibleComplexFormEntries = 8,
        VisibleComplexFormBackRefs = 16,
        ComplexFormsNotSubentries = 32,
    }

    // Flushes virtual backref notifications once per distinct target using incoming refs, not AllInstances scans.
    private sealed class PendingVirtuals(LcmCache cache, DeferredWrites.Batch batch)
    {
        private static readonly ConditionalWeakTable<DeferredWrites.Batch, PendingVirtuals> ByBatch = new();
        private readonly Dictionary<ICmObject, PendingFlags> _targets = new();

        public static void Record(LcmCache cache, DeferredWrites.Batch batch,
            IReadOnlyList<ICmObject> components, IReadOnlyList<ICmObject> primaries, IReadOnlyList<ICmObject> shows)
        {
            if (!ByBatch.TryGetValue(batch, out var pending))
            {
                pending = new PendingVirtuals(cache, batch);
                ByBatch.Add(batch, pending);
                batch.Hold(pending, pending.Flush, pending.Clear);
            }
            pending.AddTargets(components, primaries, shows);
        }

        private void AddTargets(IReadOnlyList<ICmObject> components, IReadOnlyList<ICmObject> primaries,
            IReadOnlyList<ICmObject> shows)
        {
            foreach (var component in components)
                Add(component, PendingFlags.ComplexFormEntries | PendingFlags.VisibleComplexFormBackRefs);
            foreach (var primary in primaries)
            {
                Add(primary, PendingFlags.Subentries | PendingFlags.VisibleComplexFormBackRefs |
                    PendingFlags.ComplexFormsNotSubentries | PendingFlags.VisibleComplexFormEntries);
                if (OwningEntry(primary) is { } owner) Add(owner, PendingFlags.AllSubentries);
            }
            foreach (var show in shows)
                Add(show, PendingFlags.VisibleComplexFormBackRefs | PendingFlags.ComplexFormsNotSubentries |
                    PendingFlags.VisibleComplexFormEntries);
        }

        private void Add(ICmObject target, PendingFlags flags) =>
            _targets[target] = _targets.GetValueOrDefault(target) | flags;

        private void Clear()
        {
            _targets.Clear();
            ByBatch.Remove(batch);
        }

        private void Flush()
        {
            try
            {
                if (_targets.Count == 0) return;
                var uow = UnitOfWorkServiceProperty.GetValue(cache.ServiceLocator)
                    ?? throw new InvalidOperationException("LibLCM did not provide IUnitOfWorkService.");
                var mdc = cache.MetaDataCacheAccessor;
                var entryRepo = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
                var entryRefRepo = cache.ServiceLocator.GetInstance<ILexEntryRefRepository>();
                var collator = cache.LangProject.DefaultVernacularWritingSystem.DefaultCollation.Collator;
                var headWords = new Dictionary<ILexEntry, string>();
                var orderings = LoadOrderings();

                string HeadWord(ILexEntry entry)
                {
                    if (headWords.TryGetValue(entry, out var cached)) return cached;
                    var text = entry.HeadWord.Text ?? string.Empty;
                    headWords[entry] = text;
                    return text;
                }

                List<ILexEntry> SortEntries(IEnumerable<ILexEntry> items)
                {
                    var list = new List<ILexEntry>(items);
                    list.Sort((left, right) => collator.Compare(HeadWord(left), HeadWord(right)));
                    return list;
                }

                List<ILexEntryRef> SortEntryRefs(IEnumerable<ILexEntryRef> items)
                {
                    var list = new List<ILexEntryRef>(items);
                    list.Sort((left, right) => collator.Compare(HeadWord((ILexEntry)left.Owner), HeadWord((ILexEntry)right.Owner)));
                    return list;
                }

                List<T> ApplyOrdering<T>(ICmObject parent, string fieldName, List<T> unmodified) where T : class, ICmObject
                {
                    if (orderings is null || !orderings.TryGetValue((parent.Guid, fieldName), out var voList))
                        return unmodified;
                    var inputSet = new HashSet<ICmObject>(unmodified);
                    var voSet = new HashSet<ICmObject>(voList);
                    var result = new List<T>(unmodified.Count);
                    foreach (var item in voList)
                        if (inputSet.Contains(item) && item is T typed) result.Add(typed);
                    foreach (var item in unmodified)
                        if (!voSet.Contains(item)) result.Add(item);
                    return result;
                }

                static Guid[] GuidsOf<T>(IEnumerable<T> items) where T : ICmObject
                {
                    if (items is ICollection<T> collection)
                    {
                        var guids = new Guid[collection.Count];
                        var index = 0;
                        foreach (var item in collection) guids[index++] = item.Guid;
                        return guids;
                    }
                    return items.Select(item => item.Guid).ToArray();
                }

                void Register(ICmObject target, string fieldName, Guid[] guids)
                {
                    var flid = mdc.GetFieldId2(target.ClassID, fieldName, true);
                    RegisterVirtualVectorModified.Invoke(uow, [target, flid, Array.Empty<Guid>(), guids]);
                }

                foreach (var (target, flags) in _targets)
                {
                    if (!target.IsValidObject) continue;
                    if (flags.HasFlag(PendingFlags.ComplexFormEntries))
                        Register(target, "ComplexFormEntries", GuidsOf(entryRepo.GetComplexFormEntries(target)));
                    if (flags.HasFlag(PendingFlags.Subentries))
                    {
                        var subentries = new HashSet<ILexEntry>();
                        foreach (var ler in entryRefRepo.GetSubentriesOfEntryOrSense(target))
                            if (ler.Owner is ILexEntry owner) subentries.Add(owner);
                        Register(target, "Subentries", GuidsOf(SortEntries(subentries)));
                    }
                    if (flags.HasFlag(PendingFlags.AllSubentries) && target is ILexEntry owningEntry)
                    {
                        var allTargets = new List<ICmObject>(owningEntry.AllSenses.Count + 1) { owningEntry };
                        allTargets.AddRange(owningEntry.AllSenses);
                        Register(owningEntry, "AllSubentries", GuidsOf(entryRefRepo.GetSubentriesOfEntryOrSense(allTargets)));
                    }

                    var needVisibleBackRefs = flags.HasFlag(PendingFlags.VisibleComplexFormBackRefs) ||
                        flags.HasFlag(PendingFlags.ComplexFormsNotSubentries);
                    var needVisibleEntries = flags.HasFlag(PendingFlags.VisibleComplexFormEntries);
                    if (!needVisibleBackRefs && !needVisibleEntries) continue;

                    var visibleRefs = entryRefRepo.VisibleEntryRefsOfEntryOrSense(target).ToList();
                    if (needVisibleBackRefs)
                    {
                        var backRefs = ApplyOrdering(target, "VisibleComplexFormBackRefs", SortEntryRefs(visibleRefs));
                        if (flags.HasFlag(PendingFlags.VisibleComplexFormBackRefs))
                            Register(target, "VisibleComplexFormBackRefs", GuidsOf(backRefs));
                        if (flags.HasFlag(PendingFlags.ComplexFormsNotSubentries))
                            Register(target, "ComplexFormsNotSubentries",
                                GuidsOf(backRefs.Where(ler => !ler.PrimaryLexemesRS.Contains(target))));
                    }
                    if (needVisibleEntries)
                    {
                        var visibleEntries = new HashSet<ILexEntry>();
                        foreach (var ler in visibleRefs)
                            if (ler.Owner is ILexEntry owner) visibleEntries.Add(owner);
                        var sorted = SortEntries(visibleEntries);
                        // Only LexEntry.VisibleComplexFormEntries honors VirtualOrdering in LibLCM.
                        if (target is ILexEntry) sorted = ApplyOrdering(target, "VisibleComplexFormEntries", sorted);
                        Register(target, "VisibleComplexFormEntries", GuidsOf(sorted));
                    }
                }
            }
            finally
            {
                Clear();
            }
        }

        private Dictionary<(Guid Source, string Field), IReadOnlyList<ICmObject>>? LoadOrderings()
        {
            var needAny = _targets.Values.Any(flags =>
                flags.HasFlag(PendingFlags.VisibleComplexFormBackRefs) ||
                flags.HasFlag(PendingFlags.ComplexFormsNotSubentries) ||
                flags.HasFlag(PendingFlags.VisibleComplexFormEntries));
            if (!needAny) return null;
            Dictionary<(Guid, string), IReadOnlyList<ICmObject>>? map = null;
            foreach (var vo in cache.ServiceLocator.GetInstance<IVirtualOrderingRepository>().AllInstances())
            {
                if (vo.SourceRA is null || !_targets.ContainsKey(vo.SourceRA) ||
                    vo.Field is not ("VisibleComplexFormBackRefs" or "VisibleComplexFormEntries"))
                    continue;
                map ??= new();
                map.TryAdd((vo.SourceRA.Guid, vo.Field), vo.ItemsRS.ToList());
            }
            return map;
        }
    }
}
