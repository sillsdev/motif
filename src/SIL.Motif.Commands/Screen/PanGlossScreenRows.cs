using System.Text.Json;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Screen;

/// <summary>The rows <c>pangloss screen</c> wrote are not the <c>screen-row</c> rows Motif reads.</summary>
public sealed class ScreenRowException(string message) : Exception(message);

/// <summary>One row of a marked screen: the FST's own answer, and the answer for each query.</summary>
/// <param name="Index">The 0-based line of the word list the row answers.</param>
/// <param name="Word">The word as it was sent.</param>
/// <param name="Outcome">yes, no or undecided, the FST's answer for the word.</param>
/// <param name="Reason">The reason code of an undecided or a shape.invalid no.</param>
/// <param name="Affected">maybe if any query is maybe, else undecided if any is, else no.</param>
/// <param name="Uses">The names of the queries that are maybe.</param>
/// <param name="QueryReason">The first, in ordinal order, of the reason codes of the row's undecided
/// queries; null when it has none. A merged answer reads no other.</param>
/// <param name="UnsegmentableAt">The scalar-value and byte offset where shape.invalid segmentation failed, when emitted.</param>
public sealed record PanGlossScreenRow(int Index, string Word, string Outcome, string? Reason, string Affected,
    IReadOnlyList<string> Uses, string? QueryReason, UnsegmentablePosition? UnsegmentableAt = null);

/// <summary>
/// Reads the <c>screen-row</c> JSONL <c>pangloss screen --query</c> streams: <c>index</c> (0-based input line), <c>wordform</c> (echoed exactly),
/// <c>outcome</c>, <c>reason</c>, and for a query run <c>affected</c>, <c>uses</c> and <c>queryReasons</c>. Rows may come back in any order.
/// </summary>
public static class PanGlossScreenRows
{
    /// <summary>The <c>type</c> every row carries.</summary>
    public const string RowType = "screen-row";

    /// <summary>The reason given to a word the screen wrote no row for.</summary>
    public const string NoRowReason = "no-row";

    /// <summary>The reason of a row whose word the plain screen was not asked about, because every query answers no: its outcome says
    /// nothing about whether the grammar accepts the word.</summary>
    public const string NotAskedReason = "screen.not-asked";

    /// <summary>
    /// Reads the rows for <paramref name="words"/>, the word list that was sent in order, and returns one row per word by index. A
    /// word with no row is undecided with the reason <see cref="NoRowReason"/>, never no.
    /// </summary>
    public static IReadOnlyList<PanGlossScreenRow> Read(IEnumerable<string> lines, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(words);
        var read = new PanGlossScreenRow?[words.Count];
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var number = 0;
        foreach (var line in lines)
        {
            number++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var row = ReadRow(document.RootElement, words, names);
                if (read[row.Index] is not null) throw new ScreenRowException($"index {row.Index} appears twice");
                read[row.Index] = row;
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ScreenRowException)
            {
                throw new ScreenRowException($"line {number} of the screen rows is malformed ({exception.Message}).");
            }
        }
        var all = new PanGlossScreenRow[words.Count];
        for (var at = 0; at < all.Length; at++)
            all[at] = read[at] ?? new PanGlossScreenRow(at, words[at], ScreenOutcomes.Undecided, NoRowReason, ScreenOutcomes.Undecided, [], null);
        return all;
    }

    // One string per query name or reason code, not one per word that uses it.
    private static string Intern(Dictionary<string, string> names, string name) =>
        names.TryGetValue(name, out var known) ? known : names[name] = name;

    private static JsonElement Need(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) ? value : throw new ScreenRowException($"{name} is missing");

    private static PanGlossScreenRow ReadRow(JsonElement row, IReadOnlyList<string> words, Dictionary<string, string> names)
    {
        if (row.ValueKind != JsonValueKind.Object) throw new ScreenRowException("a row is not an object");
        if (Need(row, "type").GetString() != RowType) throw new ScreenRowException($"its type is not {RowType}");
        var index = Need(row, "index").GetInt32();
        if (index < 0 || index >= words.Count) throw new ScreenRowException($"index {index} is outside the {words.Count} words sent");
        var echoed = Need(row, "wordform").GetString() ?? throw new ScreenRowException("wordform is null");
        if (!string.Equals(echoed, words[index], StringComparison.Ordinal))
            throw new ScreenRowException($"index {index} echoes '{echoed}' but the word sent was '{words[index]}'");
        var word = words[index];
        var outcome = Need(row, "outcome").GetString();
        if (!ScreenOutcomes.IsKnown(outcome)) throw new ScreenRowException($"outcome '{outcome}' is not yes, no or undecided");
        outcome = Intern(names, outcome!);
        var reason = row.TryGetProperty("reason", out var named) && named.ValueKind == JsonValueKind.String ? Intern(names, named.GetString()!) : null;
        if (outcome == ScreenOutcomes.Undecided && string.IsNullOrWhiteSpace(reason))
            throw new ScreenRowException($"index {index} is undecided with no reason");
        var affected = row.TryGetProperty("affected", out var marked) && marked.ValueKind == JsonValueKind.String ? Intern(names, marked.GetString()!) : MarkedAnswers.Undecided;
        if (affected is not (MarkedAnswers.Maybe or MarkedAnswers.No or MarkedAnswers.Undecided))
            throw new ScreenRowException($"affected '{affected}' is not maybe, no or undecided");
        var uses = row.TryGetProperty("uses", out var used) && used.ValueKind == JsonValueKind.Array
            ? used.EnumerateArray().Select(item => Intern(names, item.GetString() ?? throw new ScreenRowException("uses holds a null"))).ToArray() : [];
        // Fold as it streams: only the first reason is kept.
        string? queryReason = null;
        if (row.TryGetProperty("queryReasons", out var because) && because.ValueKind == JsonValueKind.Object)
            foreach (var property in because.EnumerateObject())
            {
                var value = property.Value.GetString() ?? "";
                if (queryReason is null || string.CompareOrdinal(value, queryReason) < 0) queryReason = value;
            }
        if (queryReason is not null) queryReason = Intern(names, queryReason);
        UnsegmentablePosition? unsegmentableAt = null;
        if (row.TryGetProperty("unsegmentableAt", out var at) && at.ValueKind == JsonValueKind.Object)
        {
            var charIndex = Need(at, "charIndex").GetInt32();
            var offset = Need(at, "offset").GetInt32();
            if (charIndex < 0 || offset < 0)
                throw new ScreenRowException("unsegmentableAt indices must be non-negative");
            unsegmentableAt = new UnsegmentablePosition(charIndex, offset);
        }
        return new PanGlossScreenRow(index, word, outcome, reason, affected, uses, queryReason, unsegmentableAt);
    }
}

/// <summary>The three answers a marked screen gives for a word and a query.</summary>
public static class MarkedAnswers
{
    /// <summary>Some HermitCrab analysis may use an object of the query.</summary>
    public const string Maybe = "maybe";

    /// <summary>No analysis uses one.</summary>
    public const string No = "no";

    /// <summary>The engine could prove neither.</summary>
    public const string Undecided = "undecided";
}
