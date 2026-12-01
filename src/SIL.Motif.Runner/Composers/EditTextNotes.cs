using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// One Note to set: the Text (name or id), the segment (1-based, counted across the Text) or a word it contains, and the Note.
/// <c>At</c> labels the edit in refusals, such as "line 7" of a TSV file.
/// </summary>
public sealed record EditTextNote(string Text, int? Segment, string? Word, string Note, string? At = null);

/// <summary>
/// The Note edits and the analysis writing system they are written in; omitted uses the project's default.
/// <c>NormalizedEdits</c> counts the edits whose Text, word or Note arrived as other than NFD and was converted.
/// </summary>
public sealed record EditTextNotesIntent(IReadOnlyList<EditTextNote> Edits, string? AnalysisWritingSystem = null, int NormalizedEdits = 0);

/// <summary>Reads a closed intent <c>{ "analysisWs"?, "edits": [ { "text", "segment" | "word", "note", "at"? } ] }</c>.</summary>
public static class EditTextNotesIntentParser
{
    private const string ConstructName = "EditTextNotes";

    public static EditTextNotesIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "analysisWs", "edits");
        var analysisWs = authored.TryGetProperty("analysisWs", out _) ? SoundSystemIntentParsing.Text(authored, "analysisWs") : null;
        if (analysisWs is not null && string.IsNullOrWhiteSpace(analysisWs))
            throw Refuse("'analysisWs' must name a writing system.");
        var edits = new List<EditTextNote>();
        var problems = new List<string>();
        var normalized = 0;
        foreach (var (edit, index) in SoundSystemIntentParsing.Array(authored, "edits").Select((edit, index) => (edit, index + 1)))
        {
            try
            {
                var (parsed, changed) = Edit(edit, index);
                edits.Add(parsed);
                if (changed) normalized++;
            }
            catch (ContractParseException failure) { problems.Add(Strip(failure.Message)); }
        }
        if (problems.Count > 0) throw Refuse(Summarize(problems));
        if (edits.Count == 0) throw Refuse("'edits' needs at least one edit.");
        return new EditTextNotesIntent(edits, analysisWs, normalized);
    }

    /// <summary>The exact first line a TSV file may start with; matched case-insensitively and then skipped.</summary>
    public const string TsvHeader = "Text\tLocator\tNote";

    /// <summary>Reads tab-separated lines <c>Text, segment-number-or-word, Note</c>, after an optional <see cref="TsvHeader"/> line.</summary>
    /// <remarks>
    /// A locator of digits that fits a whole number is a segment; anything else is a word. There is no quoting, so a cell
    /// holds no tab or line break. Every row problem is collected and reported once, with its line number.
    /// </remarks>
    public static JsonElement FromTsv(string tsv, string? analysisWs = null)
    {
        var edits = new List<object>();
        var problems = new List<string>();
        var lineNumber = 0;
        foreach (var raw in tsv.Split('\n'))
        {
            lineNumber++;
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (lineNumber == 1 && string.Equals(line, TsvHeader, StringComparison.OrdinalIgnoreCase)) continue;
            var cells = line.Split('\t');
            if (cells.Length != 3 || cells.Any(cell => cell.Length == 0))
            {
                problems.Add($"line {lineNumber}: needs three nonblank tab-separated cells (Text, segment or word, Note).");
                continue;
            }
            var at = $"line {lineNumber}";
            var bad = cells.Select((cell, column) => (cell, column)).Select(c => (Edge: EdgeSpace(c.cell), Name: new[] { "Text", "Locator", "Note" }[c.column]))
                .Where(c => c.Edge is not null).Select(c => $"{c.Name} has a space at the {c.Edge}").ToArray();
            if (bad.Length > 0)
            {
                problems.Add($"{at}: {string.Join(", ", bad)}; remove it.");
                continue;
            }
            var text = cells[0];
            var note = cells[2];
            edits.Add(int.TryParse(cells[1], NumberStyles.None, CultureInfo.InvariantCulture, out var segment)
                ? new { text, segment, note, at }
                : new { text, word = cells[1], note, at });
        }
        if (problems.Count > 0) throw Refuse(Summarize(problems));
        return JsonSerializer.SerializeToElement(analysisWs is null ? new { edits } : (object)new { analysisWs, edits });
    }

    /// <summary>"start" or "end" for edge white space, else null.</summary>
    private static string? EdgeSpace(string text) =>
        text.Length > 0 && char.IsWhiteSpace(text[0]) ? "start" : text.Length > 0 && char.IsWhiteSpace(text[^1]) ? "end" : null;

    internal static string Summarize(IReadOnlyList<string> problems, int shown = 20) =>
        $"{problems.Count} problem(s):\n  " + string.Join("\n  ", problems.Take(shown)) +
        (problems.Count > shown ? $"\n  ... and {problems.Count - shown} more." : string.Empty);

    private static string Strip(string message) => message.StartsWith($"'{ConstructName}': ", StringComparison.Ordinal)
        ? message[($"'{ConstructName}': ").Length..] : message;

    private static (EditTextNote Edit, bool Normalized) Edit(JsonElement edit, int index)
    {
        SoundSystemIntentParsing.Object(edit, ConstructName + $" edit {index}", "text", "segment", "word", "note", "at");
        var at = edit.TryGetProperty("at", out _) ? SoundSystemIntentParsing.Text(edit, "at") : null;
        var label = $"edit {index}" + (at is null ? string.Empty : $" ({at})");
        var changed = false;
        var text = Nfd(SoundSystemIntentParsing.Text(edit, "text"), "text", label, ref changed);
        var note = Nfd(SoundSystemIntentParsing.Text(edit, "note"), "note", label, ref changed);
        var hasSegment = edit.TryGetProperty("segment", out var segment);
        var hasWord = edit.TryGetProperty("word", out _);
        if (hasSegment == hasWord) throw Refuse($"{label} names exactly one of 'segment' or 'word'.");
        if (hasWord)
        {
            var word = Nfd(SoundSystemIntentParsing.Text(edit, "word"), "word", label, ref changed);
            return (new EditTextNote(text, null, word, note, at), changed);
        }
        if (segment.ValueKind != JsonValueKind.Number || !segment.TryGetInt32(out var number) || number < 1)
            throw Refuse($"{label}: 'segment' must be a whole number from 1.");
        return (new EditTextNote(text, number, null, note, at), changed);
    }

    /// <summary>Converts to NFD.</summary>
    private static string Nfd(string text, string field, string label, ref bool changed)
    {
        if (string.IsNullOrWhiteSpace(text)) throw Refuse($"{label}: '{field}' must not be blank.");
        if (EdgeSpace(text) is { } edge) throw Refuse($"{label}: '{field}' has a space at the {edge}; remove it.");
        if (text.IsNormalized(NormalizationForm.FormD)) return text;
        changed = true;
        return text.Normalize(NormalizationForm.FormD);
    }

    private static ContractParseException Refuse(string message) => new($"'{ConstructName}': {message}");
}

/// <summary>
/// Stages one <c>texts/segment/setNotes</c> per segment named, replacing that segment's Notes with the one Note given.
/// Each operation remembers the Notes it started from, so a segment that changed meanwhile fails at Apply.
/// </summary>
public static class EditTextNotesComposer
{
    private const string ConstructName = "EditTextNotes";

    /// <summary>The kind the related object carries when the composer converted input to NFD.</summary>
    public const string NormalizedKind = "notes-normalized";

    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditTextNotesIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var mint = mintId ?? (() => CanonicalId.Mint());
        var tag = intent.AnalysisWritingSystem ?? cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var ws = cache.WritingSystemFactory.GetWsFromStr(tag);
        if (ws == 0 || !cache.ServiceLocator.WritingSystems.AnalysisWritingSystems.Any(system => system.Id == tag))
            throw Refuse($"'{tag}' is not an analysis writing system of this project.");
        var texts = new Dictionary<string, TextIndex>(StringComparer.Ordinal);
        var failedTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<Guid>();
        var operations = new List<OperationEnvelope>(intent.Edits.Count);
        var problems = new List<string>();
        for (var number = 1; number <= intent.Edits.Count; number++)
        {
            var edit = intent.Edits[number - 1];
            var label = $"edit {number}" + (edit.At is null ? string.Empty : $" ({edit.At})");
            try
            {
                if (failedTexts.TryGetValue(edit.Text, out var textProblem)) throw Refuse(textProblem);
                if (!texts.TryGetValue(edit.Text, out var index))
                {
                    try { texts[edit.Text] = index = new TextIndex(cache, edit.Text); }
                    catch (ContractParseException failure) { failedTexts[edit.Text] = Strip(failure.Message); throw; }
                }
                var segment = edit.Segment is { } n ? index.Segment(n) : index.SegmentOfWord(edit.Word!);
                if (!seen.Add(segment.Guid))
                    throw Refuse($"text '{edit.Text}' has two edits for the same segment; give each segment one Note.");
                var current = EditTextNotesHandler.Contents(cache, segment);
                var noteId = segment.NotesOS.Count > 0 ? CanonicalId.FromGuid(segment.NotesOS[0].Guid) : mint();
                operations.Add(new OperationEnvelope(mint(), EditTextNotesOperationKinds.Set,
                    target: CanonicalId.FromGuid(segment.Guid),
                    after: JsonSerializer.SerializeToElement(new { ws = tag, note = new { id = noteId.Value, text = edit.Note }, expected = current }),
                    extensions: JsonSerializer.SerializeToElement(new { trialWords = index.WordsOf(segment) }),
                    rationale: "Set the Note of an existing Text segment."));
            }
            catch (ContractParseException failure)
            {
                problems.Add($"{label}: {Strip(failure.Message)}");
            }
        }
        if (problems.Count > 0) throw Refuse(EditTextNotesIntentParser.Summarize(problems));
        return operations;
    }

    private static string Strip(string message) => message.StartsWith($"'{ConstructName}': ", StringComparison.Ordinal)
        ? message[($"'{ConstructName}': ").Length..] : message;

    private sealed class TextIndex
    {
        private readonly string _name;
        private readonly List<ISegment> _segments;
        private Dictionary<string, List<int>>? _words;

        public TextIndex(LcmCache cache, string nameOrId)
        {
            _name = nameOrId;
            var text = Find(cache, nameOrId);
            _segments = text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>().SelectMany(paragraph => paragraph.SegmentsOS).ToList() ?? [];
        }

        public string[] WordsOf(ISegment segment) => segment.AnalysesRS.Where(a => a.Wordform is not null)
            .SelectMany(a => a.Wordform.Form.AvailableWritingSystemIds.Select(ws => a.Wordform.Form.get_String(ws).Text))
            .Where(form => !string.IsNullOrEmpty(form)).Select(form => form!.Normalize(NormalizationForm.FormD))
            .Distinct(StringComparer.Ordinal).ToArray();

        public ISegment Segment(int number) => number <= _segments.Count ? _segments[number - 1]
            : throw Refuse($"text '{_name}' has {_segments.Count} segments; there is no segment {number}.");

        public ISegment SegmentOfWord(string word)
        {
            _words ??= BuildWords();
            if (!_words.TryGetValue(word, out var numbers)) throw Refuse($"text '{_name}' has no word '{word}'.");
            return numbers.Count == 1 ? _segments[numbers[0] - 1]
                : throw Refuse($"word '{word}' is in {numbers.Count} segments of text '{_name}' ({string.Join(", ", numbers.Take(8))}); name the segment number instead.");
        }

        private Dictionary<string, List<int>> BuildWords()
        {
            var words = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (var index = 0; index < _segments.Count; index++)
                foreach (var analysis in _segments[index].AnalysesRS)
                {
                    if (analysis.Wordform is not { } wordform) continue;
                    foreach (var ws in wordform.Form.AvailableWritingSystemIds)
                    {
                        var form = wordform.Form.get_String(ws).Text?.Normalize(NormalizationForm.FormD);
                        if (string.IsNullOrEmpty(form)) continue;
                        if (!words.TryGetValue(form, out var numbers)) words[form] = numbers = [];
                        if (numbers.Count == 0 || numbers[^1] != index + 1) numbers.Add(index + 1);
                    }
                }
            return words;
        }

        private static IText Find(LcmCache cache, string nameOrId)
        {
            var repository = cache.ServiceLocator.GetInstance<ITextRepository>();
            if (CanonicalId.TryParse(nameOrId, out var id) && repository.TryGetObject(id.ToGuid(), out var byId)) return byId;
            var matches = repository.AllInstances().Where(text => text.Name.AvailableWritingSystemIds.Any(ws =>
                text.Name.get_String(ws).Text?.Normalize(NormalizationForm.FormD) == nameOrId)).ToArray();
            return matches.Length switch
            {
                1 => matches[0],
                0 => throw Refuse($"there is no text named '{nameOrId}'."),
                _ => throw Refuse($"{matches.Length} texts are named '{nameOrId}'; use the text's id."),
            };
        }
    }

    private static ContractParseException Refuse(string message) => new($"'{ConstructName}': {message}");
}
