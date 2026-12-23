using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Binds every object a Proposal deletes, with what it owns and what refers to it, into the footprint, so a change
/// made after the Dry Run is drift. A handler's own footprint need not repeat this.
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
        foreach (var operation in proposal.Operations)
        {
            foreach (var id in Deletes(cache, operation))
                if (!minted.Contains(id) && repository.TryGetObject(id.ToGuid(), out var item))
                    deleted[item.Guid] = item;
        }
        if (deleted.Count == 0) return [];

        var roots = deleted.Values.ToArray();
        var references = OwnedGraphGuard.References(cache, roots);
        return roots.Select((root, at) =>
        {
            var value = new Dictionary<string, string>
            {
                ["digest"] = OwnedGraphGuard.SavedDigest(cache, root),
                ["references"] = OwnedGraphGuard.Digest(references[at]),
            };
            return new ExpectedEffect(CanonicalId.FromGuid(root.Guid), Field, value, value);
        }).ToArray();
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

    // A target that is missing or of another class is left to the handler to refuse.
    private static IEnumerable<CanonicalId> BeyondSlots(LcmCache cache, OperationEnvelope operation)
    {
        ICmObject? target = null;
        if (operation.Target is { } id) cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out target);
        return operation.Kind switch
        {
            LexEntryLexemeFormOperationKinds.DeleteLexemeForm => Ids((target as ILexEntry)?.LexemeFormOA),
            MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures => Ids((target as IMoStemMsa)?.MsFeaturesOA),
            AlternateFormRetirementOperationKinds.DeleteAlternateForm =>
                AlternateFormDeletePayload.Parse(OperationSlotRegistry.After(operation)).Forms,
            UnusedObjectDeleteOperationKinds.DeleteExceptionFeature when target is ICmPossibility feature =>
                Ids(UnusedObjects.Wrappers(cache, feature).ToArray<ICmObject>()),
            AffixProcessMemberDeleteOperationKinds.DeleteContext when target is IPhSequenceContext sequence =>
                Ids(sequence.MembersRS.ToArray<ICmObject>()),
            _ => [],
        };

        static IEnumerable<CanonicalId> Ids(params ICmObject?[] items) =>
            items.OfType<ICmObject>().Select(item => CanonicalId.FromGuid(item.Guid));
    }
}
