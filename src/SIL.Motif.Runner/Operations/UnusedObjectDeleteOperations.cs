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
/// Names the operations that delete one grammar or text object nothing refers to. Each targets the object itself and
/// fails at Apply while anything refers to it, naming each referrer, so LibLCM's reference cleanup never rewrites
/// another object behind the linguist's back.
/// </summary>
public static class UnusedObjectDeleteOperationKinds
{
    /// <summary>Deletes an unreferenced item of the Exception Features list.</summary>
    public const string DeleteExceptionFeature = "lists/cmPossibilityList/deletePossibilities";

    /// <summary>Deletes an unreferenced phonological environment.</summary>
    public const string DeleteEnvironment = "grammar/phPhonData/deleteEnvironments";

    /// <summary>Deletes an unreferenced natural class.</summary>
    public const string DeleteNaturalClass = "grammar/phPhonData/deleteNaturalClasses";

    /// <summary>Deletes an unreferenced inflection class that has no subclass.</summary>
    public const string DeleteInflectionClass = "grammar/partOfSpeech/deleteInflectionClasses";

    /// <summary>Deletes one Note of a Text Segment.</summary>
    public const string DeleteTextSegmentNote = "texts/segment/deleteNotes";

    /// <summary>Deletes an unreferenced closed morphosyntactic inflection feature and its symbolic values.</summary>
    public const string DeleteInflectionFeature = "grammar/fsFeatureSystem/deleteFeatures";

    /// <summary>Deletes one unreferenced symbolic value of a closed morphosyntactic inflection feature.</summary>
    public const string DeleteInflectionFeatureValue = "grammar/fsClosedFeature/deleteValues";

    /// <summary>Deletes an unreferenced closed phonological feature and its symbolic values.</summary>
    public const string DeletePhonologicalFeature = "grammar/phFeatureSystem/deleteFeatures";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        foreach (var kind in new[]
        {
            DeleteExceptionFeature, DeleteEnvironment, DeleteNaturalClass, DeleteInflectionClass, DeleteTextSegmentNote,
            DeleteInflectionFeature, DeleteInflectionFeatureValue, DeletePhonologicalFeature,
        })
        {
            OperationKindRegistry.Register(kind);
            OperationHandlerRegistry.Register(kind, new UnusedObjectDeleteHandler(kind));
            OperationSlotRegistry.RegisterEntityDeletion(kind);
        }
    }
#pragma warning restore CA2255
}

/// <summary>Resolves, checks, deletes and re-reads one unreferenced object, for any of these kinds.</summary>
internal sealed class UnusedObjectDeleteHandler(string kind) : IOperationHandler
{
    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.After is not { } after)
            throw new InvalidOperationException($"Operation '{operation.OperationId.Value}' of kind '{kind}' requires 'after'.");
        FsFeatStrucFeatureSpecsPayload.Parse(after, kind);
        var (id, target) = Resolve(cache, operation);
        touchedTargets.Add(id);
        var before = ReferenceFieldAlternatives.ToAlternatives(id);
        if (target is INote note && note.Owner is ISegment segment)
            segment.NotesOS.Remove(note);
        else
        {
            if (target is ICmPossibility feature) RemoveWrappers(cache, feature, touchedTargets);
            target.Delete();
        }
        return new ExpectedEffect(id, Field(target), before, ReferenceFieldAlternatives.ToAlternatives(null));
    }

    // What FieldWorks does when an exception feature is deleted: its Phonological Rule Features wrapper goes too.
    private static void RemoveWrappers(LcmCache cache, ICmPossibility feature, List<CanonicalId> touchedTargets)
    {
        var list = cache.LangProject.PhonologicalDataOA.PhonRuleFeatsOA;
        foreach (var wrapper in UnusedObjects.Wrappers(cache, feature).OrderBy(item => item.Guid))
        {
            touchedTargets.Add(CanonicalId.FromGuid(wrapper.Guid));
            list!.PossibilitiesOS.Remove(wrapper);
        }
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, target) = TargetOnly(cache, operation);
        var current = ReferenceFieldAlternatives.ToAlternatives(id);
        return new ExpectedEffect(id, Field(target), current, current);
    }

    private string Field(ICmObject target) => kind switch
    {
        UnusedObjectDeleteOperationKinds.DeleteInflectionClass when target.Owner is IMoInflClass => SnapshotFields.MoInflClassSubclasses,
        UnusedObjectDeleteOperationKinds.DeleteInflectionClass => SnapshotFields.PartOfSpeechInflectionClasses,
        UnusedObjectDeleteOperationKinds.DeleteExceptionFeature => SnapshotFields.CmPossibilityListPossibilities,
        UnusedObjectDeleteOperationKinds.DeleteEnvironment => SnapshotFields.PhPhonDataEnvironments,
        UnusedObjectDeleteOperationKinds.DeleteNaturalClass => SnapshotFields.PhPhonDataNaturalClasses,
        UnusedObjectDeleteOperationKinds.DeleteInflectionFeature => SnapshotFields.FsFeatureSystemFeatures,
        UnusedObjectDeleteOperationKinds.DeleteInflectionFeatureValue => SnapshotFields.FsClosedFeatureValues,
        UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature => SnapshotFields.FsFeatureSystemFeatures,
        _ => SnapshotFields.TextSegmentNotes,
    };

    private (CanonicalId Id, ICmObject Target) TargetOnly(LcmCache cache, OperationEnvelope operation) => kind switch
    {
        UnusedObjectDeleteOperationKinds.DeleteExceptionFeature => Cast(TargetResolution.Resolve<ICmPossibility>(cache, operation, kind)),
        UnusedObjectDeleteOperationKinds.DeleteEnvironment => Cast(TargetResolution.Resolve<IPhEnvironment>(cache, operation, kind)),
        UnusedObjectDeleteOperationKinds.DeleteNaturalClass => Cast(TargetResolution.Resolve<IPhNaturalClass>(cache, operation, kind)),
        UnusedObjectDeleteOperationKinds.DeleteInflectionClass => Cast(TargetResolution.Resolve<IMoInflClass>(cache, operation, kind)),
        UnusedObjectDeleteOperationKinds.DeleteInflectionFeature => Cast(TargetResolution.Resolve<IFsClosedFeature>(cache, operation, kind)),
        UnusedObjectDeleteOperationKinds.DeleteInflectionFeatureValue => Cast(TargetResolution.Resolve<IFsSymFeatVal>(cache, operation, kind)),
        UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature => Cast(TargetResolution.Resolve<IFsClosedFeature>(cache, operation, kind)),
        _ => Cast(TargetResolution.Resolve<INote>(cache, operation, kind)),
    };

    private static (CanonicalId, ICmObject) Cast<T>((CanonicalId Id, T Object) resolved) where T : ICmObject =>
        (resolved.Id, resolved.Object);

    private (CanonicalId Id, ICmObject Target) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var (id, target) = TargetOnly(cache, operation);
        switch (target)
        {
            case ICmPossibility feature: UnusedObjects.RequireUnusedExceptionFeature(cache, feature, id, kind); break;
            case IPhEnvironment environment: UnusedObjects.RequireUnusedEnvironment(environment, id, kind); break;
            case IPhNaturalClass naturalClass: UnusedObjects.RequireUnusedNaturalClass(cache, naturalClass, id, kind); break;
            case IMoInflClass inflectionClass: UnusedObjects.RequireUnusedInflectionClass(inflectionClass, id, kind); break;
            case IFsClosedFeature closedFeature when kind == UnusedObjectDeleteOperationKinds.DeletePhonologicalFeature:
                UnusedObjects.RequireUnusedPhonologicalFeature(cache, closedFeature, id, kind);
                break;
            case IFsClosedFeature inflectionFeature: UnusedObjects.RequireUnusedInflectionFeature(cache, inflectionFeature, id, kind); break;
            case IFsSymFeatVal featureValue: UnusedObjects.RequireUnusedInflectionFeatureValue(cache, featureValue, id, kind); break;
            case INote note: UnusedObjects.RequireSegmentNote(note, id, kind); break;
        }
        return (id, target);
    }
}
