using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// The fit check of a staged Source change: an add still fits while no Source holds the id, and an edit still fits
/// while its Source is in the list, or is created by an add in the same Proposal. It reads the saved project only.
/// </summary>
internal static class SourceChangeFit
{
    /// <summary>The domain the Source composers name in the fit evidence of their pending rows.</summary>
    internal const string Domain = "scripture-source";

    /// <summary>Pre-indexed Source list items and same-Proposal Source creates for one preflight check.</summary>
    internal sealed class SourceIndex
    {
        private readonly HashSet<Guid> _existingGuids = new();
        private readonly HashSet<string> _existingIds = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<CanonicalId>? _createdInProposal;

        private SourceIndex(LcmCache cache)
        {
            foreach (var list in ScriptureSourceLookup.FindLists(cache))
                foreach (var item in list.PossibilitiesOS)
                {
                    _existingGuids.Add(item.Guid);
                    _existingIds.Add(ScriptureSourceLookup.IdOf(item));
                }
        }

        public static SourceIndex Build(LcmCache cache) => new(cache);

        public bool HoldsId(string id) => _existingIds.Contains(id);

        public bool HoldsGuid(Guid guid) => _existingGuids.Contains(guid);

        public bool CreatedIn(Proposal proposal, CanonicalId target)
        {
            if (_createdInProposal is null)
            {
                _createdInProposal = new HashSet<CanonicalId>();
                foreach (var other in proposal.Operations)
                    if (other.Kind == ScriptureSourceOperationKinds.Create && other.EntityId is { } entityId)
                        _createdInProposal.Add(entityId);
            }
            return _createdInProposal.Contains(target);
        }
    }

    internal static string? Check(LcmCache cache, Proposal proposal, OperationEnvelope operation, GenericChangeFit fit) =>
        Check(cache, proposal, operation, fit, sourceIndex: null);

    internal static string? Check(LcmCache cache, Proposal proposal, OperationEnvelope operation, GenericChangeFit fit,
        Func<SourceIndex>? sourceIndex)
    {
        try
        {
            var index = sourceIndex?.Invoke();
            return operation.Kind == ScriptureSourceOperationKinds.Create
                ? CheckCreate(cache, operation, index)
                : CheckEdit(cache, proposal, operation, fit.Subject, index);
        }
        catch (InvalidOperationException exception)
        {
            return $"The Motif Sources list cannot be read: {exception.Message}";
        }
    }

    private static string? CheckCreate(LcmCache cache, OperationEnvelope operation, SourceIndex? index)
    {
        var id = operation.After is { ValueKind: JsonValueKind.Object } after &&
                 after.TryGetProperty("id", out var value) ? value.GetString() : null;
        if (string.IsNullOrEmpty(id)) return ChangeFitReasons.FingerprintIncomplete;
        var exists = index is not null ? index.HoldsId(id) : ScriptureSourceLookup.FindItem(cache, id) is not null;
        return !exists ? null
            : $"A Source with the id '{id}' is now in the project, so this one can no longer be added.";
    }

    private static string? CheckEdit(LcmCache cache, Proposal proposal, OperationEnvelope operation, string subject,
        SourceIndex? index)
    {
        if (operation.Target is not { } target) return ChangeFitReasons.FingerprintIncomplete;
        // The Proposal is scanned only for a Source the project lacks, so editing many existing ones stays linear.
        var present = index is not null
            ? index.HoldsGuid(target.ToGuid()) || index.CreatedIn(proposal, target)
            : ScriptureSourceLookup.HoldsItem(cache, target.ToGuid()) ||
              proposal.Operations.Any(other => other.Kind == ScriptureSourceOperationKinds.Create && other.EntityId == target);
        return present ? null : $"The Source '{subject}' is no longer in the project's Source list.";
    }
}
