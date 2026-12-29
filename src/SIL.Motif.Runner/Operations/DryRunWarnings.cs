using System;
using System.Collections.Generic;
using SIL.LCModel;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// The one producer of every advisory Dry Run warning. A new warning kind is added here and in
/// <see cref="Producers"/>, so no caller keeps its own list that can fall behind.
/// </summary>
internal static class DryRunWarnings
{
    /// <summary>Every type that adds <see cref="ExpectedEffect.WarningField"/> effects, in the order <see cref="Append"/> runs them.</summary>
    internal static readonly IReadOnlyList<Type> Producers =
    [
        typeof(RemovedSegmentEffects),
        typeof(ParagraphAnnotations),
        typeof(AffixProcessSemanticValidator),
        typeof(DerivationalFeedWarnings),
        typeof(InflectionClassStrandWarnings),
        typeof(ReparentReachWarnings),
        typeof(PartOfSpeechMoveWarnings),
        typeof(SenselessVariantWarnings),
        typeof(NonFinalTemplateWarnings),
        typeof(AlphaRuleExpansionWarnings),
        typeof(AllomorphBlockWarnings),
        typeof(SameEnvironmentSiblingWarnings),
        typeof(EnvironmentLetterNotes),
        typeof(MergeDisjunctiveWarnings),
        typeof(KeptApartWarnings),
        typeof(MsaCategoryChangeWarnings),
        typeof(CompoundRuleDeleteWarnings),
        typeof(StemInflectionClassFeatureWarnings),
        typeof(MaxRootsCostWarnings),
        typeof(TextDeleteWarnings),
    ];

    /// <summary>Reads what the merge-disjunctive warning needs before any operation runs.</summary>
    internal static Dictionary<Guid, (Guid Entry, string Name)> OwnersBefore(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        MergeDisjunctiveWarnings.OwnersBefore(cache, operations);

    /// <summary>Reads the owner chain and subtree of each moved inflection class before any operation runs.</summary>
    internal static Dictionary<Guid, (List<Guid> Chain, List<Guid> Subtree)> ReachBefore(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        ReparentReachWarnings.Before(cache, operations);

    /// <summary>Reads the part of speech and held items of each analysis a Draft retargets, before any operation runs.</summary>
    internal static Dictionary<(Guid Msa, string Side), MsaCategoryChangeWarnings.Before> CategoryBefore(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        MsaCategoryChangeWarnings.Read(cache, operations);

    /// <summary>Reads the name, members and referrers of each compound rule a Draft deletes, before any operation runs.</summary>
    internal static Dictionary<Guid, CompoundRuleDeleteWarnings.Before> CompoundRulesBefore(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        CompoundRuleDeleteWarnings.Read(cache, operations);

    /// <summary>Appends every warning kind for the touched objects, after the operations have run.</summary>
    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, BaselineParseUse? baselineParse,
        Dictionary<Guid, (Guid Entry, string Name)> formOwnersBefore, Dictionary<Guid, (List<Guid> Chain, List<Guid> Subtree)> reachBefore,
        Dictionary<(Guid Msa, string Side), MsaCategoryChangeWarnings.Before> categoryBefore,
        Dictionary<Guid, CompoundRuleDeleteWarnings.Before> compoundRulesBefore,
        RemovedSegmentEffects.Snapshot segmentsBefore,
        List<ExpectedEffect> effects)
    {
        RemovedSegmentEffects.Append(segmentsBefore, cache, effects);
        ParagraphAnnotations.Warn(effects);
        AffixProcessSemanticValidator.AppendUnparsedShapeWarnings(cache, operations, effects);
        DerivationalFeedWarnings.Append(cache, operations, effects);
        InflectionClassStrandWarnings.Append(cache, operations, effects);
        ReparentReachWarnings.Append(cache, operations, reachBefore, effects);
        PartOfSpeechMoveWarnings.Append(cache, operations, effects);
        SenselessVariantWarnings.Append(cache, operations, effects);
        NonFinalTemplateWarnings.Append(cache, operations, effects);
        AlphaRuleExpansionWarnings.Append(cache, operations, effects);
        AllomorphBlockWarnings.Append(cache, operations, effects);
        SameEnvironmentSiblingWarnings.Append(cache, operations, effects);
        EnvironmentLetterNotes.Append(cache, operations, effects);
        MergeDisjunctiveWarnings.Append(cache, operations, baselineParse, formOwnersBefore, effects);
        KeptApartWarnings.Append(effects);
        MsaCategoryChangeWarnings.Append(cache, operations, categoryBefore, effects);
        CompoundRuleDeleteWarnings.Append(operations, compoundRulesBefore, effects);
        StemInflectionClassFeatureWarnings.Append(cache, operations, effects);
        MaxRootsCostWarnings.Append(operations, effects);
        TextDeleteWarnings.Append(effects);
    }
}
