using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

// One word of an Assessment; each column is written with its value, and the five payload columns hold hashes.
internal readonly record struct AssessedWordRow(
    long AssessedWordId, string AssessmentId, int OrdinalIndex, string Word, string Outcome, int? ElapsedMs,
    string? RawSignature, StoredPayload? Morphology, StoredPayload? Correctness, string? ProjectStanding,
    int? OccurrenceCount, StoredPayload? ReadingGrades, int? MissedApprovedCount, StoredPayload? MissedApproved,
    bool IsIncomplete, int? Attempts, StoredPayload? AnalysisComparison, long? ParserWork, string? LowercaseOf)
    : IStoredRow
{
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

    // Two Assessments share one stored word set when every word is the same apart from its ids.
    public bool SameContent(in AssessedWordRow other) =>
        OrdinalIndex == other.OrdinalIndex && Word == other.Word && Outcome == other.Outcome &&
        ElapsedMs == other.ElapsedMs && RawSignature == other.RawSignature &&
        StoredPayload.SameBytes(Morphology, other.Morphology) && StoredPayload.SameBytes(Correctness, other.Correctness) &&
        ProjectStanding == other.ProjectStanding && OccurrenceCount == other.OccurrenceCount &&
        StoredPayload.SameBytes(ReadingGrades, other.ReadingGrades) &&
        MissedApprovedCount == other.MissedApprovedCount && StoredPayload.SameBytes(MissedApproved, other.MissedApproved) &&
        IsIncomplete == other.IsIncomplete && Attempts == other.Attempts &&
        StoredPayload.SameBytes(AnalysisComparison, other.AnalysisComparison) &&
        ParserWork == other.ParserWork && LowercaseOf == other.LowercaseOf;
}

// One parse of a word; WordIndex says which word row it belongs to and is not stored.
internal readonly record struct AnalysisRow(
    int WordIndex, long AssessedWordId, int OrdinalIndex, string? CategoryGuid, string MorphemeGuidsJson, int RootIndex,
    string IdentityDigest) : IStoredRow
{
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

    public bool SameContent(in AnalysisRow other) =>
        WordIndex == other.WordIndex && OrdinalIndex == other.OrdinalIndex && CategoryGuid == other.CategoryGuid &&
        MorphemeGuidsJson == other.MorphemeGuidsJson && RootIndex == other.RootIndex &&
        IdentityDigest == other.IdentityDigest;
}

// A payload kept once under its hash, however many word columns point at it.
internal readonly record struct PayloadRow(StoredPayload Payload) : IStoredRow
{
    public static string Table => "AssessmentWordPayloads";

    public void Write(IRowSink sink)
    {
        sink.Put("Hash", Payload?.Hash);
        sink.Put("Payload", Payload?.Bytes);
    }
}

internal readonly record struct AssessmentWordSetBindingRow(string AssessmentId, string OwnerAssessmentId) : IStoredRow
{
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
        if (_payloads.TryGetValue(payload.Key, out var existing) && !payload.SameBytes(existing))
            throw new InvalidDataException("Word payload hash collision.");
        _payloads[payload.Key] = payload;
    }
}
