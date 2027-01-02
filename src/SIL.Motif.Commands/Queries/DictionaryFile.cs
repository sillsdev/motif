using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Streams a user-supplied dictionary file (TSV or JSONL) in place without copying it into the Motif store.
/// Duplicate headwords (by <see cref="WordTypeKey.Of"/>) join distinct meanings in file order with <c>"; "</c>.
/// </summary>
internal sealed class DictionaryFile
{
    private const string NextExample = "Provide a UTF-8 TSV (headword<TAB>meaning) or JSONL ({\"headword\":\"...\",\"meaning\":\"...\"}) file with at least one entry.";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly Dictionary<string, string> _meanings;

    private DictionaryFile(Dictionary<string, string> meanings) => _meanings = meanings;

    /// <summary>The number of distinct headwords loaded.</summary>
    public int Count => _meanings.Count;

    /// <summary>Reads and validates a TSV or JSONL dictionary file from <paramref name="path"/>.</summary>
    public static DictionaryFile Read(string path)
    {
        var isJsonl = path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        var entries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var lineNumber = 0;
        var sawDataOrHeader = false;
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (isJsonl)
                {
                    var (headword, meaning) = ParseJsonlLine(path, lineNumber, line);
                    Add(entries, headword, meaning);
                    sawDataOrHeader = true;
                }
                else
                {
                    if (line.StartsWith('#')) continue;
                    if (!sawDataOrHeader && IsHeaderLine(line))
                    {
                        sawDataOrHeader = true;
                        continue;
                    }
                    sawDataOrHeader = true;
                    var (headword, meaning) = ParseTsvLine(path, lineNumber, line);
                    Add(entries, headword, meaning);
                }
            }
        }
        catch (QueryRefusalException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or DecoderFallbackException)
        {
            throw Refuse($"The dictionary file '{path}' cannot be read: {exception.Message}", lineNumber);
        }
        if (entries.Count == 0)
            throw Refuse($"The dictionary file '{path}' contains no entries.", 0);
        var joined = entries.ToDictionary(pair => pair.Key, pair => string.Join("; ", pair.Value), StringComparer.Ordinal);
        return new DictionaryFile(joined);
    }

    /// <summary>Looks up <paramref name="word"/> by exact NFD key first, then via <paramref name="lowercaseOf"/> when provided.</summary>
    public string? Lookup(string word, Func<string, string?>? lowercaseOf)
    {
        if (_meanings.TryGetValue(WordTypeKey.Of(word), out var exact)) return exact;
        if (lowercaseOf?.Invoke(word) is { } lower && _meanings.TryGetValue(WordTypeKey.Of(lower), out var folded)) return folded;
        return null;
    }

    private static bool IsHeaderLine(string line) =>
        string.Equals(line, "headword\tmeaning", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(line, "word\tgloss", StringComparison.OrdinalIgnoreCase);

    private static (string Headword, string Meaning) ParseTsvLine(string path, int lineNumber, string line)
    {
        var firstTab = line.IndexOf('\t');
        if (firstTab < 0)
            throw Refuse($"Line {lineNumber} of '{path}' must be headword<TAB>meaning.", lineNumber);
        var headword = line[..firstTab].Trim();
        var rest = line[(firstTab + 1)..];
        var secondTab = rest.IndexOf('\t');
        var meaning = (secondTab < 0 ? rest : rest[..secondTab]).Trim();
        if (headword.Length == 0 || meaning.Length == 0)
            throw Refuse($"Line {lineNumber} of '{path}' has a blank headword or meaning.", lineNumber);
        return (headword, meaning);
    }

    private static (string Headword, string Meaning) ParseJsonlLine(string path, int lineNumber, string line)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(line); }
        catch (JsonException exception) { throw Refuse($"Line {lineNumber} of '{path}' is not valid JSON: {exception.Message}", lineNumber); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("headword", out var headwordNode) || headwordNode.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("meaning", out var meaningNode) || meaningNode.ValueKind != JsonValueKind.String)
                throw Refuse($"Line {lineNumber} of '{path}' must be {{\"headword\": \"<word>\", \"meaning\": \"<text>\"}}.", lineNumber);
            var headword = headwordNode.GetString()!.Trim();
            var meaning = meaningNode.GetString()!.Trim();
            if (headword.Length == 0 || meaning.Length == 0)
                throw Refuse($"Line {lineNumber} of '{path}' has a blank headword or meaning.", lineNumber);
            return (headword, meaning);
        }
    }

    private static void Add(Dictionary<string, List<string>> entries, string headword, string meaning)
    {
        var key = WordTypeKey.Of(headword);
        var nfcMeaning = OutputText.Nfc(meaning);
        if (!entries.TryGetValue(key, out var list)) entries[key] = list = [];
        if (!list.Contains(nfcMeaning, StringComparer.Ordinal)) list.Add(nfcMeaning);
    }

    private static QueryRefusalException Refuse(string message, int line)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["next"] = NextExample };
        if (line > 0) facts["line"] = line.ToString(CultureInfo.InvariantCulture);
        return new QueryRefusalException(new Refusal(RefusalCodes.QueryDictionaryInvalid, FailureReason.InvalidArgument, message, facts));
    }
}
