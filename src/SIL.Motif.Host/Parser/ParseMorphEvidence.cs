using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Parser;

/// <summary>Validates the closed FieldWorks morphology batch contract before it becomes evidence.</summary>
public static class ParseMorphEvidence
{
    public const string Schema = PanGloss.PanGlossInterfaceVersions.ParseAnalysisSchemaId;

    /// <summary>The <c>schemaVersion</c> every <c>pangloss.parse-analysis</c> row must carry.</summary>
    public const int SchemaVersion = PanGloss.PanGlossInterfaceVersions.ParseAnalysisSchemaVersion;
    /// <summary>Preserves the canonical Reading facts when Motif stores captured morphology.</summary>
    public static JsonSerializerOptions StoredJsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
    };

    /// <summary>Serializes the closed parser wire, independently of evidence Motif derives from it.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new(StoredJsonOptions)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ConfigureParseWire } },
    };

    private const string SuppliedEntryMember = "suppliedEntry";

    private const string NotParsedMember = "notParsed";

    private static readonly ParserRefusal NotParsed = new(NotParsedMember,
        "PanGloss did not parse this word: the batch reached its word limit, so the word is not measured.");

    /// <summary>Whether the batch left this word unparsed at its word limit; it has no verdict.</summary>
    public static bool IsNotParsed(ParseWordEvidence evidence) => evidence.Refusal?.Code == NotParsedMember;

    /// <summary>
    /// Whether a parser reading stands on a root that a <c>serve</c> session's lexicon supplied: a morph, or its trace
    /// identity, names a <c>suppliedEntry</c>. Its root has no form or MSA, and it is not a reading of the grammar.
    /// </summary>
    public static bool IsOnSuppliedRoot(JsonElement reading) =>
        reading.ValueKind == JsonValueKind.Object && reading.TryGetProperty("morphs", out var morphs) &&
        morphs.ValueKind == JsonValueKind.Array && morphs.EnumerateArray().Any(morph =>
            NamesSuppliedEntry(morph) ||
            morph.ValueKind == JsonValueKind.Object && morph.TryGetProperty("identity", out var identity) &&
            NamesSuppliedEntry(identity));

    private static bool NamesSuppliedEntry(JsonElement owner) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(SuppliedEntryMember, out var entry) &&
        entry.ValueKind == JsonValueKind.String;

    /// <summary>
    /// One parse row off the wire, keeping only the readings of the grammar: none on a supplied root. A word the parser
    /// did not parse reads as refused and unavailable, never as finished with no reading.
    /// </summary>
    internal static ParseWordEvidence? Deserialize(string row)
    {
        if (row.Contains('"' + SuppliedEntryMember + '"', StringComparison.Ordinal) &&
            JsonNode.Parse(row) is JsonObject parsed && parsed["analyses"] is JsonArray analyses)
        {
            for (var at = analyses.Count - 1; at >= 0; at--)
                if (IsOnSuppliedRoot(JsonSerializer.SerializeToElement(analyses[at]))) analyses.RemoveAt(at);
            row = parsed.ToJsonString();
        }
        if (row.Contains('"' + NotParsedMember + '"', StringComparison.Ordinal) && JsonNode.Parse(row) is JsonObject limited &&
            limited.Remove(NotParsedMember, out var flag) && flag?.GetValueKind() == JsonValueKind.True)
        {
            limited["refusal"] = JsonSerializer.SerializeToNode(NotParsed, JsonOptions);
            limited["unavailable"] = new JsonArray(NotParsed.Reason);
            row = limited.ToJsonString();
        }
        return JsonSerializer.Deserialize<ParseWordEvidence>(row, JsonOptions);
    }

    private sealed record WireUnsegmentableAt(int CharIndex, int Offset);

    private static void ConfigureParseWire(JsonTypeInfo info)
    {
        if (info.Type == typeof(ParseAnalysis))
        {
            foreach (var property in info.Properties.Where(item => item.Name is "signature" or "morphemeAcceptance").ToArray())
                info.Properties.Remove(property);
            return;
        }
        if (info.Type == typeof(ParseWordEvidence))
        {
            foreach (var property in info.Properties)
                if (property.Name == "schemaVersion")
                    property.IsRequired = true;
            var unsegmentableAt = info.CreateJsonPropertyInfo(typeof(WireUnsegmentableAt), "unsegmentableAt");
            unsegmentableAt.Get = static _ => null;
            unsegmentableAt.ShouldSerialize = static (_, _) => false;
            unsegmentableAt.Set = static (target, value) =>
            {
                if (value is not WireUnsegmentableAt pos)
                    return;
                if (!((ParseWordEvidence)target).InvalidShape)
                    throw new JsonException("unsegmentableAt is only valid when invalidShape is true.");
                if (pos.CharIndex < 0 || pos.Offset < 0)
                    throw new JsonException("unsegmentableAt indices must be non-negative.");
            };
            info.Properties.Add(unsegmentableAt);
        }
    }

    public static IReadOnlyList<ParseWordEvidence> Read(string jsonl, IReadOnlyList<string> words)
    {
        var rows = new List<ParseWordEvidence>(words.Count);
        foreach (var row in ReadLines(EnumerateStringLines(jsonl), words))
            rows.Add(row);
        return rows;
    }

    /// <summary>Streams and validates <c>analyses.jsonl</c> row-by-row from disk without loading a whole-file string.</summary>
    public static IEnumerable<ParseWordEvidence> ReadFile(string path, IReadOnlyList<string> words)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(words);
        using var reader = new StreamReader(path, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        foreach (var row in ReadLines(EnumerateReaderLines(reader), words))
            yield return row;
    }

    private static IEnumerable<ParseWordEvidence> ReadLines(IEnumerable<string> lines, IReadOnlyList<string> words)
    {
        var guidPool = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            ParseWordEvidence row;
            try
            {
                if (index >= words.Count) throw new JsonException("Missing or extra batch cases.");
                row = Deserialize(raw)
                    ?? throw new JsonException("Null case.");
                row = ValidateAndInternRow(row, index, words[index], guidPool);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
                throw new InvalidDataException("Invalid or obsolete parse morphology evidence: " + exception.Message, exception);
            }
            index++;
            yield return row;
        }
        if (index != words.Count)
            throw new InvalidDataException("Invalid or obsolete parse morphology evidence: Missing or extra batch cases.");
    }

    internal static ParseWordEvidence ValidateAndInternRow(
        ParseWordEvidence row, int expectedIndex, string expectedWord, Dictionary<string, string>? guidPool = null)
    {
        if (row.Schema != Schema || row.SchemaVersion != SchemaVersion || row.Index != expectedIndex ||
            row.Word != expectedWord || row.ElapsedMs < 0)
            throw new JsonException("Unknown schema or mismatched batch case.");
        return ValidateRowShape(row, guidPool);
    }

    internal static ParseWordEvidence ValidateRowShape(ParseWordEvidence row, Dictionary<string, string>? guidPool = null)
    {
        if (row.InvalidShape && (row.Capped || row.TimedOut || row.Analyses.Count != 0 || row.Unavailable.Count != 0))
            throw new JsonException("An invalid shape cannot contain search findings or limits.");
        if (row.Unavailable.Any(string.IsNullOrWhiteSpace)) throw new JsonException("Missing projection reason.");
        var analyses = row.Analyses;
        var internedAnalyses = guidPool is null || analyses.Count == 0 ? null : new ParseAnalysis[analyses.Count];
        for (var a = 0; a < analyses.Count; a++)
        {
            var analysis = analyses[a];
            if (analysis is null || analysis.Morphs is null || analysis.Morphs.Count == 0)
                throw new JsonException("An analysis must contain morphs.");
            var morphs = analysis.Morphs;
            var internedMorphs = guidPool is null ? null : new ParseMorph[morphs.Count];
            for (var m = 0; m < morphs.Count; m++)
            {
                var morph = morphs[m];
                if (morph is null) throw new JsonException("Null morph.");
                CheckGuid(morph.Form);
                CheckGuid(morph.Msa);
                CheckGuid(morph.InflType);
                if (morph.Form is null || morph.Msa is null)
                    throw new JsonException("Every morph requires authoritative Form and MSA GUIDs.");
                if (internedMorphs is not null)
                    internedMorphs[m] = new ParseMorph(
                        Intern(guidPool!, morph.Form),
                        Intern(guidPool!, morph.Msa),
                        morph.InflType is null ? null : Intern(guidPool!, morph.InflType),
                        morph.GuessedString);
            }
            if (internedAnalyses is not null)
                internedAnalyses[a] = analysis with { Morphs = internedMorphs! };
        }
        return internedAnalyses is not null
            ? row with { Schema = Schema, Analyses = internedAnalyses }
            : row with { Schema = Schema };
    }

    private static string Intern(Dictionary<string, string> pool, string value)
    {
        ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(pool, value, out var exists);
        if (!exists) slot = value;
        return slot!;
    }

    private static IEnumerable<string> EnumerateStringLines(string jsonl)
    {
        var start = 0;
        while (start <= jsonl.Length)
        {
            var nl = jsonl.IndexOf('\n', start);
            if (nl < 0)
            {
                if (start < jsonl.Length) yield return jsonl[start..];
                yield break;
            }
            yield return jsonl[start..nl];
            start = nl + 1;
        }
    }

    private static IEnumerable<string> EnumerateReaderLines(StreamReader reader)
    {
        while (reader.ReadLine() is { } line) yield return line;
    }

    /// <summary>Validates canonical source GUIDs and literal forms in frozen approved readings.</summary>
    public static void ValidateExpectations(IReadOnlyList<ApprovedMorphology> expectations)
    {
        try
        {
            foreach (var expected in expectations)
            {
                if (expected is null || expected.Morphs is null) throw new JsonException("Null approved reading.");
                CheckGuid(expected.SourceWordformGuid);
                foreach (var morph in expected.Morphs)
                {
                    if (morph is null || morph.Forms is null || morph.Forms.Any(value => value is null))
                        throw new JsonException("Null approved morph or literal form.");
                    CheckGuid(morph.Form);
                    CheckGuid(morph.Msa);
                    CheckGuid(morph.InflType);
                }
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Invalid frozen morphology expectations: " + exception.Message, exception);
        }
    }

    private static void CheckGuid(string? value)
    {
        if (value is not null && (!Guid.TryParseExact(value, "D", out var guid) || guid == Guid.Empty || guid.ToString("D") != value))
            throw new JsonException("A source identity must be a canonical nonempty GUID.");
    }
}

/// <summary>Matches all approved morphologies using FieldWorks' ordered reference and guessed-string rules.</summary>
public static class MorphologyCorrectness
{
    public static WordCorrectness Compare(ParseWordEvidence result, IReadOnlyList<ApprovedMorphology> expectations)
    {
        ParseMorphEvidence.ValidateExpectations(expectations);
        var distinct = expectations.DistinctBy(item => JsonSerializer.Serialize(item, ParseMorphEvidence.JsonOptions)).ToArray();
        var unavailable = result.Unavailable.ToList();
        if (distinct.Any(item => item.Morphs.Count == 0 || item.Morphs.Any(morph => morph.Form is null || morph.Msa is null)))
            unavailable.Add("An approved reading lacks authoritative Form or MSA identity.");
        var unmatched = distinct.Select((expected, index) => (expected, index))
            .Where(item => !result.Analyses.Any(actual => Matches(actual, item.expected)))
            .Select(item => item.index).ToArray();
        var status = result.Capped || result.TimedOut ? "incomplete"
            : result.InvalidShape ? "unavailable"
            : distinct.Length == 0 ? "no-expectations"
            : unmatched.Length == 0 ? "covered"
            : unavailable.Count > 0 ? "unavailable" : "unmatched";
        return new WordCorrectness(distinct.Length, distinct.Length - unmatched.Length, status, distinct, unmatched)
        { Unavailable = unavailable };
    }

    /// <summary>
    /// Whether <paramref name="actual"/> and <paramref name="expected"/> are the same analysis by FieldWorks'
    /// own <c>MatchesIWfiAnalysis</c> rule: ordered morph count, per-morph Form/MSA/inflection-type identity,
    /// and the guessed-string special case. The one comparison every correctness verdict in this codebase is
    /// built from — <see cref="Compare"/> uses it, and so does grading a produced reading against the
    /// project's own approved and disapproved analyses.
    /// </summary>
    public static bool Matches(ParseAnalysis actual, ApprovedMorphology expected) =>
        actual.Morphs.All(morph => morph.Form is not null && morph.Msa is not null) &&
        AnalysisMorphologyMatcher.Matches(actual, expected);
}
