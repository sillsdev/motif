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

/// <summary>Names the move operation kind for an entry's ordered senses sequence.</summary>
public static class LexEntrySensesMoveOperationKinds
{
    public const string MoveSenses = "lexical/lexEntry/moveSenses";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(MoveSenses);
        OperationHandlerRegistry.Register(MoveSenses, LexEntrySensesMoveHandler.Instance,
            new FieldWriteCapability("LexEntry", "Senses", RecordWriteVerb.MoveObject, FieldWritePlacement.Required)
            { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.RegisterMember(MoveSenses, SnapshotFields.LexEntrySenses);
    }
#pragma warning restore CA2255
}

/// <summary>Parses the member identity addressed by a sense move operation.</summary>
public static class LexEntrySensesMovePayload
{
    private static readonly string[] AllowedProperties = { "member" };

    /// <summary>Reads the closed <c>{ "member": "&lt;canonicalId&gt;" }</c> payload.</summary>
    public static CanonicalId Parse(JsonElement after)
    {
        ClosedPayloadParsing.RequireObject(after, LexEntrySensesMoveOperationKinds.MoveSenses);
        ClosedPayloadParsing.RejectUnknownProperties(after, AllowedProperties, LexEntrySensesMoveOperationKinds.MoveSenses);
        return ClosedPayloadParsing.GetRequiredCanonicalId(after, "member", LexEntrySensesMoveOperationKinds.MoveSenses);
    }
}

/// <summary>Moves an existing sense by identity inside its entry's ordered senses sequence.</summary>
public static class LexEntrySensesMoveLowering
{
    /// <summary>Moves the sense to the requested identity-relative placement without touching its id, text or children.</summary>
    public static void Apply(ILexEntry owner, CanonicalId memberId, Placement placement) =>
        ReferenceSequenceFieldLowering.ApplyMove(
            owner.SensesOS, memberId, placement, LexEntrySensesMoveOperationKinds.MoveSenses);
}

internal sealed class LexEntrySensesMoveHandler : IOperationHandler
{
    internal static readonly LexEntrySensesMoveHandler Instance = new();
    private LexEntrySensesMoveHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Target is not { })
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexEntrySensesMoveOperationKinds.MoveSenses}' requires 'target'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexEntrySensesMoveOperationKinds.MoveSenses}' requires 'after'.");
        if (operation.Placement is not { } placement)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexEntrySensesMoveOperationKinds.MoveSenses}' requires 'placement'.");

        var memberId = LexEntrySensesMovePayload.Parse(after);
        var (id, owner) = TargetResolution.Resolve<ILexEntry>(cache, operation, LexEntrySensesMoveOperationKinds.MoveSenses);
        touchedTargets.Add(id);
        var before = ReferenceSequenceFieldSnapshotting.ReadAlternatives(owner.SensesOS);
        LexEntrySensesMoveLowering.Apply(owner, memberId, placement);
        var afterValue = ReferenceSequenceFieldSnapshotting.ReadAlternatives(owner.SensesOS);
        return new ExpectedEffect(id, SnapshotFields.LexEntrySenses, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, owner) = TargetResolution.Resolve<ILexEntry>(cache, operation, LexEntrySensesMoveOperationKinds.MoveSenses);
        var current = ReferenceSequenceFieldSnapshotting.ReadAlternatives(owner.SensesOS);
        return new ExpectedEffect(id, SnapshotFields.LexEntrySenses, current, current);
    }
}
