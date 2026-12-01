using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Runner.Composers;

/// <summary>Finds the Text an <see cref="AuthorTextIntent"/> names by identity and checks it still reads as authored.</summary>
public static class AuthorTextExisting
{
    /// <summary>
    /// Null when the project holds no Text under the intent's identity. Otherwise the Text, when it matches the intent
    /// exactly; an <see cref="InvalidOperationException"/> naming the Text and its first difference when it does not.
    /// </summary>
    public static ComposedRelatedObject? Check(LcmCache cache, AuthorTextIntent intent)
    {
        var (ws, analysisTag, tag) = AuthorTextComposer.Resolve(cache, intent);
        var id = AuthorTextComposer.IdentityOf(tag, analysisTag, intent);
        if (!cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(id.ToGuid(), out var found) || found is not IText text)
            return null;
        var analysis = cache.WritingSystemFactory.GetWsFromStr(analysisTag);
        var difference = FirstDifference(cache, text, intent, ws, analysis);
        if (difference is not null)
            throw new InvalidOperationException(
                $"'AuthorText': the Text '{intent.Title}' ({id.Value}) is already in the project but no longer reads as authored: {difference}. " +
                "Change the intent to match it or edit the Text itself.");
        return new ComposedRelatedObject("text", id.Value, $"already authored: {intent.Title} {id.Value}");
    }

    private static string? FirstDifference(LcmCache cache, IText text, AuthorTextIntent intent, int ws, int analysis)
    {
        if (text.Name.get_String(ws).Text != intent.Title) return "its title differs";
        if (HoldsOtherThan(text.Name, ws)) return "its title has a form in another writing system";
        var paragraphs = text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>().ToArray() ?? [];
        if (paragraphs.Length != intent.Paragraphs.Count) return $"it has {paragraphs.Length} paragraphs, the intent {intent.Paragraphs.Count}";
        for (var index = 0; index < paragraphs.Length; index++)
        {
            var authored = intent.Paragraphs[index];
            if (paragraphs[index].Contents.Text != string.Join(" ", authored.Segments.Select(segment => segment.Text)))
                return $"paragraph {index + 1} text differs";
            var boundaries = TsStringUtils.MakeString(paragraphs[index].Contents.Text, ws).GetSegments(cache.WritingSystemFactory).Count;
            if (paragraphs[index].SegmentsOS.Count != boundaries)
                return $"paragraph {index + 1} has {paragraphs[index].SegmentsOS.Count} segments, not the {boundaries} its text gives";
            var byOffset = new Dictionary<int, AuthorTextSegment>();
            var offset = 0;
            foreach (var segment in authored.Segments)
            {
                byOffset[offset] = segment;
                offset += segment.Text.Length + 1;
            }
            var number = 0;
            foreach (var stored in paragraphs[index].SegmentsOS)
            {
                number++;
                byOffset.TryGetValue(stored.BeginOffset, out var expected);
                var where = $"paragraph {index + 1} segment {number}";
                if (Text(stored.FreeTranslation.get_String(analysis)) != expected?.FreeTranslation) return $"{where} free translation differs";
                if (Text(stored.LiteralTranslation.get_String(analysis)) != expected?.LiteralTranslation) return $"{where} literal translation differs";
                if (HoldsOtherThan(stored.FreeTranslation, analysis) || HoldsOtherThan(stored.LiteralTranslation, analysis) ||
                    stored.NotesOS.Any(note => HoldsOtherThan(note.Content, analysis)))
                    return $"{where} has a translation or note in another writing system";
                var notes = stored.NotesOS.Select(note => Text(note.Content.get_String(analysis))).ToArray();
                if (!notes.SequenceEqual(expected?.Notes ?? [])) return $"{where} notes differ";
            }
        }
        return null;
    }

    // The intent writes one writing system, so a form in any other was added since.
    private static bool HoldsOtherThan(ITsMultiString value, int authored)
    {
        for (var index = 0; index < value.StringCount; index++)
        {
            var form = value.GetStringFromIndex(index, out var ws);
            if (ws != authored && !string.IsNullOrEmpty(form.Text)) return true;
        }
        return false;
    }

    private static string? Text(ITsString value) => string.IsNullOrEmpty(value.Text) ? null : value.Text;
}
