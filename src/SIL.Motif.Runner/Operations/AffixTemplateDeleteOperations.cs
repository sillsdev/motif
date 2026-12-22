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

/// <summary>Names the operation that takes one affix template out of its part of speech.</summary>
public static class AffixTemplateDeleteOperationKinds
{
    /// <summary>The footprint field holding the digest of the whole template.</summary>
    public const string GraphField = "grammar/moInflAffixTemplate/ownedGraph";

    /// <summary>Deletes one affix template; the slots it listed stay.</summary>
    public const string DeleteAffixTemplates = "grammar/partOfSpeech/deleteAffixTemplates";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(DeleteAffixTemplates);
        OperationHandlerRegistry.Register(DeleteAffixTemplates, new AffixTemplateDeleteHandler(),
            new FieldWriteCapability("PartOfSpeech", "AffixTemplates", RecordWriteVerb.RemoveObject)
            { Payload = FieldWritePayload.Generic, ChildClasses = ["MoInflAffixTemplate"] });
        OperationSlotRegistry.RegisterSupersedingDeletion(DeleteAffixTemplates);
    }
#pragma warning restore CA2255
}

/// <summary>Lists what still refers to an affix template, for the composer and the handler, so neither cascades.</summary>
public static class AffixTemplateUse
{
    /// <summary>Throws a message naming what refers to the template; its owner does not count.</summary>
    public static void RequireUnused(IMoInflAffixTemplate template, CanonicalId id, string kind)
    {
        var users = template.ReferringObjects.Where(user => !ReferenceEquals(user, template)).ToArray();
        if (users.Length == 0) return;
        throw new InvalidOperationException(
            $"'{kind}': template '{id.Value}' is still referred to by {users.Length} object{(users.Length == 1 ? string.Empty : "s")} " +
            $"(first: a {users[0].ClassName}, {users[0].Guid:D}), such as a stored word analysis; " +
            "it is left unchanged.");
    }
}

/// <summary>Resolves, checks, deletes and re-reads one affix template.</summary>
internal sealed class AffixTemplateDeleteHandler : ICompoundOperationHandler
{
    private const string Kind = AffixTemplateDeleteOperationKinds.DeleteAffixTemplates;

    public IReadOnlyList<ExpectedEffect> ApplyAndCaptureEffects(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets) =>
        [ApplyAndCaptureEffect(cache, operation, touchedTargets)];

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        RequireEmptyPayload(operation);
        var (id, template) = Resolve(cache, operation);
        touchedTargets.Add(id);
        AffixTemplateUse.RequireUnused(template, id, Kind);
        var before = ReferenceFieldAlternatives.ToAlternatives(id);
        template.Delete();
        return new ExpectedEffect(id, SnapshotFields.PartOfSpeechAffixTemplates, before,
            ReferenceFieldAlternatives.ToAlternatives(null));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation) =>
        ReadCurrentFootprintEffects(cache, operation)[0];

    // The graph digest binds every field of the template, so a change after the Dry Run is drift.
    public IReadOnlyList<ExpectedEffect> ReadCurrentFootprintEffects(LcmCache cache, OperationEnvelope operation)
    {
        var (id, template) = Resolve(cache, operation);
        var current = ReferenceFieldAlternatives.ToAlternatives(id);
        var graph = new Dictionary<string, string>
        {
            ["digest"] = OwnedGraphGuard.Digest(cache, template),
            ["references"] = OwnedGraphGuard.ReferenceDigest(cache, template),
        };
        return [new(id, SnapshotFields.PartOfSpeechAffixTemplates, current, current),
            new(id, AffixTemplateDeleteOperationKinds.GraphField, graph, graph)];
    }

    private static (CanonicalId Id, IMoInflAffixTemplate Template) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var (id, template) = TargetResolution.Resolve<IMoInflAffixTemplate>(cache, operation, Kind);
        if (template.Owner is not IPartOfSpeech)
            throw new InvalidOperationException($"'{Kind}': '{id.Value}' is not a template of a part of speech.");
        return (id, template);
    }

    private static void RequireEmptyPayload(OperationEnvelope operation)
    {
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        FsFeatStrucFeatureSpecsPayload.Parse(after, Kind);
    }
}
