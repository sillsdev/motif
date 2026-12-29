using System;
using System.Collections.Generic;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Runner.Apply;

/// <summary>Finds a Proposal's operations by the object they create or target.</summary>
internal interface IOperationLookup
{
    /// <summary>The first operation, in Proposal order, that creates <paramref name="id"/>.</summary>
    OperationEnvelope? Creating(Guid id);

    /// <summary>The operations that target <paramref name="id"/>, in Proposal order.</summary>
    IReadOnlyList<OperationEnvelope> Targeting(Guid id);
}

/// <summary>Indexes the operations in one pass, made on the first lookup.</summary>
internal sealed class OperationIndex(IReadOnlyList<OperationEnvelope> operations) : IOperationLookup
{
    private Dictionary<Guid, OperationEnvelope>? _creating;
    private Dictionary<Guid, List<OperationEnvelope>>? _targeting;

    public OperationEnvelope? Creating(Guid id)
    {
        Build();
        return _creating!.GetValueOrDefault(id);
    }

    public IReadOnlyList<OperationEnvelope> Targeting(Guid id)
    {
        Build();
        return _targeting!.TryGetValue(id, out var found) ? found : [];
    }

    private void Build()
    {
        if (_creating is not null) return;
        _creating = [];
        _targeting = [];
        foreach (var operation in operations)
        {
            if (operation.EntityId is { } entity) _creating.TryAdd(entity.ToGuid(), operation);
            if (operation.Target is not { } target) continue;
            if (!_targeting.TryGetValue(target.ToGuid(), out var list)) _targeting[target.ToGuid()] = list = [];
            list.Add(operation);
        }
    }
}
