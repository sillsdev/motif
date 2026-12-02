using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>The operation kind that swaps one phoneme of an inserted-phonemes step for another, keeping its place in the step.</summary>
public static class MoInsertPhonesReplaceOperationKinds
{
    /// <summary>Replaces the <c>member</c> of <c>MoInsertPhones.Content</c> with <c>with</c> at the same position.</summary>
    public const string ReplaceRefContent = "grammar/moInsertPhones/replaceRefContent";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(ReplaceRefContent);
        OperationHandlerRegistry.Register(ReplaceRefContent, MoInsertPhonesReplaceHandler.Instance);
        OperationSlotRegistry.RegisterMany(ReplaceRefContent, operation =>
        {
            var step = OperationSlotRegistry.Target(operation);
            var (member, with) = MoInsertPhonesReplacePayload.Parse(OperationSlotRegistry.After(operation));
            return
            [
                new(step, SnapshotFields.MoInsertPhonesContent, OperationSlotRegistry.MemberKey(member)),
                new(step, SnapshotFields.MoInsertPhonesContent, OperationSlotRegistry.MemberKey(with)),
            ];
        });
    }
#pragma warning restore CA2255
}

/// <summary>The closed payload of a replacement: the phoneme or boundary marker the step holds and the one that takes its place.</summary>
public static class MoInsertPhonesReplacePayload
{
    private static readonly string[] AllowedProperties = ["member", "with"];

    /// <summary>Parses the closed payload, refusing any other property.</summary>
    public static (CanonicalId Member, CanonicalId With) Parse(JsonElement after)
    {
        const string kind = MoInsertPhonesReplaceOperationKinds.ReplaceRefContent;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, AllowedProperties, kind);
        var member = ClosedPayloadParsing.GetRequiredCanonicalId(after, "member", kind);
        var with = ClosedPayloadParsing.GetRequiredCanonicalId(after, "with", kind);
        if (member.Value == with.Value)
            throw new ContractParseException(
                $"'{kind}' names '{member.Value}' as both 'member' and 'with', so it would replace nothing; drop the operation.");
        return (member, with);
    }
}

/// <summary>
/// Replaces one entry of an inserted-phonemes step in place, as LibLCM's reference sequence does
/// (<c>ContentRS.Replace(index, 1, ...)</c>): the entries around it keep their positions, and the step holds each phoneme once, as
/// <c>addRefContent</c> keeps it. A step that no longer holds <c>member</c>, or already holds <c>with</c>, is refused so a stale
/// Draft is recomputed.
/// </summary>
internal sealed class MoInsertPhonesReplaceHandler : IOperationHandler
{
    internal static readonly MoInsertPhonesReplaceHandler Instance = new();
    private const string Kind = MoInsertPhonesReplaceOperationKinds.ReplaceRefContent;

    private MoInsertPhonesReplaceHandler()
    {
    }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (id, step) = TargetResolution.Resolve<IMoInsertPhones>(cache, operation, Kind);
        var (memberId, withId) = MoInsertPhonesReplacePayload.Parse(operation.After ??
            throw new InvalidOperationException($"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var member = ReferenceFieldLowering.Resolve<IPhTerminalUnit>(cache, memberId, Kind);
        var with = ReferenceFieldLowering.Resolve<IPhTerminalUnit>(cache, withId, Kind);
        var index = step.ContentRS.IndexOf(member);
        if (index < 0)
            throw new InvalidOperationException($"'{Kind}' names '{memberId.Value}', which the step no longer holds; recompute the Draft.");
        if (step.ContentRS.Contains(with))
            throw new InvalidOperationException($"'{Kind}' would hold '{withId.Value}' twice in one step, which a step cannot.");
        touchedTargets.Add(id);
        var before = ReferenceSequenceFieldSnapshotting.ReadAlternatives(step.ContentRS);
        step.ContentRS.Replace(index, 1, [with]);
        return new ExpectedEffect(id, SnapshotFields.MoInsertPhonesContent, before,
            ReferenceSequenceFieldSnapshotting.ReadAlternatives(step.ContentRS));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, step) = TargetResolution.Resolve<IMoInsertPhones>(cache, operation, Kind);
        var current = ReferenceSequenceFieldSnapshotting.ReadAlternatives(step.ContentRS);
        return new ExpectedEffect(id, SnapshotFields.MoInsertPhonesContent, current, current);
    }
}
