using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Phonology;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// The closed set of shapes a stored Assessment's scope can take (ADR 0020 decision 3: a scope is embedded
/// by content, not by reference). A Trial's scope describes a measurement; a Difference's describes a
/// comparison already made between two other Assessments — the two carry different information and are
/// never forced into one shape with everything nullable.
/// </summary>
public abstract record StoredScope
{
    private StoredScope() { }

    public sealed record PhonologyExamples(PhonologyRevisionReference Revision, PhonologyLimits Limits) : StoredScope;

    /// <summary>
    /// What a Trial told an Assessor to do, for any of the kinds a Trial run collects (<c>Coverage</c>
    /// and <c>Correctness</c>): the declared query, the words it resolved
    /// to, which kinds were collected, and the per-word time and parser work limits.
    /// </summary>
    public sealed record Trial(
        string Query,
        IReadOnlyList<string> Words,
        IReadOnlyList<AssessmentKind> Collect,
        TimeSpan? PerWordLimit,
        ParserWorkLimit PerWordParserWorkLimit) : StoredScope;

}

/// <summary>
/// The one module that writes a scope to <c>Assessments.ScopeJson</c> and reads it back (ADR 0020 decision
/// 3). Every writer goes through <see cref="Write"/>; every reader — coverage, correctness and regression
/// checking — goes through <see cref="ReadTrial"/>, so none needs the wire shape.
/// </summary>
public static class ScopeCodec
{
    private static readonly JsonSerializerOptions WireOptions = MotifJson.CreateOptions();

    /// <summary>Writes a scope in the shape <see cref="ReadTrial"/> reads back.</summary>
    public static string Write(StoredScope scope) => scope switch
    {
        StoredScope.PhonologyExamples examples => JsonSerializer.Serialize(examples, PhonologyJson.CreateOptions()),
        StoredScope.Trial trial => JsonSerializer.Serialize(new TrialWire(
            trial.Query, trial.Words,
            trial.Collect.Select(kind => kind.ToString()).ToArray(),
            trial.PerWordLimit is { } timeLimit ? (long)timeLimit.TotalMilliseconds : null,
            trial.PerWordParserWorkLimit), WireOptions),
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown stored scope shape."),
    };

    /// <exception cref="ReportRefusalException">The recorded scope is not readable as a Trial's measurement scope.</exception>
    public static StoredScope.Trial ReadTrial(string scopeJson, string reportKind) =>
        Read(scopeJson, reportKind) as StoredScope.Trial
            ?? throw Unreadable(reportKind);

    public static StoredScope.PhonologyExamples ReadPhonologyExamples(string scopeJson, string reportKind)
    {
        try
        {
            return JsonSerializer.Deserialize<StoredScope.PhonologyExamples>(
                scopeJson, PhonologyJson.CreateOptions())
                ?? throw Unreadable(reportKind);
        }
        catch (JsonException) { throw Unreadable(reportKind); }
    }

    private static StoredScope Read(string scopeJson, string reportKind)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(scopeJson);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw Unreadable(reportKind);
        }

        if (root.ValueKind != JsonValueKind.Object) throw Unreadable(reportKind);
        try
        {
            return ParseTrial(root, reportKind);
        }
        catch (JsonException)
        {
            throw Unreadable(reportKind);
        }
    }

    private static StoredScope.Trial ParseTrial(JsonElement root, string reportKind)
    {
        if (root.EnumerateObject().Any(property => property.Name is not
                ("query" or "words" or "collect" or "perWordLimitMs" or "perWordParserWorkLimit" or "perWordStepLimit")))
            throw Unreadable(reportKind);
        var wire = root.Deserialize<TrialWire>(WireOptions);
        if (wire is null || wire.PerWordLimitMs is <= 0
            || wire.PerWordLimitMs > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond)
            throw Unreadable(reportKind);
        // "perWordStepLimit": the key from before the limit counted parser work.
        var limit = wire.PerWordParserWorkLimit ?? wire.LegacyPerWordStepLimit;
        if (limit is null) throw Unreadable(reportKind);
        return new StoredScope.Trial(
            wire.Query ?? string.Empty, wire.Words ?? Array.Empty<string>(),
            ParseCollect(wire.Collect, reportKind), wire.PerWordLimitMs is { } timeLimitMs
                ? TimeSpan.FromTicks(timeLimitMs * TimeSpan.TicksPerMillisecond) : null,
            limit);
    }

    private static IReadOnlyList<AssessmentKind> ParseCollect(IReadOnlyList<string>? collect, string reportKind)
    {
        if (collect is null || collect.Count == 0) return Array.Empty<AssessmentKind>();
        var kinds = new List<AssessmentKind>(collect.Count);
        foreach (var name in collect)
        {
            if (!Enum.TryParse<AssessmentKind>(name, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
                throw Unreadable(reportKind);
            kinds.Add(kind);
        }
        return kinds;
    }

    private static ReportRefusalException Unreadable(string reportKind) =>
        new(reportKind, "the Assessment's recorded scope is obsolete or invalid; delete the project .motif.db file and recreate the Assessments.");

    private sealed record TrialWire(
        [property: JsonPropertyName("query")] string? Query,
        [property: JsonPropertyName("words")] IReadOnlyList<string>? Words,
        [property: JsonPropertyName("collect")] IReadOnlyList<string>? Collect,
        [property: JsonPropertyName("perWordLimitMs")] long? PerWordLimitMs,
        [property: JsonPropertyName("perWordParserWorkLimit")] ParserWorkLimit? PerWordParserWorkLimit,
        [property: JsonPropertyName("perWordStepLimit")] ParserWorkLimit? LegacyPerWordStepLimit = null);
}
