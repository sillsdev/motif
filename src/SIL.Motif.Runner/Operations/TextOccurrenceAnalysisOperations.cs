using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the operation kind that sets <c>Segment.AnalysesRS[index]</c> in a project text.</summary>
public static class TextOccurrenceAnalysisOperationKinds
{
    /// <summary>Assigns an analysis, gloss, or bare wordform to one Segment occurrence slot.</summary>
    public const string Set = "texts/segment/setOccurrenceAnalysis";

#pragma warning disable CA2255 // Register before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationHandlerRegistry.Register(Set, TextOccurrenceAnalysisHandler.Instance);
        OperationSlotRegistry.Register(Set, operation =>
        {
            var payload = TextOccurrenceAnalysisPayload.Parse(OperationSlotRegistry.After(operation));
            return new OperationSlot(
                OperationSlotRegistry.Target(operation),
                SnapshotFields.TextSegmentAnalyses,
                payload.Index.ToString(CultureInfo.InvariantCulture));
        });
    }
#pragma warning restore CA2255
}

/// <summary>Closed payload for <see cref="TextOccurrenceAnalysisOperationKinds.Set"/>.</summary>
public sealed record TextOccurrenceAnalysisPayload(int Index, CanonicalId Analysis, CanonicalId Wordform)
{
    /// <summary>Reads <c>{ "index": n, "analysis": id, "wordform": id }</c>.</summary>
    public static TextOccurrenceAnalysisPayload Parse(JsonElement after)
    {
        const string kind = TextOccurrenceAnalysisOperationKinds.Set;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["index", "analysis", "wordform"], kind);
        if (!after.TryGetProperty("index", out var indexElement) ||
            indexElement.ValueKind != JsonValueKind.Number ||
            !indexElement.TryGetInt32(out var index) ||
            index < 0)
            throw new ContractParseException($"'{kind}' operation 'after.index' must be a non-negative integer.");
        var analysis = ClosedPayloadParsing.GetRequiredCanonicalId(after, "analysis", kind);
        var wordform = ClosedPayloadParsing.GetRequiredCanonicalId(after, "wordform", kind);
        return new TextOccurrenceAnalysisPayload(index, analysis, wordform);
    }
}

/// <summary>A refusal for a text occurrence assignment error, carrying a registered code.</summary>
public sealed class TextOccurrenceRefusal : ProposalRefusalException
{
    internal TextOccurrenceRefusal(
        string code,
        FailureReason reason,
        string message,
        IReadOnlyDictionary<string, string> details)
        : base(code, reason, message, details) { }
}

/// <summary>Shared validation for text occurrence assignments.</summary>
public static class TextOccurrenceValidation
{
    /// <summary>Resolves a segment and checks optional owning text and paragraph cross-checks.</summary>
    public static ISegment ResolveSegment(
        LcmCache cache,
        CanonicalId segmentId,
        CanonicalId? textId,
        CanonicalId? paragraphId,
        string constructName)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var repo = cache.ServiceLocator.ObjectRepository;
        if (!repo.TryGetObject(segmentId.ToGuid(), out var foundSegment) ||
            foundSegment is null || !foundSegment.IsValidObject || foundSegment is not ISegment segment)
        {
            throw new TextOccurrenceRefusal(
                RefusalCodes.TextOccurrenceInvalidTarget,
                FailureReason.InvalidArgument,
                $"'{constructName}': segment '{segmentId.Value}' does not exist in this project.",
                new Dictionary<string, string> { ["segment"] = segmentId.Value });
        }

        var owningText = RequireOwningText(segment, constructName);

        if (paragraphId is { } pid)
        {
            if (!repo.TryGetObject(pid.ToGuid(), out var foundPara) ||
                foundPara is null || !foundPara.IsValidObject || foundPara is not IStTxtPara para)
            {
                throw new TextOccurrenceRefusal(
                    RefusalCodes.TextOccurrenceInvalidTarget,
                    FailureReason.InvalidArgument,
                    $"'{constructName}': paragraph '{pid.Value}' does not exist in this project.",
                    new Dictionary<string, string> { ["paragraph"] = pid.Value });
            }
            if (segment.Owner?.Guid != para.Guid)
            {
                throw new TextOccurrenceRefusal(
                    RefusalCodes.TextOccurrenceInvalidTarget,
                    FailureReason.InvalidArgument,
                    $"'{constructName}': segment '{segmentId.Value}' does not belong to paragraph '{pid.Value}'.",
                    new Dictionary<string, string> { ["segment"] = segmentId.Value, ["paragraph"] = pid.Value });
            }
        }

        if (textId is { } tid)
        {
            if (!repo.TryGetObject(tid.ToGuid(), out var foundText) ||
                foundText is null || !foundText.IsValidObject || foundText is not IText text)
            {
                throw new TextOccurrenceRefusal(
                    RefusalCodes.TextOccurrenceInvalidTarget,
                    FailureReason.InvalidArgument,
                    $"'{constructName}': text '{tid.Value}' does not exist in this project.",
                    new Dictionary<string, string> { ["text"] = tid.Value });
            }
            if (owningText.Guid != text.Guid)
            {
                throw new TextOccurrenceRefusal(
                    RefusalCodes.TextOccurrenceInvalidTarget,
                    FailureReason.InvalidArgument,
                    $"'{constructName}': segment '{segmentId.Value}' does not belong to text '{tid.Value}'.",
                    new Dictionary<string, string> { ["segment"] = segmentId.Value, ["text"] = tid.Value });
            }
        }

        return segment;
    }

    /// <summary>Ensures the segment is owned by a project <see cref="IText"/> rather than Scripture or another owner.</summary>
    public static IText RequireOwningText(ISegment segment, string constructName) =>
        segment.OwnerOfClass<IText>() ?? throw new TextOccurrenceRefusal(
            RefusalCodes.TextOccurrenceInvalidTarget,
            FailureReason.InvalidArgument,
            $"'{constructName}': segment '{CanonicalId.FromGuid(segment.Guid).Value}' does not belong to a project Text.",
            new Dictionary<string, string> { ["segment"] = CanonicalId.FromGuid(segment.Guid).Value });

    /// <summary>Validates that <paramref name="index"/> is a word and returns its wordform.</summary>
    public static (IAnalysis Current, IWfiWordform Wordform) ResolveOccurrence(
        ISegment segment, int index, string constructName, bool stale = false)
    {
        var segmentId = CanonicalId.FromGuid(segment.Guid).Value;
        if (index < 0 || index >= segment.AnalysesRS.Count)
        {
            var message = $"'{constructName}': occurrence index {index} is out of range for segment '{segmentId}' " +
                $"(count {segment.AnalysesRS.Count}).";
            var details = new Dictionary<string, string>
            {
                ["segment"] = segmentId,
                ["index"] = index.ToString(CultureInfo.InvariantCulture),
            };
            if (stale)
                throw new TextOccurrenceRefusal(RefusalCodes.TextOccurrenceStale, FailureReason.Refused, message, details);
            throw new TextOccurrenceRefusal(RefusalCodes.TextOccurrenceInvalidTarget, FailureReason.InvalidArgument, message, details);
        }
        var current = segment.AnalysesRS[index];
        if (current is IPunctuationForm || current.Wordform is null)
        {
            var message = $"'{constructName}': occurrence {index} of segment '{segmentId}' is punctuation, not a word.";
            var details = new Dictionary<string, string>
            {
                ["segment"] = segmentId,
                ["index"] = index.ToString(CultureInfo.InvariantCulture),
            };
            if (stale)
                throw new TextOccurrenceRefusal(RefusalCodes.TextOccurrenceStale, FailureReason.Refused, message, details);
            throw new TextOccurrenceRefusal(RefusalCodes.TextOccurrencePunctuation, FailureReason.InvalidArgument, message, details);
        }
        return (current, current.Wordform);
    }

    /// <summary>
    /// Resolves <paramref name="analysisId"/> as an analysis, gloss, or bare wordform of
    /// <paramref name="wordform"/>.
    /// </summary>
    public static IAnalysis ResolveTargetAnalysis(
        LcmCache cache, CanonicalId analysisId, IWfiWordform wordform, string constructName)
    {
        var repo = cache.ServiceLocator.ObjectRepository;
        if (!repo.TryGetObject(analysisId.ToGuid(), out var found) || found is null || !found.IsValidObject)
        {
            throw new TextOccurrenceRefusal(
                RefusalCodes.TextOccurrenceInvalidTarget,
                FailureReason.InvalidArgument,
                $"'{constructName}': target analysis '{analysisId.Value}' does not exist in this project.",
                new Dictionary<string, string> { ["analysis"] = analysisId.Value });
        }

        var wordformId = CanonicalId.FromGuid(wordform.Guid).Value;
        switch (found)
        {
            case IWfiWordform targetWordform:
                if (targetWordform.Guid != wordform.Guid)
                    throw WrongWordform(constructName, analysisId, wordformId, CanonicalId.FromGuid(targetWordform.Guid).Value);
                return targetWordform;

            case IWfiAnalysis analysis:
                var owner = analysis.Owner as IWfiWordform;
                if (owner is null || owner.Guid != wordform.Guid)
                    throw WrongWordform(constructName, analysisId, wordformId,
                        owner is null ? "<none>" : CanonicalId.FromGuid(owner.Guid).Value);
                return analysis;

            case IWfiGloss gloss:
                var glossOwner = (gloss.Owner as IWfiAnalysis)?.Owner as IWfiWordform;
                if (glossOwner is null || glossOwner.Guid != wordform.Guid)
                    throw WrongWordform(constructName, analysisId, wordformId,
                        glossOwner is null ? "<none>" : CanonicalId.FromGuid(glossOwner.Guid).Value);
                return gloss;

            default:
                throw new TextOccurrenceRefusal(
                    RefusalCodes.TextOccurrenceInvalidTarget,
                    FailureReason.InvalidArgument,
                    $"'{constructName}': '{analysisId.Value}' is a '{found.ClassName}', " +
                    "expected WfiAnalysis, WfiGloss, or WfiWordform.",
                    new Dictionary<string, string> { ["analysis"] = analysisId.Value });
        }
    }

    private static TextOccurrenceRefusal WrongWordform(
        string constructName, CanonicalId analysisId, string expectedWordformId, string actualWordformId) =>
        new(
            RefusalCodes.TextOccurrenceWrongWordform,
            FailureReason.InvalidArgument,
            $"'{constructName}': '{analysisId.Value}' belongs to wordform '{actualWordformId}', " +
            $"not occurrence wordform '{expectedWordformId}'.",
            new Dictionary<string, string>
            {
                ["analysis"] = analysisId.Value,
                ["expectedWordform"] = expectedWordformId,
                ["actualWordform"] = actualWordformId,
            });
}

internal sealed class TextOccurrenceAnalysisHandler : IOperationHandler
{
    internal static readonly TextOccurrenceAnalysisHandler Instance = new();
    private const string Kind = TextOccurrenceAnalysisOperationKinds.Set;
    private TextOccurrenceAnalysisHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var payload = TextOccurrenceAnalysisPayload.Parse(operation.After ?? throw new ContractParseException(
            $"'{Kind}' operation requires 'after'."));
        var (id, segment) = TargetResolution.Resolve<ISegment>(cache, operation, Kind);
        TextOccurrenceValidation.RequireOwningText(segment, Kind);
        var (current, wordform) = TextOccurrenceValidation.ResolveOccurrence(
            segment, payload.Index, Kind, stale: true);
        if (wordform.Guid != payload.Wordform.ToGuid())
        {
            throw new TextOccurrenceRefusal(
                RefusalCodes.TextOccurrenceStale,
                FailureReason.Refused,
                $"'{Kind}': occurrence {payload.Index} of segment '{id.Value}' is now wordform " +
                $"'{CanonicalId.FromGuid(wordform.Guid).Value}', not '{payload.Wordform.Value}'.",
                new Dictionary<string, string>
                {
                    ["segment"] = id.Value,
                    ["index"] = payload.Index.ToString(CultureInfo.InvariantCulture),
                    ["expectedWordform"] = payload.Wordform.Value,
                    ["actualWordform"] = CanonicalId.FromGuid(wordform.Guid).Value,
                });
        }
        var target = TextOccurrenceValidation.ResolveTargetAnalysis(cache, payload.Analysis, wordform, Kind);
        touchedTargets.Add(id);
        var before = Slot(payload.Index, current);
        segment.AnalysesRS[payload.Index] = target;
        return new ExpectedEffect(id, SnapshotFields.TextSegmentAnalyses, before, Slot(payload.Index, target));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var payload = TextOccurrenceAnalysisPayload.Parse(operation.After ?? throw new ContractParseException(
            $"'{Kind}' operation requires 'after'."));
        var (id, segment) = TargetResolution.Resolve<ISegment>(cache, operation, Kind);
        var current = payload.Index < segment.AnalysesRS.Count
            ? Slot(payload.Index, segment.AnalysesRS[payload.Index])
            : new Dictionary<string, string>(StringComparer.Ordinal);
        return new ExpectedEffect(id, SnapshotFields.TextSegmentAnalyses, current, current);
    }

    private static IReadOnlyDictionary<string, string> Slot(int index, IAnalysis value)
    {
        var key = index.ToString(CultureInfo.InvariantCulture);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [key] = value is IPunctuationForm punct
                ? "punct:" + (punct.Form.Text ?? string.Empty)
                : CanonicalId.FromGuid(value.Guid).Value,
        };
    }
}
