using System.Runtime.CompilerServices;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>Registers the operation kind that records one Answer, which changes nothing in the FieldWorks project.</summary>
/// <remarks>
/// The FieldWorks writes of an Answer are separate operations that carry the same <c>answer</c> extension.
/// This record is what Apply reads to keep the Answers of words the project does not hold in Motif's store.
/// </remarks>
public static class AnswerOperationKinds
{
    public const string Record = AnswerOperations.RecordKind;

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Record);
        OperationHandlerRegistry.Register(Record, new RecordAnswerHandler());
        OperationSlotRegistry.Register(Record, operation => new OperationSlot(
            OperationSlotRegistry.Target(operation), SnapshotFields.AnswerRecorded,
            AnswerRecord.Parse(operation.After!.Value).Slot));
    }
#pragma warning restore CA2255
}

internal sealed class RecordAnswerHandler : IOperationHandler
{
    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets) =>
        Read(operation);

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation) => Read(operation);

    private static ExpectedEffect Read(OperationEnvelope operation)
    {
        var record = AnswerRecord.Parse(operation.After ?? throw new ContractParseException(
            $"'{AnswerOperationKinds.Record}' operation requires 'after'."));
        var state = new Dictionary<string, string> { ["word"] = record.Word, ["decision"] = record.Decision, ["by"] = record.By };
        return new ExpectedEffect(operation.OperationId, SnapshotFields.AnswerRecorded, state, state);
    }
}
