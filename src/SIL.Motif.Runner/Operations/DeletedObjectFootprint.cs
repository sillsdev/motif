using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Binds every object a Proposal deletes, with what it owns, the contexts and constraints that may go with it and
/// what refers to it, into the footprint, so a change made after the Dry Run is drift. A handler's own footprint need
/// not repeat this. For a merge, ordinary incoming references move to the survivor and are left unbound, while links
/// from inside the survivor or from a lexical relation sharing it are bound.
/// </summary>
/// <remarks>
/// A deleted object is one an operation's slots name without a field (<see cref="OperationSlot"/>). A kind that
/// deletes an object its slots do not name that way lists it in <see cref="BeyondSlots"/>.
/// </remarks>
public static class DeletedObjectFootprint
{
    /// <summary>The footprint field holding the digests of one object about to be deleted.</summary>
    public const string Field = "motif/deletedObject/ownedGraph";

    /// <summary>The current state of each existing object <paramref name="proposal"/> deletes and does not itself create.</summary>
    public static IReadOnlyList<ExpectedEffect> Read(LcmCache cache, Proposal proposal)
    {
        var minted = FootprintPlan.TargetsMintedWithinProposal(proposal);
        var repository = cache.ServiceLocator.ObjectRepository;
        var deleted = new SortedDictionary<Guid, ICmObject>();
        var losesReferences = new HashSet<Guid>();
        var mergeSurvivors = new Dictionary<Guid, HashSet<int>>();
        foreach (var operation in proposal.Operations)
        {
            var merges = operation.Kind is LexEntryMergeOperationKinds.Merge or LexSenseMergeOperationKinds.Merge;
            var survivorHvos = merges && (operation.Target is not { } targetId || !minted.Contains(targetId))
                ? MergeSurvivorHvos(cache, operation, minted)
                : null;
            foreach (var id in Deletes(cache, operation))
                if (!minted.Contains(id) && repository.TryGetObject(id.ToGuid(), out var item))
                {
                    deleted[item.Guid] = item;
                    if (!merges)
                    {
                        losesReferences.Add(item.Guid);
                        mergeSurvivors.Remove(item.Guid);
                    }
                    else if (survivorHvos is not null && !losesReferences.Contains(item.Guid))
                    {
                        if (!mergeSurvivors.TryGetValue(item.Guid, out var members))
                            mergeSurvivors[item.Guid] = members = [];
                        members.UnionWith(survivorHvos);
                    }
                }
            foreach (var id in BoundGraphs(cache, operation))
                if (!minted.Contains(id) && repository.TryGetObject(id.ToGuid(), out var item))
                    deleted[item.Guid] = item;
        }
        if (deleted.Count == 0) return [];

        var roots = deleted.Values.ToArray();
        var referenced = roots.Where(root => losesReferences.Contains(root.Guid) || mergeSurvivors.ContainsKey(root.Guid)).ToArray();
        var references = referenced.Length == 0
            ? new Dictionary<Guid, string>()
            : referenced.Zip(OwnedGraphGuard.References(cache, referenced, mergeSurvivors))
                .ToDictionary(pair => pair.First.Guid, pair => OwnedGraphGuard.Digest(pair.Second));
        return roots.Select(root =>
        {
            var graph = PhonologicalRuleOutcomeGraph.WithPooled(OwnedGraphGuard.Members(root));
            var value = new Dictionary<string, string> { ["digest"] = OwnedGraphGuard.SavedDigest(cache, graph) };
            if (references.TryGetValue(root.Guid, out var incoming)) value["references"] = incoming;
            return new ExpectedEffect(CanonicalId.FromGuid(root.Guid), Field, value, value);
        }).ToArray();
    }

    /// <summary>The existing objects whose owned graphs <paramref name="proposal"/> deletes or rewrites.</summary>
    public static IReadOnlyList<ICmObject> Roots(LcmCache cache, Proposal proposal)
    {
        var minted = FootprintPlan.TargetsMintedWithinProposal(proposal);
        var repository = cache.ServiceLocator.ObjectRepository;
        var roots = new SortedDictionary<Guid, ICmObject>();
        foreach (var operation in proposal.Operations)
        foreach (var id in Deletes(cache, operation).Concat(BoundGraphs(cache, operation)))
            if (!minted.Contains(id) && repository.TryGetObject(id.ToGuid(), out var item))
                roots[item.Guid] = item;
        return roots.Values.ToArray();
    }

    /// <summary>The ids <paramref name="proposal"/>'s operations delete by name, whether or not they exist.</summary>
    public static HashSet<Guid> Named(LcmCache cache, Proposal proposal) =>
        proposal.Operations.SelectMany(operation => Deletes(cache, operation)).Select(id => id.ToGuid()).ToHashSet();

    private static int[]? MergeSurvivorHvos(LcmCache cache, OperationEnvelope operation, IReadOnlySet<CanonicalId> minted)
    {
        try
        {
            var isEntry = operation.Kind == LexEntryMergeOperationKinds.Merge;
            var into = isEntry
                ? LexEntryMergePayload.Parse(OperationSlotRegistry.After(operation)).Into
                : LexSenseMergePayload.Parse(OperationSlotRegistry.After(operation)).Into;
            if (minted.Contains(into) || !cache.ServiceLocator.ObjectRepository.TryGetObject(into.ToGuid(), out var survivor))
                return null;
            if (isEntry ? survivor is not ILexEntry : survivor is not ILexSense) return null;
            return OwnedGraphGuard.Members(survivor).Select(item => item.Hvo).ToArray();
        }
        catch (ContractParseException)
        {
            return null;
        }
    }

    // A payload that does not parse deletes nothing.
    private static IEnumerable<CanonicalId> Deletes(LcmCache cache, OperationEnvelope operation)
    {
        try
        {
            var named = OperationSlotRegistry.Resolve(operation).Where(slot => slot.Field is null).Select(slot => slot.Target);
            return [.. named, .. BeyondSlots(cache, operation)];
        }
        catch (ContractParseException)
        {
            return [];
        }
    }

    // Objects whose owned graph is bound without scanning incoming references.
    private static IEnumerable<CanonicalId> BoundGraphs(LcmCache cache, OperationEnvelope operation)
    {
        try
        {
            ICmObject? target = null;
            if (operation.Target is { } id) cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out target);
            return operation.Kind switch
            {
                StTxtParaContentsOperationKinds.Set or StTxtParaContentsOperationKinds.Clear => Ids(target as IStTxtPara),
                TextParagraphsOperationKinds.Set => TextParagraphsPayload.Parse(OperationSlotRegistry.After(operation))
                    .Changed.Select(change => change.Key).OfType<string>().Select(CanonicalId.Parse),
                LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis or
                    LexSenseMorphoSyntaxAnalysisOperationKinds.ClearMorphoSyntaxAnalysis or
                    LexSenseMergeOperationKinds.Merge => Ids((target as ILexSense)?.MorphoSyntaxAnalysisRA),
                MsaReferenceRetargetOperationKinds.SetBundleMsa => Ids((target as IWfiMorphBundle)?.MsaRA),
                MsaReferenceRetargetOperationKinds.RetargetProhibitionMorphemes =>
                    WithComponents(cache, [MsaReferenceRetargetPayload.Parse(OperationSlotRegistry.After(operation), operation.Kind).From]),
                MoMorphAdhocProhibFirstMorphemeOperationKinds.SetFirstMorpheme or
                    MoMorphAdhocProhibFirstMorphemeOperationKinds.ClearFirstMorpheme =>
                    WithComponents(cache, Ids((target as IMoMorphAdhocProhib)?.FirstMorphemeRA)),
                MoMorphAdhocProhibRestOfMorphsOperationKinds.RemoveRefRestOfMorphs =>
                    WithComponents(cache, [MoMorphAdhocProhibRestOfMorphsMemberPayload.Parse(OperationSlotRegistry.After(operation), operation.Kind)]),
                _ => [],
            };
        }
        catch (ContractParseException)
        {
            return [];
        }
    }

    // Native prohibition cleanup can cascade-delete analyses reached through ComponentsRS.
    private static IEnumerable<CanonicalId> WithComponents(LcmCache cache, IEnumerable<CanonicalId> seeds)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var seen = new HashSet<Guid>();
        var stack = new Stack<IMoMorphSynAnalysis>();
        foreach (var seed in seeds)
            if (repository.TryGetObject(seed.ToGuid(), out var item) && item is IMoMorphSynAnalysis msa)
                stack.Push(msa);
        while (stack.TryPop(out var current))
        {
            if (!seen.Add(current.Guid)) continue;
            yield return CanonicalId.FromGuid(current.Guid);
            foreach (var component in current.ComponentsRS) stack.Push(component);
        }
    }

    // A target that is missing or of another class is left to the handler to refuse.
    private static IEnumerable<CanonicalId> BeyondSlots(LcmCache cache, OperationEnvelope operation)
    {
        ICmObject? target = null;
        if (operation.Target is { } id) cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out target);
        return operation.Kind switch
        {
            LexEntryLexemeFormOperationKinds.DeleteLexemeForm or LexEntryLexemeFormOperationKinds.CreateLexemeForm =>
                Ids((target as ILexEntry)?.LexemeFormOA),
            MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures or MoStemMsaMsFeaturesOperationKinds.CreateMsFeatures =>
                Ids((target as IMoStemMsa)?.MsFeaturesOA),
            LexEntryInflTypeOperationKinds.DeleteInflFeats =>
                Ids((target as ILexEntryInflType)?.InflFeatsOA),
            TextParagraphsOperationKinds.Set =>
                TextParagraphsPayload.Parse(OperationSlotRegistry.After(operation)).Removed.Select(CanonicalId.Parse),
            AlternateFormRetirementOperationKinds.DeleteAlternateForm =>
                AlternateFormDeletePayload.Parse(OperationSlotRegistry.After(operation)).Forms,
            UnusedObjectDeleteOperationKinds.DeleteExceptionFeature when target is ICmPossibility feature =>
                Ids(UnusedObjects.Wrappers(cache, feature).ToArray<ICmObject>()),
            _ => [],
        };
    }

    private static IEnumerable<CanonicalId> Ids(params ICmObject?[] items) =>
        items.OfType<ICmObject>().Select(item => CanonicalId.FromGuid(item.Guid));
}
