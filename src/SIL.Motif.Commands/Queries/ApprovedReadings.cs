using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>One approved reading expectation from an oracle file or the project's approved analyses.</summary>
/// <param name="Display">How the expectation is shown in <c>kept</c> and <c>missing</c> (the file's <c>gloss</c> or its <c>key</c>).</param>
/// <param name="Key">The normalized <see cref="ApprovedAnalysisKey"/> when the entry identifies a reading by morpheme ids rather than by gloss.</param>
internal sealed record ApprovedExpectedReading(string Display, string? Key = null);

/// <summary>
/// Reads the file <c>--approved</c> names, the oracle format: JSONL, one <c>{"type": "&lt;word&gt;", "readings": [{"gloss": "...", "key": "...", "class": "correct"}, ...]}</c>
/// per line. A reading is approved when its <c>class</c> is <c>correct</c>; every other class (wrong, junk, missing) and every other key is ignored.
/// A correct reading may supply an explicit <c>key</c> (<see cref="ApprovedAnalysisKey"/>: <c>form|msa|inflType</c> joined by <c> + </c>, GUIDs or canonical ids)
/// so matching ignores glosses and senses entirely; without <c>key</c>, <c>gloss</c> is required and matches against any sense (including sub-senses) of each morph.
/// A word with no correct reading is not an approved word and is left out of the comparison.
/// </summary>
internal static class ApprovedReadingsFile
{
    /// <summary>What the file holds: each word with an approved reading and its approved gloss strings, and how many words had none.</summary>
    /// <param name="Words">Each approved word and the display strings of the readings approved for it.</param>
    /// <param name="WordsWithoutApprovedReading">How many words the source held with no approved reading.</param>
    /// <param name="Render">How a produced reading is written to be compared with <paramref name="Words"/>; null means the file's key/gloss matching.</param>
    /// <param name="Entries">Each approved word and its parsed expectations (display string and optional identity key); null falls back to <paramref name="Words"/>.</param>
    public sealed record Content(IReadOnlyDictionary<string, IReadOnlyList<string>> Words, int WordsWithoutApprovedReading,
        Func<WordReading, string>? Render = null, IReadOnlyDictionary<string, IReadOnlyList<ApprovedExpectedReading>>? Entries = null);

    /// <summary>Reads the file; words are keyed as the corpus spells them.</summary>
    public static Content Read(string path, bool foldCase)
    {
        string[] lines;
        try { lines = File.ReadAllLines(path, Encoding.UTF8); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        { throw Refuse($"The approved-readings file '{path}' cannot be read: {exception.Message}", 0); }
        var words = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var entries = new Dictionary<string, IReadOnlyList<ApprovedExpectedReading>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var without = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            if (string.IsNullOrWhiteSpace(lines[index])) continue;
            var number = index + 1;
            JsonDocument document;
            try { document = JsonDocument.Parse(lines[index]); }
            catch (JsonException exception) { throw Refuse($"Line {number} of '{path}' is not JSON: {exception.Message}", number); }
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(typeValue.GetString()) || !root.TryGetProperty("readings", out var readingsValue) || readingsValue.ValueKind != JsonValueKind.Array)
                    throw Refuse($"Line {number} of '{path}' is not {{\"type\": \"<word>\", \"readings\": [{{\"gloss\": \"<reading>\", \"class\": \"correct\"}}, ...]}}.", number);
                var word = typeValue.GetString()!.Trim().Normalize(NormalizationForm.FormC);
                if (foldCase) word = word.ToLowerInvariant();
                var approved = new List<ApprovedExpectedReading>();
                foreach (var item in readingsValue.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("class", out var classValue) || classValue.ValueKind != JsonValueKind.String)
                        throw Refuse($"Line {number} of '{path}' has a reading that is not {{\"gloss\": \"<reading>\", \"class\": \"<class>\"}}: {item.GetRawText()}", number);
                    if (!string.Equals(classValue.GetString(), "correct", StringComparison.Ordinal)) continue;
                    string? rawKey = null;
                    string? normalizedKey = null;
                    if (item.TryGetProperty("key", out var keyValue) && keyValue.ValueKind != JsonValueKind.Null)
                    {
                        if (keyValue.ValueKind != JsonValueKind.String ||
                            !ApprovedAnalysisKey.TryNormalize((rawKey = keyValue.GetString()!.Trim()), out var normalized))
                            throw Refuse($"Line {number} of '{path}' has a correct reading with an invalid key: {item.GetRawText()}", number);
                        normalizedKey = normalized;
                    }
                    string? gloss = null;
                    if (item.TryGetProperty("gloss", out var glossValue))
                    {
                        if (glossValue.ValueKind == JsonValueKind.String)
                            gloss = glossValue.GetString()!.Trim().Normalize(NormalizationForm.FormC);
                        else if (normalizedKey is null || glossValue.ValueKind != JsonValueKind.Null)
                            throw Refuse($"Line {number} of '{path}' has a correct reading without a string gloss: {item.GetRawText()}", number);
                    }
                    else if (normalizedKey is null)
                    {
                        throw Refuse($"Line {number} of '{path}' has a correct reading without a string gloss: {item.GetRawText()}", number);
                    }
                    var display = !string.IsNullOrEmpty(gloss) ? gloss : rawKey;
                    if (string.IsNullOrEmpty(display)) continue;
                    var duplicate = normalizedKey is not null
                        ? approved.Any(existing => existing.Key == normalizedKey)
                        : approved.Any(existing => existing.Key is null && existing.Display == display);
                    if (!duplicate) approved.Add(new ApprovedExpectedReading(display, normalizedKey));
                }
                if (!seen.Add(word)) throw Refuse($"Line {number} of '{path}' repeats the word '{word}'.", number);
                if (approved.Count == 0) without++;
                else
                {
                    entries.Add(word, approved);
                    words.Add(word, [.. approved.Select(item => item.Display)]);
                }
            }
        }
        if (entries.Count == 0) throw Refuse($"The approved-readings file '{path}' holds no word with a reading whose class is correct.", 0);
        return new Content(words, without, Entries: entries);
    }

    private static QueryRefusalException Refuse(string message, int line) =>
        new(new Refusal(RefusalCodes.QueryApprovedInvalid, FailureReason.InvalidArgument, message,
            line > 0 ? new Dictionary<string, string>(StringComparer.Ordinal) { ["line"] = line.ToString(CultureInfo.InvariantCulture) } : null));
}

/// <summary>Compares approved readings with the readings of the corpus parse in one pass over the approved words.</summary>
internal static class ApprovedReadingsComparison
{
    private const string MorphSeparator = " + ";

    /// <summary>A reading as the oracle file writes its gloss: each morph as <c>text/gloss</c> (text alone when the project gives no gloss), joined by <c> + </c>.</summary>
    internal static string Render(WordReading reading) =>
        string.Join(MorphSeparator, reading.Morphs.Select(MorphSeqSupport.Label)).Normalize(NormalizationForm.FormC);

    /// <summary>Compares each approved word with its readings in <paramref name="readings"/>.</summary>
    public static ApprovedReport Compare(ApprovedReadingsFile.Content content, CorpusWordList corpus, IReadingSource readings, bool complete)
    {
        var entries = content.Entries ?? content.Words.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<ApprovedExpectedReading>)[.. pair.Value.Select(display => new ApprovedExpectedReading(display))],
            StringComparer.Ordinal);
        var render = content.Render ?? Render;
        var rows = new List<ApprovedWord>();
        foreach (var (word, expected) in entries)
        {
            var inCorpus = corpus.TryGet(word, out var entry);
            var produced = inCorpus ? readings.Get(word) : null;
            var producedReadings = produced?.Readings ?? [];
            var matchedProduced = new bool[producedReadings.Count];
            var kept = new List<string>();
            var missing = new List<string>();
            foreach (var item in expected)
            {
                var found = false;
                for (var i = 0; i < producedReadings.Count; i++)
                {
                    if (!Matches(item, producedReadings[i], content.Render)) continue;
                    found = true;
                    matchedProduced[i] = true;
                }
                (found ? kept : missing).Add(item.Display);
            }
            var extra = producedReadings
                .Where((_, i) => !matchedProduced[i])
                .Select(render)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            var state = inCorpus ? produced?.State ?? ReadingStates.Failed : "absent";
            var incomplete = ReadingStates.MayBeIncomplete(state);
            rows.Add(new ApprovedWord(word, inCorpus ? entry!.Tokens : 0, inCorpus, state, kept, missing, extra,
                incomplete ? null : missing.Count == 0, incomplete ? null : extra.Length == 0));
        }
        rows = [.. rows.OrderByDescending(row => row.Tokens).ThenBy(row => row.Word, StringComparer.Ordinal)];
        var tokens = rows.Sum(row => row.Tokens);
        var allKept = rows.Where(row => row.AllApprovedKept == true).Sum(row => row.Tokens);
        var clean = rows.Where(row => row.AllApprovedKept == true && row.NoExtras == true).Sum(row => row.Tokens);
        var withExtras = rows.Where(row => row.AllApprovedKept == true && CompetingParse.Gains(0, row.Extra.Count)).ToArray();
        var incompleteRows = rows.Where(row => row.AllApprovedKept is null).ToArray();
        var inCorpusWords = rows.Count(row => row.InCorpus);
        double? Share(long part) => tokens == 0 ? null : (double)part / tokens;
        return new ApprovedReport(complete, new ApprovedTotals(rows.Count, inCorpusWords, rows.Count - inCorpusWords, content.WordsWithoutApprovedReading, entries.Values.Sum(list => list.Count),
            rows.Sum(row => row.Kept.Count), rows.Where(row => row.AllApprovedKept is not null).Sum(row => row.Missing.Count), rows.Where(row => row.AllApprovedKept is not null).Sum(row => row.Extra.Count),
            incompleteRows.Length, incompleteRows.Sum(row => row.Tokens), tokens, allKept, clean,
            Share(clean), Share(allKept), withExtras.Length, withExtras.Sum(row => row.Tokens)), rows);
    }

    private static bool Matches(ApprovedExpectedReading expected, WordReading reading, Func<WordReading, string>? customRender)
    {
        if (customRender is not null)
            return string.Equals(customRender(reading), expected.Display, StringComparison.Ordinal);
        if (expected.Key is { } expectedKey)
            return string.Equals(ApprovedAnalysisKey.Of(reading), expectedKey, StringComparison.Ordinal);
        return MatchesGloss(expected.Display, reading);
    }

    private static bool MatchesGloss(string expectedGloss, WordReading reading)
    {
        if (string.Equals(Render(reading), expectedGloss, StringComparison.Ordinal)) return true;
        var tokens = expectedGloss.Split(MorphSeparator);
        if (tokens.Length != reading.Morphs.Count) return false;
        for (var i = 0; i < tokens.Length; i++)
            if (!MorphMatches(tokens[i], reading.Morphs[i])) return false;
        return true;
    }

    private static bool MorphMatches(string token, ReadingMorph morph)
    {
        var morphText = (morph.Text.Length > 0 ? morph.Text : morph.Msa.Length >= 8 ? morph.Msa[..8] : morph.Msa)
            .Normalize(NormalizationForm.FormC);
        var slash = token.IndexOf('/');
        if (slash < 0)
            return string.Equals(morphText, token, StringComparison.Ordinal) &&
                morph.Lexicon?.GlossLabel is not { Length: > 0 };
        var text = token[..slash];
        if (!string.Equals(morphText, text, StringComparison.Ordinal)) return false;
        var gloss = StripSenseCount(token[(slash + 1)..]);
        if (gloss.Length == 0)
            return morph.Lexicon?.GlossLabel is not { Length: > 0 };
        if (morph.Lexicon is not { Found: true, Senses: { Count: > 0 } senses }) return false;
        if (morph.Lexicon.GlossWritingSystem is { } ws)
            return senses.Any(sense => string.Equals(NormalizeGloss(sense.GlossIn(ws)), gloss, StringComparison.Ordinal));
        return senses.Any(sense => sense.Glosses.Values.Any(value => string.Equals(NormalizeGloss(value), gloss, StringComparison.Ordinal)));
    }

    private static string? NormalizeGloss(string? value) =>
        value?.Trim().Normalize(NormalizationForm.FormC);

    private static string StripSenseCount(string gloss)
    {
        if (!gloss.EndsWith(')')) return gloss;
        var open = gloss.LastIndexOf("(+" , StringComparison.Ordinal);
        if (open < 0) return gloss;
        var digits = gloss.AsSpan(open + 2, gloss.Length - open - 3);
        if (digits.IsEmpty) return gloss;
        foreach (var ch in digits)
            if (ch is < '0' or > '9') return gloss;
        return gloss[..open];
    }
}
