using System.Text.Json;

namespace SIL.Motif.Commands.Screen;

/// <summary>The rows <c>pangloss screen</c> wrote are not the <c>pangloss.screen-row</c> version 1 Motif reads.</summary>
public sealed class ScreenRowException(string message) : Exception(message);

/// <summary>
/// Reads the <c>pangloss.screen-row</c> version 1 JSONL a screening PanGloss streams, per the consumer contract on PanGloss #635:
/// <c>index</c> (0-based input line), <c>wordform</c> (echoed exactly), <c>outcome</c> (yes, no or undecided), <c>reason</c> (undecided only),
/// <c>segmentations</c> (yes only: one list of morpheme signatures per candidate segmentation), and <c>segmentationsTotal</c> with
/// <c>segmentationsTruncated</c> when a per-word cap cut the list. Rows may come back in any order. Nothing calls <c>pangloss screen</c> yet.
/// </summary>
public static class PanGlossScreenRows
{
    /// <summary>The schema id the rows carry.</summary>
    public const string SchemaId = Producer + ".screen-row";

    private const string Producer = "pangloss";

    /// <summary>The schema version the rows carry.</summary>
    public const int SchemaVersion = 1;

    /// <summary>The reason given to a word the screen wrote no row for.</summary>
    public const string NoRowReason = "no-row";

    /// <summary>
    /// Reads the rows for <paramref name="words"/>, the word list that was sent in order, and returns one row per word by index. A
    /// word with no row is undecided with the reason <see cref="NoRowReason"/>, never no.
    /// </summary>
    public static IReadOnlyList<ScreenRow> Read(IEnumerable<string> lines, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(words);
        var read = new ScreenRow?[words.Count];
        var number = 0;
        foreach (var line in lines)
        {
            number++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var row = ReadRow(document.RootElement, words);
                if (read[row.Index] is not null) throw new ScreenRowException($"index {row.Index} appears twice");
                read[row.Index] = row;
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ScreenRowException)
            {
                throw new ScreenRowException($"line {number} of the screen rows is malformed ({exception.Message}).");
            }
        }
        var all = new ScreenRow[words.Count];
        for (var at = 0; at < all.Length; at++)
            all[at] = read[at] ?? new ScreenRow(at, words[at], ScreenOutcomes.Undecided, NoRowReason, []);
        return all;
    }

    private static JsonElement Need(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) ? value : throw new ScreenRowException($"{name} is missing");

    private static ScreenRow ReadRow(JsonElement row, IReadOnlyList<string> words)
    {
        if (row.ValueKind != JsonValueKind.Object) throw new ScreenRowException("a row is not an object");
        if (row.TryGetProperty("schema", out var schema) && schema.GetString() != SchemaId)
            throw new ScreenRowException($"its schema is not {SchemaId}");
        if (row.TryGetProperty("schemaVersion", out var version) && (version.ValueKind != JsonValueKind.Number || version.GetInt32() != SchemaVersion))
            throw new ScreenRowException($"its schema version is not {SchemaVersion}");
        var index = Need(row, "index").GetInt32();
        if (index < 0 || index >= words.Count) throw new ScreenRowException($"index {index} is outside the {words.Count} words sent");
        var word = Need(row, "wordform").GetString() ?? throw new ScreenRowException("wordform is null");
        if (!string.Equals(word, words[index], StringComparison.Ordinal))
            throw new ScreenRowException($"index {index} echoes '{word}' but the word sent was '{words[index]}'");
        var outcome = Need(row, "outcome").GetString();
        if (!ScreenOutcomes.IsKnown(outcome)) throw new ScreenRowException($"outcome '{outcome}' is not yes, no or undecided");
        string? reason = row.TryGetProperty("reason", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;
        if (outcome == ScreenOutcomes.Undecided && string.IsNullOrWhiteSpace(reason))
            throw new ScreenRowException($"index {index} is undecided with no reason");
        if (outcome != ScreenOutcomes.Undecided) reason = null;
        var segmentations = new List<ScreenSegmentation>();
        if (outcome == ScreenOutcomes.Yes && row.TryGetProperty("segmentations", out var listed) && listed.ValueKind == JsonValueKind.Array)
            foreach (var set in listed.EnumerateArray())
                segmentations.Add(new ScreenSegmentation([.. set.EnumerateArray().Select(Signature)]));
        int? total = row.TryGetProperty("segmentationsTotal", out var totalValue) && totalValue.ValueKind == JsonValueKind.Number
            ? totalValue.GetInt32() : null;
        var truncated = row.TryGetProperty("segmentationsTruncated", out var cut) && cut.ValueKind == JsonValueKind.True;
        return new ScreenRow(index, word, outcome!, reason, segmentations, total, truncated);
    }

    // A signature is a string, or an object kept as its JSON text.
    private static string Signature(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText();
}
