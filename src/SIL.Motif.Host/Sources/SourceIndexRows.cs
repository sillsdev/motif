using SIL.Motif.Host.Store;

namespace SIL.Motif.Host.Sources;

internal readonly record struct SourceIndexStateRow(string SourceId, string Kind, string Generation, string SourceDigest,
    string IdentityJson, string Status, string TokenizerVersion, string AnchorVersion) : IStoredRow
{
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

internal readonly record struct SourcePassageRow(string SourceId, string PassageId, string Locator, string ContentHash,
    int TotalPlaces, int EligiblePlaces) : IStoredRow
{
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

internal readonly record struct SourceWordformRow(string SourceId, string WordformKey, string WritingSystem,
    string Normalized, string Display, string? FieldWorksId) : IStoredRow
{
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

internal readonly record struct SourceWordPlaceRow(string SourceId, string PassageId, int Ordinal, string Anchor,
    string Verse, string Surface, string WordformKey, string? ReadingKey, string? Signature, string State) : IStoredRow
{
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
