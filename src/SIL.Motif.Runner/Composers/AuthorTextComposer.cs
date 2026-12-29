using System.Globalization;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Authors a Text using LibLCM's segment and word boundaries. Exact NFD forms reuse existing wordforms;
/// missing forms get declared creations. Free Translation, Literal Translation and Notes belong to segments.
/// </summary>
public static class AuthorTextComposer
{
    private const string ConstructName = "AuthorText";
    private const string Rationale = "Authored by the AuthorText composer.";

    /// <summary>
    /// The identity of the Text this intent authors. It is derived from the title, writing systems, and every paragraph,
    /// segment and annotation, so two Texts with one title but different content stay distinct and the same intent
    /// names the same Text on a scratch copy and on the live project.
    /// </summary>
    public static CanonicalId IdentityOf(string writingSystemTag, string analysisWritingSystemTag, AuthorTextIntent intent) =>
        DerivedIdentity.Derive("text", JsonSerializer.Serialize(new { ws = writingSystemTag, analysisWs = analysisWritingSystemTag }),
            JsonSerializer.Serialize(new { intent.Title, intent.Paragraphs }));

    /// <summary>The writing system handle, the analysis writing system tag and the canonical tag the intent names.</summary>
    internal static (int Ws, string AnalysisWs, string WritingSystemTag) Resolve(LcmCache cache, AuthorTextIntent intent)
    {
        var ws = cache.WritingSystemFactory.GetWsFromStr(intent.WritingSystem);
        if (ws == 0) throw new InvalidOperationException($"'{ConstructName}': writing system '{intent.WritingSystem}' is not known to this project.");
        var analysisWs = intent.AnalysisWritingSystem ?? cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        if (!cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Any(system => system.Id == analysisWs))
            throw new InvalidOperationException($"'{ConstructName}': '{analysisWs}' is not an analysis writing system of this project.");
        return (ws, analysisWs, cache.ServiceLocator.WritingSystemManager.Get(ws).Id);
    }

    /// <summary>Returns the wordform creations and the Text creation, or nothing when the project already holds this Text exactly as authored; a Text held under its identity but changed is refused.</summary>
    /// <param name="cache">The project whose writing systems and existing forms determine tokenization and reuse.</param>
    /// <param name="scratch">A disposable copy with the same wordforms and writing-system definitions.</param>
    /// <param name="intent">The authored text and annotations.</param>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, LcmCache scratch, AuthorTextIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(scratch);
        if (ReferenceEquals(cache, scratch)) throw new ArgumentException("The parsing cache must be disposable.", nameof(scratch));
        ArgumentNullException.ThrowIfNull(intent);
        var (ws, analysisWs, writingSystemTag) = Resolve(cache, intent);
        var textId = IdentityOf(writingSystemTag, analysisWs, intent);
        if (AuthorTextExisting.Check(cache, intent) is not null) return [];
        var project = CanonicalId.FromGuid(cache.LangProject.Guid);
        var paragraphIds = intent.Paragraphs.Select((_, index) =>
            DerivedIdentity.Derive("text-paragraph", textId.Value, index.ToString(CultureInfo.InvariantCulture))).ToArray();
        var (creates, paragraphs) = Paragraphs(cache, scratch, intent.WritingSystem, intent.Paragraphs, paragraphIds);
        var after = JsonSerializer.SerializeToElement(new
        {
            name = new { ws = intent.WritingSystem, text = intent.Title }, analysisWs,
            contents = DerivedIdentity.Derive("text-contents", textId.Value, "").Value, paragraphs,
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        LangProjectTextsCreatePayload.Parse(after);
        foreach (var create in creates) LangProjectWordformsCreatePayload.Parse(create.After!.Value);
        var createText = new OperationEnvelope(DerivedIdentity.Derive("text-create-operation", textId.Value, ""), LangProjectTextsOperationKinds.Create, textId, project, after,
            dependsOn: creates.Select(create => new OperationDependency(create.OperationId)).ToArray(), rationale: Rationale);
        return [.. creates, createText];
    }

    /// <summary>
    /// The wordform creations and the payload paragraphs for <paramref name="authoredParagraphs"/> under the given
    /// paragraph ids, with LibLCM's segment and word boundaries.
    /// </summary>
    internal static (List<OperationEnvelope> Creates, object[] Paragraphs) Paragraphs(LcmCache cache, LcmCache scratch,
        string writingSystem, IReadOnlyList<AuthorTextParagraph> authoredParagraphs, IReadOnlyList<CanonicalId> paragraphIds)
    {
        var ws = cache.WritingSystemFactory.GetWsFromStr(writingSystem);
        var writingSystemTag = cache.ServiceLocator.WritingSystemManager.Get(ws).Id;
        var project = CanonicalId.FromGuid(cache.LangProject.Guid);
        var objects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var repository = cache.ServiceLocator.GetInstance<IWfiWordformRepository>();
        var wordforms = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
        var creates = new List<OperationEnvelope>();
        CanonicalId Word(string form)
        {
            if (wordforms.TryGetValue(form, out var known)) return known;
            if (repository.TryGetObject(TsStringUtils.MakeString(form, ws), out var existing))
                return wordforms[form] = CanonicalId.FromGuid(existing.Guid);
            var id = AuthorWordformComposer.IdentityOf(writingSystemTag, form);
            if (objects.IsValidObjectId(id.ToGuid()))
                throw new InvalidOperationException($"'{ConstructName}': the identity for a new word is already held by a wordform whose form was changed; " +
                    "restore or rename that wordform first.");
            wordforms[form] = id;
            creates.Add(new OperationEnvelope(AuthorWordformComposer.OperationIdOf(id), LangProjectWordformsOperationKinds.Create, id, project,
                JsonSerializer.SerializeToElement(new { ws = writingSystem, text = form }), rationale: Rationale));
            return id;
        }

        var scratchWs = scratch.WritingSystemFactory.GetWsFromStr(writingSystem);
        if (scratchWs == 0) throw new InvalidOperationException($"'{ConstructName}': the parsing cache lacks the writing system.");
        var parsed = new List<IStTxtPara>();
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
        {
            // Fresh paragraphs bind against the complete inventory that the Proposal creates before the Text.
            for (var pass = 0; pass < 2; pass++)
            {
                var text = scratch.ServiceLocator.GetInstance<ITextFactory>().Create();
                text.ContentsOA = scratch.ServiceLocator.GetInstance<IStTextFactory>().Create();
                foreach (var paragraph in authoredParagraphs)
                {
                    var para = scratch.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                    text.ContentsOA.ParagraphsOS.Add(para);
                    para.Contents = TsStringUtils.MakeString(string.Join(" ", paragraph.Segments.Select(segment => segment.Text)), scratchWs);
                    ParagraphParser.ParseParagraph(para);
                    if (pass == 0)
                    {
                        foreach (var analysis in para.SegmentsOS.SelectMany(segment => segment.AnalysesRS))
                            if (analysis.Wordform is not null) Word(analysis.Wordform.Form.get_String(scratchWs).Text);
                    }
                    else parsed.Add(para);
                }
            }
        });
        var paragraphs = authoredParagraphs.Select((paragraph, paragraphIndex) =>
        {
            var baseline = string.Join(" ", paragraph.Segments.Select(segment => segment.Text));
            var text = TsStringUtils.MakeString(baseline, ws);
            var boundaries = text.GetSegments(cache.WritingSystemFactory);
            var byOffset = boundaries.ToDictionary(segment => segment.IchMin);
            var annotations = new Dictionary<int, AuthorTextSegment>();
            var offset = 0;
            foreach (var authored in paragraph.Segments)
            {
                if (authored.FreeTranslation is not null || authored.LiteralTranslation is not null || authored.Notes?.Count > 0)
                {
                    if (!byOffset.TryGetValue(offset, out var boundary) || boundary.Text.TrimEnd() != authored.Text)
                        throw new InvalidOperationException($"'{ConstructName}': annotated text must be exactly one FieldWorks segment; use sentence punctuation or a separate paragraph.");
                    annotations[offset] = authored;
                }
                offset += authored.Text.Length + 1;
            }
            var paragraphId = paragraphIds[paragraphIndex];
            return new
            {
                id = paragraphId.Value, ws = writingSystem, text = baseline,
                segments = parsed[paragraphIndex].SegmentsOS.Select((segment, segmentIndex) =>
                {
                    var segmentId = DerivedIdentity.Derive("text-segment", paragraphId.Value, segmentIndex.ToString(CultureInfo.InvariantCulture));
                    annotations.TryGetValue(segment.BeginOffset, out var annotation);
                    return new
                    {
                        id = segmentId.Value, beginOffset = segment.BeginOffset,
                        words = segment.AnalysesRS.Where(item => item.Wordform is not null)
                            .Select(item => Word(item.Wordform.Form.get_String(scratchWs).Text).Value).ToArray(),
                        freeTranslation = annotation?.FreeTranslation,
                        literalTranslation = annotation?.LiteralTranslation,
                        notes = annotation?.Notes?.Select((note, noteIndex) => new
                        {
                            id = DerivedIdentity.Derive("text-note", segmentId.Value, noteIndex.ToString(CultureInfo.InvariantCulture)).Value,
                            text = note,
                        }).ToArray(),
                    };
                }).ToArray(),
            };
        }).ToArray<object>();
        return (creates, paragraphs);
    }
}
