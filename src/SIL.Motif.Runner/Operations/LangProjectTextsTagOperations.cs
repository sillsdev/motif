using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the operation kind that puts Motif's Text Markup Tags on words of a Motif Text.</summary>
/// <remarks>
/// Targets the Text, which is in the Genre "Motif". The closed <c>after</c> payload is <c>{ "tags": [ { "id", "segment",
/// "wordform", "occurrence", "tag" } ] }</c>: the tag covers occurrence number <c>occurrence</c>, from 0, of the wordform
/// in the segment, so a shift of FieldWorks' word positions does not move it. <c>tag</c> is one of
/// <c>right-reading</c>, <c>wrong-reading</c>, <c>misspelled</c>, <c>foreign-word</c>, <c>abbreviation</c>,
/// <c>numeral</c>, <c>non-word</c> and <c>withdrawn</c>. The "Motif" tag group is made when the project lacks it.
/// </remarks>
public static class LangProjectTextsTagOperationKinds
{
    public const string Add = "texts/text/addTags";

    /// <summary>The field the operation's slots and effect name.</summary>
    public const string Field = "texts/text/tags";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Add);
        OperationHandlerRegistry.Register(Add, AddTextTagsHandler.Instance);
        OperationSlotRegistry.RegisterMany(Add, operation =>
        [
            .. TextTagPayload.Parse(OperationSlotRegistry.After(operation)).Tags.SelectMany(tag => new[]
            {
                new OperationSlot(OperationSlotRegistry.Target(operation), Field, OperationSlotRegistry.MemberKey(tag.Id)),
                new OperationSlot(tag.Id, OperationSlot.IdentityField),
            }),
        ]);
    }
#pragma warning restore CA2255
}

/// <summary>One tag on one word.</summary>
public sealed record TextTagEntry(CanonicalId Id, CanonicalId Segment, CanonicalId Wordform, int Occurrence, MotifTagKind Tag);

/// <summary>The closed payload of a tag addition.</summary>
public sealed record TextTagPayload(IReadOnlyList<TextTagEntry> Tags)
{
    private const string Kind = LangProjectTextsTagOperationKinds.Add;

    /// <summary>Reads and checks the payload.</summary>
    public static TextTagPayload Parse(JsonElement after)
    {
        LangProjectTextsCreatePayload.Object(Kind, after, "tags");
        if (!after.TryGetProperty("tags", out var array) || array.ValueKind != JsonValueKind.Array)
            throw Refuse("'tags' must be Array.");
        var seen = new HashSet<CanonicalId>(CanonicalId.ByGuid);
        var tags = array.EnumerateArray().Select(item =>
        {
            LangProjectTextsCreatePayload.Object(Kind, item, "id", "segment", "wordform", "occurrence", "tag");
            var id = ClosedPayloadParsing.GetRequiredCanonicalId(item, "id", Kind);
            if (!seen.Add(id)) throw Refuse("a created identity is used twice.");
            if (!item.TryGetProperty("occurrence", out var number) || number.ValueKind != JsonValueKind.Number ||
                !number.TryGetInt32(out var occurrence) || occurrence < 0)
                throw Refuse("'occurrence' is a whole number from 0.");
            var tag = MotifTags.OfSlug(ClosedPayloadParsing.GetRequiredString(item, "tag", Kind)) ??
                throw Refuse("'tag' is not one of Motif's tags.");
            return new TextTagEntry(id, ClosedPayloadParsing.GetRequiredCanonicalId(item, "segment", Kind),
                ClosedPayloadParsing.GetRequiredCanonicalId(item, "wordform", Kind), occurrence, tag);
        }).ToArray();
        return tags.Length > 0 ? new(tags) : throw Refuse("'tags' holds at least one tag.");
    }

    private static ContractParseException Refuse(string message) => new($"'{Kind}' operation 'after': {message}");
}

/// <summary>A tag cannot be put where the operation says.</summary>
internal sealed class TextTagRefusalException : ProposalRefusalException
{
    private TextTagRefusalException(string code, FailureReason reason, CanonicalId id, string why)
        : base(code, reason, why + " Nothing was applied.",
            new Dictionary<string, string> { ["id"] = id.Value })
    {
    }

    public static TextTagRefusalException Missing(CanonicalId text, string why) =>
        new(RefusalCodes.TextTagTargetMissing, FailureReason.Refused, text, why);

    public static TextTagRefusalException Conflict(CanonicalId id, string why) =>
        new(RefusalCodes.TextTagConflict, FailureReason.Refused, id, why);
}

internal sealed class AddTextTagsHandler : IOperationHandler
{
    internal static readonly AddTextTagsHandler Instance = new();
    private const string Kind = LangProjectTextsTagOperationKinds.Add;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Placement is not null || operation.EntityId is not null || operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}' takes no placement, entityId or storage GUID.");
        var payload = TextTagPayload.Parse(OperationSlotRegistry.After(operation));
        var (id, text) = TargetResolution.Resolve<IText>(cache, operation, Kind);
        if (!MotifGenre.Holds(text)) throw new MotifGenreMissingException(id);
        var contents = text.ContentsOA ?? throw TextTagRefusalException.Missing(id, $"Text {id.Value} has no contents.");
        var before = State(cache, payload);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var listMissing = FieldWorksLists.LacksTags(cache);
        var groupMissing = !repository.TryGetObject(MotifTags.GroupId, out _);
        foreach (var entry in payload.Tags)
        {
            var segment = repository.TryGetObject(entry.Segment.ToGuid(), out var found) && found is ISegment held &&
                held.Paragraph.Owner.Guid == contents.Guid
                    ? held : throw TextTagRefusalException.Missing(id,
                        $"{entry.Segment.Value} is not a segment of Text {id.Value}.");
            var index = IndexOf(segment, entry) ?? throw TextTagRefusalException.Missing(id,
                $"Segment {entry.Segment.Value} has no occurrence {entry.Occurrence} of the wordform {entry.Wordform.Value}.");
            var possibility = MotifTags.Ensure(cache, entry.Tag);
            if (repository.TryGetObject(entry.Id.ToGuid(), out var existing))
            {
                if (existing is ITextTag same && same.TagRA == possibility && same.BeginSegmentRA == segment &&
                    same.BeginAnalysisIndex == index) continue;
                throw TextTagRefusalException.Conflict(entry.Id, $"{entry.Id.Value} is already there with other content.");
            }
            var tag = cache.ServiceLocator.GetInstance<ITextTagFactory>().Create(entry.Id.ToGuid());
            contents.TagsOC.Add(tag);
            tag.BeginSegmentRA = segment;
            tag.BeginAnalysisIndex = index;
            tag.EndSegmentRA = segment;
            tag.EndAnalysisIndex = index;
            tag.TagRA = possibility;
        }
        touchedTargets.Add(id);
        var after = State(cache, payload);
        if (listMissing) after["tagListCreated"] = "Text Markup Tags";
        if (groupMissing) after["tagGroupCreated"] = $"{MotifGenre.Name} ({CanonicalId.FromGuid(MotifTags.GroupId).Value})";
        return new ExpectedEffect(id, LangProjectTextsTagOperationKinds.Field, before, after);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var payload = TextTagPayload.Parse(OperationSlotRegistry.After(operation));
        var id = operation.Target ?? throw new InvalidOperationException($"'{Kind}' requires target.");
        var current = State(cache, payload);
        return new ExpectedEffect(id, LangProjectTextsTagOperationKinds.Field, current, current);
    }

    private static int? IndexOf(ISegment segment, TextTagEntry entry)
    {
        var left = entry.Occurrence;
        for (var index = 0; index < segment.AnalysesRS.Count; index++)
            if (segment.AnalysesRS[index].Wordform?.Guid == entry.Wordform.ToGuid() && left-- == 0) return index;
        return null;
    }

    private static SortedDictionary<string, string> State(LcmCache cache, TextTagPayload payload)
    {
        var state = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var entry in payload.Tags)
        {
            if (!repository.TryGetObject(entry.Id.ToGuid(), out var found)) continue;
            state[entry.Id.Value] = found is ITextTag tag
                ? $"{tag.BeginSegmentRA?.Guid:D}:{tag.BeginAnalysisIndex}:{tag.TagRA?.Guid:D}" : found.ClassName;
        }
        return state;
    }
}
