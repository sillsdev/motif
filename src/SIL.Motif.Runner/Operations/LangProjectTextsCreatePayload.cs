using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Operations;

/// <summary>A Note with an explicit creation identity and analysis-language content.</summary>
public sealed record TextCreateNote(CanonicalId Id, string Text);

/// <summary>A segment's explicit wordform bindings, optional baseline offset and analysis-language annotations.</summary>
public sealed record TextCreateSegment(CanonicalId Id, IReadOnlyList<CanonicalId> Words, int? BeginOffset,
    string? FreeTranslation, string? LiteralTranslation, IReadOnlyList<TextCreateNote> Notes);

/// <summary>A paragraph with explicit segments; Text enables LibLCM parsing instead of legacy space joining.</summary>
public sealed record TextCreateParagraph(CanonicalId Id, string WritingSystem, IReadOnlyList<TextCreateSegment> Segments, string? Text);

/// <summary>The closed text creation payload, including optional segment annotations in AnalysisWritingSystem.</summary>
public sealed record TextCreatePayload(string NameWritingSystem, string NameText, CanonicalId Contents,
    IReadOnlyList<TextCreateParagraph> Paragraphs, string? AnalysisWritingSystem, bool MotifGenre);

/// <summary>Parses text creation without imposing limits beyond LibLCM's model.</summary>
public static class LangProjectTextsCreatePayload
{
    private const string Kind = LangProjectTextsOperationKinds.Create;

    public static TextCreatePayload Parse(JsonElement after)
    {
        Object(Kind, after, "name", "contents", "paragraphs", "analysisWs", "genre");
        var name = Required(Kind, after, "name", JsonValueKind.Object);
        Object(Kind, name, "ws", "text");
        var nameWs = Tag(Kind, name, "ws");
        var nameText = Text(Kind, name, "text");
        var contents = Id(Kind, after, "contents");
        var (paragraphs, analysisWs) = Paragraphs(Kind, after, new HashSet<CanonicalId>(CanonicalId.ByGuid) { contents });
        return new TextCreatePayload(nameWs, nameText, contents, paragraphs, analysisWs, Genre(Kind, after));
    }

    /// <summary>Whether <c>genre</c> is given; its one value is <c>"motif"</c>.</summary>
    internal static bool Genre(string kind, JsonElement after) =>
        after.TryGetProperty("genre", out _) &&
        (ClosedPayloadParsing.GetRequiredString(after, "genre", kind) == "motif" ? true
            : throw Refuse(kind, "'genre' is \"motif\" or absent."));

    /// <summary>The <c>paragraphs</c> and <c>analysisWs</c> a create and an append share.</summary>
    internal static (IReadOnlyList<TextCreateParagraph> Paragraphs, string? AnalysisWritingSystem) Paragraphs(string kind,
        JsonElement after, HashSet<CanonicalId> seen)
    {
        CanonicalId Unique(JsonElement item)
        {
            var id = Id(kind, item, "id");
            return seen.Add(id) ? id : throw Refuse(kind, "a created identity is used twice.");
        }
        var paragraphs = new List<TextCreateParagraph>();
        foreach (var item in Required(kind, after, "paragraphs", JsonValueKind.Array).EnumerateArray())
        {
            Object(kind, item, "id", "ws", "segments", "text");
            var paragraphId = Unique(item);
            var ws = Tag(kind, item, "ws");
            var baseline = OptionalText(kind, item, "text");
            var segments = new List<TextCreateSegment>();
            foreach (var segment in Required(kind, item, "segments", JsonValueKind.Array).EnumerateArray())
            {
                Object(kind, segment, "id", "words", "beginOffset", "freeTranslation", "literalTranslation", "notes");
                var segmentId = Unique(segment);
                var words = Required(kind, segment, "words", JsonValueKind.Array).EnumerateArray().Select(word =>
                    word.ValueKind == JsonValueKind.String && CanonicalId.TryParse(word.GetString()!, out var id)
                        ? id : throw Refuse(kind, "every word is a wordform identity.")).ToArray();
                if (baseline is null && words.Length == 0) throw Refuse(kind, "each legacy segment holds at least one word.");
                int? offset = null;
                if (segment.TryGetProperty("beginOffset", out var value))
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < 0 || baseline is null || number >= baseline.Length)
                        throw Refuse(kind, "beginOffset needs a valid offset into paragraph text.");
                    offset = number;
                }
                if (baseline is not null && (offset is null || segments.Count == 0 && offset != 0 ||
                    segments.Count > 0 && offset <= segments[^1].BeginOffset))
                    throw Refuse(kind, "parsed segments need increasing beginOffset values starting at zero.");
                var notes = new List<TextCreateNote>();
                if (segment.TryGetProperty("notes", out _))
                    foreach (var note in Required(kind, segment, "notes", JsonValueKind.Array).EnumerateArray())
                    {
                        Object(kind, note, "id", "text");
                        notes.Add(new TextCreateNote(Unique(note), Text(kind, note, "text")));
                    }
                segments.Add(new TextCreateSegment(segmentId, words, offset, OptionalText(kind, segment, "freeTranslation"),
                    OptionalText(kind, segment, "literalTranslation"), notes));
            }
            if (segments.Count == 0) throw Refuse(kind, "each paragraph holds at least one segment.");
            paragraphs.Add(new TextCreateParagraph(paragraphId, ws, segments, baseline));
        }
        if (paragraphs.Count == 0) throw Refuse(kind, "a text holds at least one paragraph.");
        var analysisWs = after.TryGetProperty("analysisWs", out _) ? Tag(kind, after, "analysisWs") : null;
        if (analysisWs is null && paragraphs.SelectMany(p => p.Segments).Any(s =>
            s.FreeTranslation is not null || s.LiteralTranslation is not null || s.Notes.Count > 0))
            throw Refuse(kind, "annotations require analysisWs.");
        return (paragraphs, analysisWs);
    }

    /// <summary>Refuses anything but an object with only these fields, each once.</summary>
    internal static void Object(string kind, JsonElement item, params string[] fields)
    {
        ClosedPayloadParsing.RequireObject(item, kind);
        ClosedPayloadParsing.RejectUnknownProperties(item, fields, kind);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
            if (!seen.Add(property.Name)) throw Refuse(kind, $"duplicate property '{property.Name}'.");
    }

    private static CanonicalId Id(string kind, JsonElement item, string field) =>
        ClosedPayloadParsing.GetRequiredCanonicalId(item, field, kind);

    private static string? OptionalText(string kind, JsonElement item, string field) =>
        item.TryGetProperty(field, out _) ? Text(kind, item, field) : null;

    private static string Text(string kind, JsonElement item, string field)
    {
        var text = ClosedPayloadParsing.GetRequiredString(item, field, kind);
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim() || !text.IsNormalized(NormalizationForm.FormD))
            throw Refuse(kind, $"'{field}' needs nonblank NFD text without edge spaces.");
        return text;
    }

    private static string Tag(string kind, JsonElement item, string field)
    {
        var tag = ClosedPayloadParsing.GetRequiredString(item, field, kind);
        return !string.IsNullOrWhiteSpace(tag) ? tag : throw Refuse(kind, $"'{field}' needs a writing system tag.");
    }

    private static JsonElement Required(string kind, JsonElement parent, string name, JsonValueKind valueKind) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == valueKind ? value
            : throw Refuse(kind, $"'{name}' must be {valueKind}.");

    private static ContractParseException Refuse(string kind, string message) => new($"'{kind}' operation 'after': {message}");
}
