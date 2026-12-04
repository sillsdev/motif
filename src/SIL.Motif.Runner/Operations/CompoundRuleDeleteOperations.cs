using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the deletion of one compound rule with the member and result analyses it owns. FieldWorks lets a linguist delete
/// a compound rule from Grammar, Compound Rules; LibLCM then clears every reference to the rule or its analyses, so the
/// operation does not stop on a reference. The Dry Run names each referrer in a warning
/// (<see cref="CompoundRuleDeleteWarnings"/>).
/// </summary>
public static class CompoundRuleDeleteOperationKinds
{
    /// <summary>Deletes one endocentric or exocentric compound rule.</summary>
    public const string Delete = "grammar/moMorphData/deleteCompoundRules";

#pragma warning disable CA2255 // Load-time registration makes the kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Delete);
        OperationHandlerRegistry.Register(Delete, CompoundRuleDeleteHandler.Instance);
        OperationSlotRegistry.RegisterEntityDeletion(Delete);
    }
#pragma warning restore CA2255
}

internal sealed class CompoundRuleDeleteHandler : IOperationHandler
{
    internal static readonly CompoundRuleDeleteHandler Instance = new();
    private const string Kind = CompoundRuleDeleteOperationKinds.Delete;
    private CompoundRuleDeleteHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (id, rule) = Resolve(cache, operation);
        touchedTargets.Add(id);
        var before = ReferenceFieldAlternatives.ToAlternatives(id);
        rule.Delete();
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataCompoundRules, before, ReferenceFieldAlternatives.ToAlternatives(null));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, _) = Resolve(cache, operation);
        var current = ReferenceFieldAlternatives.ToAlternatives(id);
        return new ExpectedEffect(id, SnapshotFields.MoMorphDataCompoundRules, current, current);
    }

    private static (CanonicalId Id, IMoCompoundRule Rule) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var (id, rule) = TargetResolution.Resolve<IMoCompoundRule>(cache, operation, Kind);
        if (rule.Owner is not IMoMorphData)
            throw new InvalidOperationException($"'{Kind}': '{id.Value}' is not a compound rule of the morphology data.");
        return (id, rule);
    }
}
