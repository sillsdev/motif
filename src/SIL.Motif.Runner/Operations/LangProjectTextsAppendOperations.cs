using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the operation kind that adds paragraphs at the end of an existing Text.</summary>
/// <remarks>
/// Targets the Text. The closed <c>after</c> payload is <c>{ "genre": "motif", "analysisWs": tag, "paragraphs": [...] }</c>,
/// with paragraphs as <c>texts/langProject/createTexts</c> takes them; <c>genre</c> and <c>analysisWs</c> are optional, and
/// <c>genre</c> requires the Text to be in the Genre "Motif" already. No existing paragraph is read or written, so two
/// appends to one Text never conflict. A paragraph's id is fixed when the operation is drafted, so a paragraph the Text
/// already holds as given is left alone, and one that differs is refused.
/// </remarks>
public static class LangProjectTextsAppendOperationKinds
{
    public const string Append = "texts/text/appendParagraphs";

    /// <summary>The field the operation's slots and effect name.</summary>
    public const string Field = "texts/text/paragraphs";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Append);
        OperationHandlerRegistry.Register(Append, AppendTextParagraphsHandler.Instance);
        OperationSlotRegistry.RegisterMany(Append, operation =>
        [
            .. TextAppendPayload.Parse(OperationSlotRegistry.After(operation)).Paragraphs.SelectMany(paragraph => new[]
            {
                new OperationSlot(OperationSlotRegistry.Target(operation), Field, OperationSlotRegistry.MemberKey(paragraph.Id)),
                new OperationSlot(paragraph.Id, OperationSlot.IdentityField),
            }),
        ]);
    }
#pragma warning restore CA2255
}

/// <summary>The closed payload of an append.</summary>
public sealed record TextAppendPayload(IReadOnlyList<TextCreateParagraph> Paragraphs, string? AnalysisWritingSystem,
    bool MotifGenre)
{
    private const string Kind = LangProjectTextsAppendOperationKinds.Append;

    /// <summary>Reads and checks the payload.</summary>
    public static TextAppendPayload Parse(JsonElement after)
    {
        LangProjectTextsCreatePayload.Object(Kind, after, "paragraphs", "analysisWs", "genre");
        var (paragraphs, analysisWs) =
            LangProjectTextsCreatePayload.Paragraphs(Kind, after, new HashSet<CanonicalId>(CanonicalId.ByGuid));
        return new(paragraphs, analysisWs, LangProjectTextsCreatePayload.Genre(Kind, after));
    }
}

internal sealed class AppendTextParagraphsHandler : IOperationHandler
{
    internal static readonly AppendTextParagraphsHandler Instance = new();
    private const string Kind = LangProjectTextsAppendOperationKinds.Append;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Placement is not null || operation.EntityId is not null || operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}' takes no placement, entityId or storage GUID.");
        var payload = TextAppendPayload.Parse(OperationSlotRegistry.After(operation));
        var (id, text) = TargetResolution.Resolve<IText>(cache, operation, Kind);
        if (payload.MotifGenre && !MotifGenre.Holds(text)) throw new MotifGenreMissingException(id);
        var contents = text.ContentsOA ??
            throw new InvalidOperationException($"'{Kind}': the Text '{id.Value}' has no contents to append to.");
        var analysisWs = payload.AnalysisWritingSystem is { } tag
            ? LangProjectTextsAnalysis.Handle(cache, tag, Kind) : cache.DefaultAnalWs;
        var before = State(cache, payload);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var absent = new List<TextCreateParagraph>();
        foreach (var paragraph in payload.Paragraphs)
        {
            if (!repository.TryGetObject(paragraph.Id.ToGuid(), out _)) absent.Add(paragraph);
            else if (ExistingParagraph.Difference(cache, contents, paragraph, analysisWs) is { } difference)
                throw new TextParagraphConflictException(id, paragraph.Id, difference);
        }
        foreach (var paragraph in absent)
            foreach (var segment in paragraph.Segments)
            {
                CreateIdentity.RequireFresh(cache, segment.Id, Kind, "Segment");
                foreach (var note in segment.Notes) CreateIdentity.RequireFresh(cache, note.Id, Kind, "Note");
            }
        var wordforms = CreateTextHandler.Wordforms(cache, absent, Kind);
        foreach (var paragraph in absent)
            CreateTextHandler.CreateParagraph(cache, contents, paragraph,
                CreateTextHandler.Handle(cache, paragraph.WritingSystem, Kind), analysisWs, wordforms);
        touchedTargets.Add(id);
        return new ExpectedEffect(id, LangProjectTextsAppendOperationKinds.Field, before, State(cache, payload));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var payload = TextAppendPayload.Parse(OperationSlotRegistry.After(operation));
        var id = operation.Target ?? throw new InvalidOperationException($"'{Kind}' requires target.");
        var current = State(cache, payload);
        return new ExpectedEffect(id, LangProjectTextsAppendOperationKinds.Field, current, current);
    }

    // Only the paragraphs the payload names, so a change elsewhere in the Text leaves the footprint as it was.
    private static SortedDictionary<string, string> State(LcmCache cache, TextAppendPayload payload)
    {
        var state = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var paragraph in payload.Paragraphs)
        {
            if (!repository.TryGetObject(paragraph.Id.ToGuid(), out var found)) continue;
            state[paragraph.Id.Value] = found is IStTxtPara held ? held.Contents?.Text ?? "" : found.ClassName;
            if (found is IStTxtPara para) state[paragraph.Id.Value + "/structure"] = ExistingParagraph.Digest(para);
        }
        return state;
    }
}

/// <summary>Writing system tags an append names.</summary>
internal static class LangProjectTextsAnalysis
{
    internal static int Handle(LcmCache cache, string tag, string kind)
    {
        var handle = CreateTextHandler.Handle(cache, tag, kind);
        return cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Any(system => system.Handle == handle) ? handle
            : throw new InvalidOperationException($"'{kind}': annotations need a project analysis writing system.");
    }
}

/// <summary>Compares a paragraph the project holds with the paragraph a payload gives under its id.</summary>
public static class ExistingParagraph
{
    /// <summary>
    /// What differs, or null when the paragraph stands in <paramref name="contents"/> as given. A word since analysed
    /// still counts as its wordform, and a Note or translation the payload does not give may be there.
    /// </summary>
    public static string? Difference(LcmCache cache, IStText contents, TextCreateParagraph planned, int analysisWs)
    {
        var found = cache.ServiceLocator.GetInstance<ICmObjectRepository>().GetObject(planned.Id.ToGuid());
        if (found is not IStTxtPara paragraph || paragraph.Owner.Guid != contents.Guid) return "its id names another object";
        if (planned.Text is not null && !string.Equals(paragraph.Contents.Text?.Normalize(NormalizationForm.FormD),
                planned.Text, StringComparison.Ordinal))
            return "its text differs";
        if (paragraph.SegmentsOS.Count != planned.Segments.Count) return "its segments differ";
        for (var index = 0; index < planned.Segments.Count; index++)
        {
            var (segment, wanted) = (paragraph.SegmentsOS[index], planned.Segments[index]);
            if (segment.Guid != wanted.Id.ToGuid() || wanted.BeginOffset is { } offset && segment.BeginOffset != offset)
                return "its segments differ";
            if (!Words(segment).SequenceEqual(wanted.Words.Select(word => word.ToGuid()))) return "its words differ";
            if (wanted.FreeTranslation is { } free && segment.FreeTranslation.get_String(analysisWs).Text != free ||
                wanted.LiteralTranslation is { } literal && segment.LiteralTranslation.get_String(analysisWs).Text != literal)
                return "a translation differs";
            foreach (var note in wanted.Notes)
                if (segment.NotesOS.FirstOrDefault(item => item.Guid == note.Id.ToGuid()) is not { } held ||
                    held.Content.get_String(analysisWs).Text != note.Text)
                    return "a Note differs";
        }
        return null;
    }

    private static IEnumerable<Guid> Words(ISegment segment) =>
        segment.AnalysesRS.Where(item => item.Wordform is not null).Select(item => item.Wordform.Guid);

    /// <summary>A fingerprint of a paragraph's segments, words, translations and Notes.</summary>
    internal static string Digest(IStTxtPara paragraph)
    {
        var parts = new List<string?>();
        foreach (var segment in paragraph.SegmentsOS)
        {
            parts.Add(segment.Guid.ToString("N"));
            parts.Add(segment.BeginOffset.ToString(System.Globalization.CultureInfo.InvariantCulture));
            parts.AddRange(Words(segment).Select(word => word.ToString("N")));
            foreach (var ws in segment.FreeTranslation.AvailableWritingSystemIds.Order())
                parts.Add(segment.FreeTranslation.get_String(ws).Text);
            foreach (var ws in segment.LiteralTranslation.AvailableWritingSystemIds.Order())
                parts.Add(segment.LiteralTranslation.get_String(ws).Text);
            foreach (var note in segment.NotesOS)
            {
                parts.Add(note.Guid.ToString("N"));
                parts.AddRange(note.Content.AvailableWritingSystemIds.Order().Select(ws => note.Content.get_String(ws).Text));
            }
        }
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts)));
        return "sha256:" + Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

/// <summary>A paragraph id the payload names is there with other content.</summary>
internal sealed class TextParagraphConflictException(CanonicalId text, CanonicalId paragraph, string difference)
    : ProposalRefusalException(RefusalCodes.TextParagraphConflict, FailureReason.Refused,
        $"Paragraph {paragraph.Value} of Text {text.Value} is already there but {difference}; nothing was applied. " +
        "Read the Text and draft again.",
        new Dictionary<string, string> { ["text"] = text.Value, ["paragraph"] = paragraph.Value });

/// <summary>A Text that should be in the Genre "Motif" is not.</summary>
internal sealed class MotifGenreMissingException(CanonicalId text)
    : ProposalRefusalException(RefusalCodes.TextMotifGenreMissing, FailureReason.Refused,
        $"Text {text.Value} is no longer in the Genre \"{MotifGenre.Name}\", so it counts as evidence; nothing was applied. " +
        "Set its Genre again in FieldWorks, then try again.",
        new Dictionary<string, string> { ["text"] = text.Value });
