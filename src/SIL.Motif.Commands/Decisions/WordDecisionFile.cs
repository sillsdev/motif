using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Decisions;

/// <summary>One line of a decisions file: a decision, a row about something else, or a problem.</summary>
internal sealed record WordDecisionLine(int Line, string Word, MotifDecision? Decision = null, string? Source = null,
    string? Problem = null, bool NotADecision = false);

/// <summary>The decisions file: UTF-8 JSONL, one decision a line.</summary>
internal static class WordDecisionFile
{
    public const int MaxRows = 50_000;
    public const long MaxBytes = 20L * 1024 * 1024;
    public const string Person = "person";
    public const string Agent = "agent";

    // Rows a lane's ledger may hold that say nothing Motif writes into FieldWorks.
    private static readonly string[] OtherKinds = ["name", "loan", "doubtful", "duplicate", "sense"];

    private static readonly string[] Fields =
    [
        "kind", "word", "by", "when", "reading", "sentence", "occurrence", "picked", "place", "intended", "reason",
        "id", "source",
    ];

    private sealed record Row(string? Kind, string? Word, string? By, string? When, IReadOnlyList<Morph>? Reading,
        string? Sentence, int? Occurrence, bool? Picked, string? Place, string? Intended, string? Reason, string? Id,
        string? Source);

    public sealed record Morph(string? Form, string? Msa, string? InflType = null, string? Guessed = null);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>One line of an exported file.</summary>
    public static string Write(string kind, string word, string by, string when, IReadOnlyList<Morph>? reading,
        string? intended, string? reason, SourceSentence? picked = null) => JsonSerializer.Serialize(
        new Row(kind, word, by, when, reading, picked?.Text, null, picked is null ? null : true, picked?.Place,
            intended, reason, null, picked?.Source), Options);

    public static (IReadOnlyList<WordDecisionLine>? Lines, string? Problem, bool TooLarge) Read(string path)
    {
        var cap = $"The file '{path}' is over the cap of {MaxRows:N0} rows or {MaxBytes / (1024 * 1024)} MB; " +
            "split it and run each part.";
        var lines = new List<WordDecisionLine>();
        try
        {
            if (new FileInfo(path).Length > MaxBytes) return (null, cap, true);
            using var reader = new StreamReader(path, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var number = 0;
            while (reader.ReadLine() is { } text)
            {
                number++;
                if (text.Trim().Length == 0) continue;
                if (lines.Count == MaxRows) return (null, cap, true);
                lines.Add(Parse(number, text));
            }
        }
        catch (DecoderFallbackException)
        {
            return (null, $"The file '{path}' is not valid UTF-8.", false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return (null, $"The file '{path}' could not be read: {exception.Message}", false);
        }
        return lines.Count == 0 ? (null, $"The file '{path}' is empty.", false) : (lines, null, false);
    }

    private static WordDecisionLine Parse(int line, string text)
    {
        Row row;
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return new(line, "", Problem: "the line is not a JSON object");
            var word = document.RootElement.TryGetProperty("word", out var named) && named.ValueKind == JsonValueKind.String
                ? named.GetString()! : "";
            // Another ledger's row about a name carries its own fields.
            if (document.RootElement.TryGetProperty("kind", out var kindOf) && kindOf.ValueKind == JsonValueKind.String &&
                OtherKinds.Contains(kindOf.GetString(), StringComparer.Ordinal))
                return new(line, word, NotADecision: true);
            var unknown = document.RootElement.EnumerateObject()
                .FirstOrDefault(property => !Fields.Contains(property.Name, StringComparer.Ordinal));
            if (unknown.Value.ValueKind != JsonValueKind.Undefined)
                return new(line, word, Problem: $"the field '{unknown.Name}' is not one of {string.Join(", ", Fields)}");
            row = document.RootElement.Deserialize<Row>(Options)!;
        }
        catch (JsonException exception)
        {
            return new(line, "", Problem: exception.Path is { Length: > 1 } at
                ? $"the value at {at} has the wrong type"
                : "the line is not valid JSON");
        }

        var said = row.Word?.Trim() ?? "";
        WordDecisionLine Bad(string problem) => new(line, said, Source: row.Source, Problem: problem);
        if (said.Length == 0) return Bad("it names no word");
        if (row.Kind is null || MotifTags.OfSlug(row.Kind) is not { } kind) return Bad($"'{row.Kind}' is not a kind");
        if (row.By is not (Person or Agent)) return Bad("'by' must be \"agent\" or \"person\"");
        if (Time(row.When) is not { } when) return Bad("'when' must be an ISO-8601 time with Z or an offset");
        if (row.Occurrence < 0) return Bad("'occurrence' counts from 0");
        ParseAnalysis? reading = null;
        if (row.Reading is { Count: > 0 } morphs)
        {
            var read = new List<ParseMorph>();
            foreach (var morph in morphs)
            {
                if (morph is null || !Guid(morph.Form, out var form) || !Guid(morph.Msa, out var msa) ||
                    !Guid(morph.InflType, out var inflType)) return Bad("a morph of its reading has a malformed id");
                read.Add(new(form, msa, inflType, morph.Guessed));
            }
            reading = new(read);
        }
        if (kind is MotifTagKind.RightReading or MotifTagKind.WrongReading && reading is null)
            return Bad("a right or wrong reading needs its \"reading\"");
        var by = row.By == Agent;
        var key = row.Id is { Length: > 0 } id ? id : Key(row.Kind, said, reading, row.Intended, row.By, when);
        return new(line, said, new MotifDecision(key, said, kind, by, when, Blank(row.Sentence), row.Occurrence ?? 0,
            reading, Blank(row.Intended), Blank(row.Reason), Blank(row.Place), row.Picked == true), Blank(row.Source));
    }

    // The sentence, the place and the reason stay out, so a decision given one later is not written twice.
    private static string Key(string kind, string word, ParseAnalysis? reading, string? intended, string by,
        DateTimeOffset when) => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new[]
        {
            kind, DecisionStanding.Clean(word), reading is null ? null : DecisionStanding.Morphs(reading),
            Blank(intended) is { } form ? DecisionStanding.Clean(form) : null, by, DecisionStanding.Time(when),
        })))).ToLowerInvariant();

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static DateTimeOffset? Time(string? text) =>
        text is not null && text.IndexOf('T') is var at && at > 0 &&
        (text.EndsWith('Z') || text.IndexOfAny(['+', '-'], at) > 0) &&
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
            ? when.ToUniversalTime() : null;

    // A canonical id or a GUID, as the GUID text the composer reads.
    internal static bool Guid(string? text, out string? guid)
    {
        guid = null;
        if (text is null) return true;
        if (CanonicalId.TryParse(text, out var id)) guid = id.ToGuid().ToString("D");
        else if (System.Guid.TryParse(text, out var parsed)) guid = parsed.ToString("D");
        return guid is not null;
    }
}
