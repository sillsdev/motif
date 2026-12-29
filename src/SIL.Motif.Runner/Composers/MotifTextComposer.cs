using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>One paragraph of a Text Motif writes; <paramref name="Key"/> says what it records and never changes.</summary>
public sealed record MotifTextParagraph(string Key, IReadOnlyList<AuthorTextSegment> Segments, MotifWordNote? OnWord = null);

/// <summary>Paragraphs for one Text Motif writes, named by what it is about and its number.</summary>
/// <param name="WrittenBefore">The paragraph ids Motif has written; one of them the project lacks was removed by a person.</param>
public sealed record MotifTextIntent(string Source, int Number, string Title, string WritingSystem,
    IReadOnlyList<MotifTextParagraph> Paragraphs, string? AnalysisWritingSystem = null,
    IReadOnlyCollection<CanonicalId>? WrittenBefore = null);

/// <summary>What composing did about one paragraph.</summary>
public enum MotifParagraphState
{
    /// <summary>The operations add it.</summary>
    Added,

    /// <summary>The project holds it as written.</summary>
    AlreadyThere,

    /// <summary>The project holds its id with other content, which stays.</summary>
    Differs,

    /// <summary>Motif wrote it and a person removed it; it stays removed.</summary>
    Gone,

    /// <summary>The word the paragraph is about is not a word of its text, so nothing is written.</summary>
    NoSuchWord,
}

/// <summary>The word a paragraph is about, numbered from 0 when it occurs more than once, and the Note on its segment.</summary>
public sealed record MotifWordNote(string Word, int Occurrence, string Note);

/// <summary>Where an added paragraph holds its word: occurrence <paramref name="Occurrence"/> within the segment.</summary>
public sealed record MotifMarkedWord(CanonicalId Segment, CanonicalId Wordform, int Occurrence);

/// <summary>The answer for one paragraph; <paramref name="Difference"/> says what differs.</summary>
public sealed record MotifParagraphAnswer(string Key, CanonicalId Id, MotifParagraphState State, string? Difference = null,
    MotifMarkedWord? Word = null);

/// <summary>The Text's id, one answer per paragraph in intent order, and the operations for those added.</summary>
public sealed record MotifTextPlan(CanonicalId TextId, IReadOnlyList<MotifParagraphAnswer> Paragraphs,
    IReadOnlyList<OperationEnvelope> Operations);

/// <summary>Composes a Text in the Genre "Motif": created the first time, appended to after that.</summary>
public static class MotifTextComposer
{
    private const string Rationale = "Written by Motif.";

    /// <summary>The same in every installation, so two that make this Text make one after Send/Receive.</summary>
    public static CanonicalId TextIdentity(string source, int number) =>
        DerivedIdentity.Derive("motif-text", source, number.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>The paragraph's id, fixed by the Text and the key.</summary>
    public static CanonicalId ParagraphIdentity(CanonicalId textId, string key) =>
        DerivedIdentity.Derive("motif-text-paragraph", textId.Value, key);

    /// <summary>
    /// The operations that add the intent's new paragraphs, and an answer for every paragraph. One that differs or is gone
    /// does not stop the others.
    /// </summary>
    /// <param name="cache">The project.</param>
    /// <param name="scratch">A disposable copy with the same wordforms and writing-system definitions.</param>
    /// <param name="intent">The paragraphs.</param>
    public static MotifTextPlan Build(LcmCache cache, LcmCache scratch, MotifTextIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(scratch);
        ArgumentNullException.ThrowIfNull(intent);
        var (_, analysisWs, _) = AuthorTextComposer.Resolve(cache,
            new AuthorTextIntent(intent.Title, intent.WritingSystem, [], intent.AnalysisWritingSystem));
        var analysis = cache.WritingSystemFactory.GetWsFromStr(analysisWs);
        var textId = TextIdentity(intent.Source, intent.Number);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var text = repository.TryGetObject(textId.ToGuid(), out var found) ? (IText)found : null;
        var writtenBefore = new HashSet<CanonicalId>(intent.WrittenBefore ?? [], CanonicalId.ByGuid);
        var answers = intent.Paragraphs.Select(paragraph =>
        {
            var id = ParagraphIdentity(textId, paragraph.Key);
            if (!repository.IsValidObjectId(id.ToGuid()))
                return new MotifParagraphAnswer(paragraph.Key, id,
                    writtenBefore.Contains(id) ? MotifParagraphState.Gone : MotifParagraphState.Added);
            var difference = text?.ContentsOA is { } contents
                ? ExistingParagraph.Difference(cache, contents, id, Written(paragraph), analysis)
                : "its id names another object";
            return new MotifParagraphAnswer(paragraph.Key, id,
                difference is null ? MotifParagraphState.AlreadyThere : MotifParagraphState.Differs, difference);
        }).ToArray();
        var added = Enumerable.Range(0, answers.Length).Where(index => answers[index].State == MotifParagraphState.Added)
            .ToArray();
        if (added.Length == 0) return new(textId, answers, []);

        var ids = added.Select(index => answers[index].Id).ToArray();
        var (creates, paragraphs) = AuthorTextComposer.Paragraphs(cache, scratch, intent.WritingSystem,
            added.Select(index => new AuthorTextParagraph(intent.Paragraphs[index].Segments)).ToArray(), ids);
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        var kept = new JsonArray();
        var named = new HashSet<string>(StringComparer.Ordinal);
        for (var at = 0; at < added.Length; at++)
        {
            var node = JsonSerializer.SerializeToNode(paragraphs[at], options)!;
            if (intent.Paragraphs[added[at]].OnWord is { } mark)
            {
                var word = Mark(cache, intent.WritingSystem, node, mark, creates);
                answers[added[at]] = word is null
                    ? answers[added[at]] with { State = MotifParagraphState.NoSuchWord }
                    : answers[added[at]] with { Word = word };
                if (word is null) continue;
            }
            foreach (var segment in node["segments"]!.AsArray())
                foreach (var word in segment!["words"]!.AsArray()) named.Add(word!.GetValue<string>());
            kept.Add(node);
        }
        if (kept.Count == 0) return new(textId, answers, []);
        creates = creates.Where(create => named.Contains(create.EntityId!.Value.Value)).ToList();
        ids = [.. added.Where(index => answers[index].State == MotifParagraphState.Added).Select(index => answers[index].Id)];
        var dependsOn = creates.Select(create => new OperationDependency(create.OperationId)).ToArray();
        var operationKey = string.Join(' ', ids.Select(id => id.Value));
        var write = text is null
            ? new OperationEnvelope(DerivedIdentity.Derive("motif-text-create-operation", textId.Value, operationKey),
                LangProjectTextsOperationKinds.Create, textId, CanonicalId.FromGuid(cache.LangProject.Guid),
                JsonSerializer.SerializeToElement(new
                {
                    name = new { ws = intent.WritingSystem, text = intent.Title }, genre = "motif", analysisWs,
                    contents = DerivedIdentity.Derive("text-contents", textId.Value, "").Value, paragraphs = kept,
                }, options), dependsOn: dependsOn, rationale: Rationale)
            : new OperationEnvelope(DerivedIdentity.Derive("motif-text-append-operation", textId.Value, operationKey),
                LangProjectTextsAppendOperationKinds.Append, target: textId,
                after: JsonSerializer.SerializeToElement(new { genre = "motif", analysisWs, paragraphs = kept }, options),
                dependsOn: dependsOn, rationale: Rationale);
        return new(textId, answers, [.. creates, write]);
    }

    // Adds the Note to the segment holding the word and says where that is; null when the paragraph lacks the word.
    private static MotifMarkedWord? Mark(LcmCache cache, string writingSystem, JsonNode paragraph, MotifWordNote mark,
        IReadOnlyList<OperationEnvelope> creates)
    {
        var ws = cache.WritingSystemFactory.GetWsFromStr(writingSystem);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var made = creates.ToDictionary(create => create.EntityId!.Value.Value,
            create => create.After!.Value.GetProperty("text").GetString()!, StringComparer.Ordinal);
        string Form(string id) => made.TryGetValue(id, out var text) ? text
            : ((IWfiWordform)repository.GetObject(CanonicalId.Parse(id).ToGuid())).Form.get_String(ws).Text ?? "";
        var words = paragraph["segments"]!.AsArray()
            .SelectMany(segment => segment!["words"]!.AsArray()
                .Select(word => (Segment: segment!, Id: word!.GetValue<string>())))
            .ToArray();
        var casing = new CaseFunctions(cache.ServiceLocator.WritingSystemManager.Get(ws));
        string Lower(string text) => casing.ToLower(text).Normalize(NormalizationForm.FormD);
        var form = mark.Word.Normalize(NormalizationForm.FormD);
        // The word as written first; only a sentence without it is read by the writing system's casing.
        var matches = words.Where(word => Form(word.Id).Normalize(NormalizationForm.FormD) == form).ToArray();
        if (matches.Length == 0) matches = words.Where(word => Lower(Form(word.Id)) == Lower(form)).ToArray();
        if (mark.Occurrence >= matches.Length) return null;
        var (segment, id) = matches[mark.Occurrence];
        var earlier = matches.Take(mark.Occurrence).Count(word => word.Segment == segment && word.Id == id);
        var segmentId = CanonicalId.Parse(segment["id"]!.GetValue<string>());
        segment["notes"] = new JsonArray(new JsonObject
        {
            ["id"] = DerivedIdentity.Derive("text-note", segmentId.Value, "0").Value,
            ["text"] = Note(mark),
        });
        return new(segmentId, CanonicalId.Parse(id), earlier);
    }

    private static string Note(MotifWordNote mark) => mark.Note.Trim().Normalize(NormalizationForm.FormD);

    private static WrittenContent Written(MotifTextParagraph paragraph) => new(
        string.Join(" ", paragraph.Segments.Select(segment => segment.Text)),
        paragraph.Segments.Select(segment => segment.FreeTranslation).OfType<string>().ToArray(),
        paragraph.Segments.Select(segment => segment.LiteralTranslation).OfType<string>().ToArray(),
        [.. paragraph.Segments.SelectMany(segment => segment.Notes ?? []), .. paragraph.OnWord is { } mark ? new[] { Note(mark) } : []]);
}
