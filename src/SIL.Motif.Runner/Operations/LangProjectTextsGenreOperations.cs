using System.Runtime.CompilerServices;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the operation kind that puts a Text Motif wrote back into the Genre "Motif".</summary>
/// <remarks>Targets the Text; the closed <c>after</c> payload is <c>{}</c>. Any other Text is refused.</remarks>
public static class LangProjectTextsGenreOperationKinds
{
    public const string Restore = "texts/text/restoreMotifGenre";

    /// <summary>The field the operation's slot and effect name.</summary>
    public const string Field = "texts/text/genres";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Restore);
        OperationHandlerRegistry.Register(Restore, RestoreMotifGenreHandler.Instance);
        OperationSlotRegistry.RegisterMany(Restore, operation =>
        [
            new OperationSlot(OperationSlotRegistry.Target(operation), Field,
                OperationSlotRegistry.MemberKey(CanonicalId.FromGuid(MotifGenre.Id))),
        ]);
    }
#pragma warning restore CA2255
}

/// <summary>Only a Text Motif wrote may be put into the Genre this way.</summary>
internal sealed class TextNotMotifsException(CanonicalId text)
    : ProposalRefusalException(RefusalCodes.TextNotWrittenByMotif, FailureReason.Refused,
        $"Motif did not write Text {text.Value}, or it was retitled; nothing was applied.",
        new Dictionary<string, string> { ["text"] = text.Value });

internal sealed class RestoreMotifGenreHandler : IOperationHandler
{
    internal static readonly RestoreMotifGenreHandler Instance = new();
    private const string Kind = LangProjectTextsGenreOperationKinds.Restore;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Placement is not null || operation.EntityId is not null || operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}' takes no placement, entityId or storage GUID.");
        LangProjectTextsCreatePayload.Object(Kind, OperationSlotRegistry.After(operation));
        var (id, text) = TargetResolution.Resolve<IText>(cache, operation, Kind);
        if (!MotifGenre.Holds(text) && !MotifGenre.Lost(text)) throw new TextNotMotifsException(id);
        var before = State(text);
        if (!MotifGenre.Holds(text)) text.GenresRC.Add(MotifGenre.Ensure(cache, Kind));
        touchedTargets.Add(id);
        return new ExpectedEffect(id, LangProjectTextsGenreOperationKinds.Field, before, State(text));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, text) = TargetResolution.Resolve<IText>(cache, operation, Kind);
        var current = State(text);
        return new ExpectedEffect(id, LangProjectTextsGenreOperationKinds.Field, current, current);
    }

    private static SortedDictionary<string, string> State(IText text) => new(StringComparer.Ordinal)
    {
        ["motifGenre"] = MotifGenre.Holds(text) ? "held" : "missing",
    };
}
