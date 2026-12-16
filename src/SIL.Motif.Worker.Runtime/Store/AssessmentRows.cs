using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

// One word of an Assessment; each column is written with its value, and the five payload columns hold hashes.
internal readonly record struct AssessedWordRow : IStoredRow
{
    public required long AssessedWordId { get; init; }
    public required string AssessmentId { get; init; }
    public required int OrdinalIndex { get; init; }
    public required string Word { get; init; }
    public required string Outcome { get; init; }
    public required int? ElapsedMs { get; init; }
    public required string? RawSignature { get; init; }
    public required StoredPayload? Morphology { get; init; }
    public required StoredPayload? Correctness { get; init; }
    public required string? ProjectStanding { get; init; }
    public required int? OccurrenceCount { get; init; }
    public required StoredPayload? ReadingGrades { get; init; }
    public required int? MissedApprovedCount { get; init; }
    public required StoredPayload? MissedApproved { get; init; }
    public required bool IsIncomplete { get; init; }
    public required int? Attempts { get; init; }
    public required StoredPayload? AnalysisComparison { get; init; }
    public required long? ParserWork { get; init; }
    public required string? LowercaseOf { get; init; }

    public static string Table => "AssessedWords";

    public void Write(IRowSink sink)
    {
        sink.Put("AssessedWordId", AssessedWordId);
        sink.Put("AssessmentId", AssessmentId);
        sink.Put("OrdinalIndex", OrdinalIndex);
        sink.Put("Word", Word);
        sink.Put("Outcome", Outcome);
        sink.Put("ElapsedMs", ElapsedMs);
        sink.Put("RawSignature", RawSignature);
        sink.PutPayload("MorphologyJson", Morphology);
        sink.PutPayload("CorrectnessJson", Correctness);
        sink.Put("ProjectStanding", ProjectStanding);
        sink.Put("OccurrenceCount", OccurrenceCount);
        sink.PutPayload("ReadingGradesJson", ReadingGrades);
        sink.Put("MissedApprovedCount", MissedApprovedCount);
        sink.PutPayload("MissedApprovedJson", MissedApproved);
        sink.Put("IsIncomplete", IsIncomplete ? 1 : 0);
        sink.Put("Attempts", Attempts);
        sink.PutPayload("AnalysisComparisonJson", AnalysisComparison);
        sink.Put("ParserWork", ParserWork);
        sink.Put("LowercaseOf", LowercaseOf);
    }

    private static readonly string[] Ids = ["AssessedWordId", "AssessmentId"];

    // Two Assessments share one stored word set when every word is the same apart from its ids.
    public bool SameContent(in AssessedWordRow other) => RowInserter.SameValues(this, other, Ids);
}

// One parse of a word; WordIndex says which word row it belongs to and is not stored.
internal readonly record struct AnalysisRow : IStoredRow
{
    public required int WordIndex { get; init; }
    public required long AssessedWordId { get; init; }
    public required int OrdinalIndex { get; init; }
    public required string? CategoryGuid { get; init; }
    public required string MorphemeGuidsJson { get; init; }
    public required int RootIndex { get; init; }
    public required string IdentityDigest { get; init; }

    public static string Table => "ParsedAnalyses";

    public void Write(IRowSink sink)
    {
        sink.Put("AssessedWordId", AssessedWordId);
        sink.Put("OrdinalIndex", OrdinalIndex);
        sink.Put("CategoryGuid", CategoryGuid);
        sink.Put("MorphemeGuidsJson", MorphemeGuidsJson);
        sink.Put("RootIndex", RootIndex);
        sink.Put("IdentityDigest", IdentityDigest);
    }

    private static readonly string[] Ids = ["AssessedWordId"];

    public bool SameContent(in AnalysisRow other) => WordIndex == other.WordIndex && RowInserter.SameValues(this, other, Ids);
}

// A payload kept once under its hash, however many word columns point at it.
internal readonly record struct PayloadRow : IStoredRow
{
    public required StoredPayload Payload { get; init; }

    public static string Table => "AssessmentWordPayloads";

    public void Write(IRowSink sink)
    {
        sink.Put("Hash", Payload?.Hash);
        sink.Put("Payload", Payload?.Bytes);
    }
}

internal readonly record struct AssessmentWordSetBindingRow : IStoredRow
{
    public required string AssessmentId { get; init; }
    public required string OwnerAssessmentId { get; init; }

    public static string Table => "AssessmentWordSetBindings";

    public void Write(IRowSink sink)
    {
        sink.Put("AssessmentId", AssessmentId);
        sink.Put("OwnerAssessmentId", OwnerAssessmentId);
    }
}

// Collects the payloads a word row hashes by running its own Write, so no list of hashed columns exists.
internal sealed class PayloadCollector : IRowSink
{
    private readonly Dictionary<string, StoredPayload> _payloads = new(StringComparer.Ordinal);

    public IReadOnlyCollection<StoredPayload> Payloads => _payloads.Values;

    public void Put(string column, object? value) { }

    public void PutPayload(string column, StoredPayload? payload)
    {
        if (payload is null) return;
        if (_payloads.TryGetValue(payload.Key, out var existing) && !StoredPayload.SameBytes(payload, existing))
            throw new InvalidDataException("Word payload hash collision.");
        _payloads[payload.Key] = payload;
    }
}
