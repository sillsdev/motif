using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

// A payload kept once under its hash, however many rows point at it.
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
