using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Sources;

internal readonly record struct CorpusOccurrenceRow : IStoredRow
{
    public required long ShardId { get; init; }
    public required long Ordinal { get; init; }
    public required long FormId { get; init; }
    public required int Segment { get; init; }
    public required int Word { get; init; }
    public required long? ByteOffset { get; init; }
    public required int? ByteLength { get; init; }
    public required string? Verse { get; init; }
    public required string? Surface { get; init; }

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

internal readonly record struct CorpusFormRow : IStoredRow
{
    public required string FormKey { get; init; }
    public required string WritingSystem { get; init; }
    public required string? FormNfd { get; init; }

    public static string Table => "IndexedCorpusForms";

    public void Write(IRowSink sink)
    {
        sink.Put("FormKey", FormKey);
        sink.Put("WritingSystem", WritingSystem);
        sink.Put("FormNfd", FormNfd);
    }
}

internal readonly record struct CorpusDocumentRow : IStoredRow
{
    public required string Generation { get; init; }
    public required int Ordinal { get; init; }
    public required string DocumentId { get; init; }
    public required string Container { get; init; }
    public required int Position { get; init; }
    public required string RawHash { get; init; }
    public required string TextHash { get; init; }
    public required string? Metadata { get; init; }
    public required long ShardId { get; init; }
    public required long Tokens { get; init; }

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
