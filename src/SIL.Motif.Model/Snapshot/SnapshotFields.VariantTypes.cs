namespace SIL.Motif.Model.Snapshot;

/// <summary>Hand-written snapshot field keys for irregularly inflected variant types (<c>LexEntryInflType</c>).</summary>
public static partial class SnapshotFields
{
    /// <summary>A <c>LexEntryInflType</c>'s <c>InflFeats</c> owning atomic <c>FsFeatStruc</c> field.</summary>
    public const string LexEntryInflTypeInflFeats = "lexical/lexEntryInflType/inflFeats";

    /// <summary>The variant types list or a parent <c>LexEntryType</c>'s sub-possibilities that own a <c>LexEntryInflType</c>.</summary>
    public const string LexEntryTypeMembers = "lexical/lexEntryType/members";
}
