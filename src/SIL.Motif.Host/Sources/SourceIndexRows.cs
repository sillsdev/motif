using SIL.Motif.Host.Store;

namespace SIL.Motif.Host.Sources;

internal readonly record struct SourceIndexStateRow : IStoredRow
{
    public required string SourceId { get; init; }
    public required string Kind { get; init; }
    public required string Generation { get; init; }
    public required string SourceDigest { get; init; }
    public required string IdentityJson { get; init; }
    public required string Status { get; init; }
    public required string TokenizerVersion { get; init; }
    public required string AnchorVersion { get; init; }

    public static string Table => "SourceIndexState";

    public void Write(IRowSink sink)
    {
        sink.Put("SourceId", SourceId);
        sink.Put("Kind", Kind);
        sink.Put("Generation", Generation);
        sink.Put("SourceDigest", SourceDigest);
        sink.Put("IdentityJson", IdentityJson);
        sink.Put("Status", Status);
        sink.Put("TokenizerVersion", TokenizerVersion);
        sink.Put("AnchorVersion", AnchorVersion);
    }
}

internal readonly record struct SourcePassageRow : IStoredRow
{
    public required string SourceId { get; init; }
    public required string PassageId { get; init; }
    public required string Locator { get; init; }
    public required string ContentHash { get; init; }
    public required int TotalPlaces { get; init; }
    public required int EligiblePlaces { get; init; }

    public static string Table => "SourcePassages";

    public void Write(IRowSink sink)
    {
        sink.Put("SourceId", SourceId);
        sink.Put("PassageId", PassageId);
        sink.Put("Locator", Locator);
        sink.Put("ContentHash", ContentHash);
        sink.Put("TotalPlaces", TotalPlaces);
        sink.Put("EligiblePlaces", EligiblePlaces);
    }
}

internal readonly record struct SourceWordformRow : IStoredRow
{
    public required string SourceId { get; init; }
    public required string WordformKey { get; init; }
    public required string WritingSystem { get; init; }
    public required string Normalized { get; init; }
    public required string Display { get; init; }
    public required string? FieldWorksId { get; init; }

    public static string Table => "SourceWordforms";

    public void Write(IRowSink sink)
    {
        sink.Put("SourceId", SourceId);
        sink.Put("WordformKey", WordformKey);
        sink.Put("WritingSystem", WritingSystem);
        sink.Put("Normalized", Normalized);
        sink.Put("Display", Display);
        sink.Put("FieldWorksId", FieldWorksId);
    }
}

internal readonly record struct SourceWordPlaceRow : IStoredRow
{
    public required string SourceId { get; init; }
    public required string PassageId { get; init; }
    public required int Ordinal { get; init; }
    public required string Anchor { get; init; }
    public required string Verse { get; init; }
    public required string Surface { get; init; }
    public required string WordformKey { get; init; }
    public required string? ReadingKey { get; init; }
    public required string? Signature { get; init; }
    public required string State { get; init; }

    public static string Table => "SourceWordPlaces";

    public void Write(IRowSink sink)
    {
        sink.Put("SourceId", SourceId);
        sink.Put("PassageId", PassageId);
        sink.Put("Ordinal", Ordinal);
        sink.Put("Anchor", Anchor);
        sink.Put("Verse", Verse);
        sink.Put("Surface", Surface);
        sink.Put("WordformKey", WordformKey);
        sink.Put("ReadingKey", ReadingKey);
        sink.Put("Signature", Signature);
        sink.Put("State", State);
    }
}
