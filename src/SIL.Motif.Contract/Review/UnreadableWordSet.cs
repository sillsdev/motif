using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Review;

/// <summary>A review word set file that is registered or present in <c>SharedSettings</c> but could not be loaded.</summary>
/// <param name="Id">The registered <c>[[review-word-set]]</c> id, or null when the file is unregistered.</param>
/// <param name="Path">The manifest path relative to the project folder / configuration.</param>
/// <param name="Reason">Why the file could not be loaded (missing file, bad header, missing case id, or I/O error).</param>
public sealed record UnreadableWordSet(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id,
    [property: JsonRequired] string Path,
    [property: JsonRequired] string Reason);
