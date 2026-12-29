using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>One paragraph of a Text Motif writes; <paramref name="Key"/> says what it records and never changes.</summary>
public sealed record MotifTextParagraph(string Key, IReadOnlyList<AuthorTextSegment> Segments);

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
}

/// <summary>The answer for one paragraph; <paramref name="Difference"/> says what differs.</summary>
public sealed record MotifParagraphAnswer(string Key, CanonicalId Id, MotifParagraphState State, string? Difference = null);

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
        var dependsOn = creates.Select(create => new OperationDependency(create.OperationId)).ToArray();
        var operationKey = string.Join(' ', ids.Select(id => id.Value));
        var write = text is null
            ? new OperationEnvelope(DerivedIdentity.Derive("motif-text-create-operation", textId.Value, operationKey),
                LangProjectTextsOperationKinds.Create, textId, CanonicalId.FromGuid(cache.LangProject.Guid),
                JsonSerializer.SerializeToElement(new
                {
                    name = new { ws = intent.WritingSystem, text = intent.Title }, genre = "motif", analysisWs,
                    contents = DerivedIdentity.Derive("text-contents", textId.Value, "").Value, paragraphs,
                }, options), dependsOn: dependsOn, rationale: Rationale)
            : new OperationEnvelope(DerivedIdentity.Derive("motif-text-append-operation", textId.Value, operationKey),
                LangProjectTextsAppendOperationKinds.Append, target: textId,
                after: JsonSerializer.SerializeToElement(new { genre = "motif", analysisWs, paragraphs }, options),
                dependsOn: dependsOn, rationale: Rationale);
        return new(textId, answers, [.. creates, write]);
    }

    private static WrittenContent Written(MotifTextParagraph paragraph) => new(
        string.Join(" ", paragraph.Segments.Select(segment => segment.Text)),
        paragraph.Segments.Select(segment => segment.FreeTranslation).OfType<string>().ToArray(),
        paragraph.Segments.Select(segment => segment.LiteralTranslation).OfType<string>().ToArray(),
        paragraph.Segments.SelectMany(segment => segment.Notes ?? []).ToArray());
}
