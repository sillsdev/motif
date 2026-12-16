using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Sources;

internal readonly record struct CorpusOccurrenceRow(long ShardId, long Ordinal, long FormId, int Segment, int Word,
    long? ByteOffset, int? ByteLength, string? Verse, string? Surface) : IStoredRow
{
    public static string Table => "IndexedCorpusOccurrences";

    public void Write(IRowSink sink)
    {
        sink.Put("ShardId", ShardId);
        sink.Put("Ordinal", Ordinal);
        sink.Put("FormId", FormId);
        sink.Put("Segment", Segment);
        sink.Put("Word", Word);
        sink.Put("ByteOffset", ByteOffset);
        sink.Put("ByteLength", ByteLength);
        sink.Put("Verse", Verse);
        sink.Put("Surface", Surface);
    }
}

internal readonly record struct CorpusFormRow(string FormKey, string WritingSystem, string? FormNfd) : IStoredRow
{
    public static string Table => "IndexedCorpusForms";

    public void Write(IRowSink sink)
    {
        sink.Put("FormKey", FormKey);
        sink.Put("WritingSystem", WritingSystem);
        sink.Put("FormNfd", FormNfd);
    }
}

internal readonly record struct CorpusDocumentRow(string Generation, int Ordinal, string DocumentId, string Container,
    int Position, string RawHash, string TextHash, string? Metadata, long ShardId, long Tokens) : IStoredRow
{
    public static string Table => "IndexedCorpusDocuments";

    public void Write(IRowSink sink)
    {
        sink.Put("Generation", Generation);
        sink.Put("Ordinal", Ordinal);
        sink.Put("DocumentId", DocumentId);
        sink.Put("Container", Container);
        sink.Put("Position", Position);
        sink.Put("RawHash", RawHash);
        sink.Put("TextHash", TextHash);
        sink.Put("Metadata", Metadata);
        sink.Put("ShardId", ShardId);
        sink.Put("Tokens", Tokens);
    }
}
