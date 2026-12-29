using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Assess;

/// <summary>A finite cap on how many words a run parses, or an explicit request to parse every word (<c>all</c>).</summary>
[JsonConverter(typeof(MaxWordsLimitJsonConverter))]
public sealed record MaxWordsLimit
{
    /// <summary>The default limit when neither the command nor <c>[parser] max-words</c> names one.</summary>
    public const int DefaultCount = 1000;

    /// <summary>Creates a limit of <paramref name="count"/> words, or unlimited when <see langword="null"/>.</summary>
    public MaxWordsLimit(int? count)
    {
        if (count is <= 0)
            throw new ArgumentOutOfRangeException(nameof(count), "A finite max-words limit must be positive.");
        Count = count;
    }

    /// <summary>The maximum number of words to parse, or <see langword="null"/> for <c>all</c>.</summary>
    public int? Count { get; }

    /// <summary>True when every word must be parsed (<c>all</c>).</summary>
    public bool IsAll => Count is null;

    /// <summary>The default limit (<see cref="DefaultCount"/> words).</summary>
    public static MaxWordsLimit Default { get; } = new(DefaultCount);

    /// <summary>No limit: parse every word.</summary>
    public static MaxWordsLimit All { get; } = new((int?)null);

    /// <summary>The limit in the form a person types and a project file keeps.</summary>
    public string ToArgument() => Count?.ToString(CultureInfo.InvariantCulture) ?? "all";

    /// <summary>Parses a positive whole number or <c>all</c>.</summary>
    public static MaxWordsLimit Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (StringComparer.OrdinalIgnoreCase.Equals(value.Trim(), "all")) return All;
        if (!int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0)
            throw new FormatException("A max-words limit must be a positive whole number or 'all'.");
        return new MaxWordsLimit(count);
    }
}

/// <summary>Reads and writes a <see cref="MaxWordsLimit"/> as a positive JSON integer or the string <c>"all"</c>.</summary>
public sealed class MaxWordsLimitJsonConverter : JsonConverter<MaxWordsLimit>
{
    public override MaxWordsLimit Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String when StringComparer.OrdinalIgnoreCase.Equals(reader.GetString(), "all") => MaxWordsLimit.All,
            JsonTokenType.Number when reader.TryGetInt32(out var count) && count > 0 => new MaxWordsLimit(count),
            _ => throw new JsonException("A max-words limit must be a positive integer or \"all\"."),
        };

    public override void Write(Utf8JsonWriter writer, MaxWordsLimit value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Count is { } count) writer.WriteNumberValue(count);
        else writer.WriteStringValue("all");
    }
}

/// <summary>How a run's <c>max-words</c> budget shaped what was parsed and left unparsed.</summary>
/// <param name="Limit">The effective limit (<c>all</c> or a positive count).</param>
/// <param name="Seed">The seed used for the deterministic random half of the sample.</param>
/// <param name="Parsed">How many words were selected for parsing (or served free).</param>
/// <param name="NotParsed">How many words were left unparsed by the budget.</param>
/// <param name="Total">How many candidate words existed in total.</param>
/// <param name="Explicit">How many explicitly named words were always included.</param>
/// <param name="Limited">True when at least one word was left unparsed.</param>
/// <param name="Saved">True when the result was persisted (always false for a limited Assess run).</param>
public sealed record MaxWordsReport(
    string Limit,
    long Seed,
    int Parsed,
    int NotParsed,
    int Total,
    int Explicit,
    bool Limited,
    bool Saved = true)
{
    /// <summary>How many words came from the stored parse of earlier queries over other lists; null when none did.</summary>
    [JsonPropertyName("reused"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Reused { get; init; }
}
