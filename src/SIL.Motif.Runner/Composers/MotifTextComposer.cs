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
public sealed record MotifTextIntent(string Source, int Number, string Title, string WritingSystem,
    IReadOnlyList<MotifTextParagraph> Paragraphs, string? AnalysisWritingSystem = null);

/// <summary>The Text's id, each paragraph's id in intent order, those already there, and the operations for the rest.</summary>
public sealed record MotifTextPlan(CanonicalId TextId, IReadOnlyList<CanonicalId> ParagraphIds,
    IReadOnlyList<CanonicalId> AlreadyThere, IReadOnlyList<OperationEnvelope> Operations);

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
    /// The operations that leave the Text holding every paragraph of the intent. A paragraph already there as given adds
    /// none; one there with other content is refused.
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
        var textId = TextIdentity(intent.Source, intent.Number);
        var ids = intent.Paragraphs.Select(paragraph => ParagraphIdentity(textId, paragraph.Key)).ToArray();
        var (creates, paragraphs) = AuthorTextComposer.Paragraphs(cache, scratch, intent.WritingSystem,
            intent.Paragraphs.Select(paragraph => new AuthorTextParagraph(paragraph.Segments)).ToArray(), ids);
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var text = repository.TryGetObject(textId.ToGuid(), out var found) ? (IText)found : null;
        var parsed = TextAppendPayload.Parse(JsonSerializer.SerializeToElement(new { analysisWs, paragraphs }, options))
            .Paragraphs;
        var present = new List<CanonicalId>();
        var absent = new List<object>();
        for (var index = 0; index < parsed.Count; index++)
        {
            if (!repository.IsValidObjectId(ids[index].ToGuid())) absent.Add(paragraphs[index]);
            else if (text?.ContentsOA is { } contents && ExistingParagraph.Difference(cache, contents, parsed[index],
                         cache.WritingSystemFactory.GetWsFromStr(analysisWs)) is null)
                present.Add(ids[index]);
            else
                throw new InvalidOperationException(
                    $"'MotifText': paragraph '{intent.Paragraphs[index].Key}' ({ids[index].Value}) is already in the project " +
                    "with other content.");
        }
        if (absent.Count == 0) return new(textId, ids, present, []);
        var needed = TextAppendPayload.Parse(JsonSerializer.SerializeToElement(new { analysisWs, paragraphs = absent }, options))
            .Paragraphs.SelectMany(paragraph => paragraph.Segments).SelectMany(segment => segment.Words)
            .ToHashSet(CanonicalId.ByGuid);
        var words = creates.Where(create => needed.Contains(create.EntityId!.Value)).ToList();
        var dependsOn = words.Select(create => new OperationDependency(create.OperationId)).ToArray();
        var operationKey = string.Join(' ', ids.Where(id => !present.Contains(id)).Select(id => id.Value));
        var write = text is null
            ? new OperationEnvelope(DerivedIdentity.Derive("motif-text-create-operation", textId.Value, operationKey),
                LangProjectTextsOperationKinds.Create, textId, CanonicalId.FromGuid(cache.LangProject.Guid),
                JsonSerializer.SerializeToElement(new
                {
                    name = new { ws = intent.WritingSystem, text = intent.Title }, genre = "motif", analysisWs,
                    contents = DerivedIdentity.Derive("text-contents", textId.Value, "").Value, paragraphs = absent,
                }, options), dependsOn: dependsOn, rationale: Rationale)
            : new OperationEnvelope(DerivedIdentity.Derive("motif-text-append-operation", textId.Value, operationKey),
                LangProjectTextsAppendOperationKinds.Append, target: textId,
                after: JsonSerializer.SerializeToElement(new { genre = "motif", analysisWs, paragraphs = absent }, options),
                dependsOn: dependsOn, rationale: Rationale);
        return new(textId, ids, present, [.. words, write]);
    }
}
