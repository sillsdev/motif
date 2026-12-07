using System.Globalization;

namespace SIL.Motif.Contract.Gdr;

/// <summary>One kind of typed source: the parent item it sits under in the "Guide Sources" list and the fields it must give.</summary>
/// <param name="Id">The kind's name in commands: <c>grammar</c>, <c>dictionary</c>, <c>corpus</c>, <c>analyser</c>, <c>article</c> or <c>person</c>.</param>
/// <param name="Label">The name of the kind's item in the list, which FieldWorks shows.</param>
/// <param name="Required">The fields besides the title that the kind must give; an alternative is written <c>a|b</c>, one of which is enough.</param>
public sealed record GuideSourceKind(string Id, string Label, IReadOnlyList<string> Required)
{
    /// <summary>The kinds, in the order the list shows them.</summary>
    public static readonly IReadOnlyList<GuideSourceKind> All =
    [
        new("grammar", "Published grammar", ["citation|url"]),
        new("dictionary", "Dictionary", ["citation|url"]),
        new("corpus", "Corpus", ["citation|url"]),
        new("analyser", "Morphological analyser", ["repo", "revision"]),
        new("article", "Article", ["citation|url"]),
        new("person", "Person", ["citation"]),
    ];

    /// <summary>The kind named <paramref name="id"/> (any case), or null.</summary>
    public static GuideSourceKind? Find(string? id) =>
        All.FirstOrDefault(kind => string.Equals(kind.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The kind whose list item is named <paramref name="label"/>, or null.</summary>
    public static GuideSourceKind? FindByLabel(string? label) =>
        All.FirstOrDefault(kind => string.Equals(kind.Label, label?.Trim(), StringComparison.Ordinal));
}

/// <summary>
/// The typed fields of one source and who staged it: the fenced <c>motif-source</c> block that is the Discussion of an item of
/// the "Guide Sources" list. The kind is the item's parent and the title is its name, so neither is repeated here. FieldWorks
/// holds the block; Motif reads it back and keeps no copy.
/// </summary>
/// <param name="By">Who staged the source: the caller identity at staging.</param>
/// <param name="Class"><c>agent</c> or <c>person</c>, as the caller was at staging.</param>
/// <param name="At">When the source was staged, UTC.</param>
/// <param name="Fields">The typed fields that were given, by key (<see cref="Keys"/>), each one line.</param>
public sealed record GuideSourceBlock(string By, string Class, DateTimeOffset At, IReadOnlyDictionary<string, string> Fields)
{
    /// <summary>The tag after the opening fence.</summary>
    public const string Tag = "motif-source";

    /// <summary>The opening fence line.</summary>
    public const string OpeningFence = "```" + Tag;

    /// <summary>The closing fence line.</summary>
    public const string ClosingFence = "```";

    /// <summary>The block's format version, written as <c>version: 1</c>.</summary>
    public const int Version = 1;

    /// <summary>The name of the possibility list whose items are typed sources.</summary>
    public const string ListName = "Guide Sources";

    /// <summary>The list's identity, derived from its name, so every clone that creates it makes the same object.</summary>
    public static readonly Guid ListGuid = SIL.Motif.Contract.Ids.DerivedId.Derive("guide-source-list", "list", ListName).ToGuid();

    /// <summary>The most characters in one field.</summary>
    public const int MaxField = 500;

    /// <summary>The most characters in a title.</summary>
    public const int MaxTitle = 200;

    /// <summary>The field keys a source may carry, in the order they are written.</summary>
    public static readonly IReadOnlyList<string> Keys = ["author", "citation", "edition", "url", "repo", "revision", "license"];

    /// <summary>The lines of the block, fences included, one paragraph each.</summary>
    public IReadOnlyList<string> Lines()
    {
        var lines = new List<string>
        {
            OpeningFence,
            "version: " + Version.ToString(CultureInfo.InvariantCulture),
            "by: " + By,
            "class: " + Class,
            "at: " + At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        foreach (var key in Keys)
            if (Fields.TryGetValue(key, out var value) && value.Length > 0) lines.Add(key + ": " + value);
        lines.Add(ClosingFence);
        return lines;
    }

    /// <summary>Whether <paramref name="firstParagraph"/> opens a source block.</summary>
    public static bool Opens(string? firstParagraph) =>
        firstParagraph is not null && firstParagraph.Trim().Equals(OpeningFence, StringComparison.Ordinal);

    /// <summary>
    /// Reads a block from the paragraph texts of a source item, or returns null with the reason. A line it does not know is
    /// ignored, so a later format can add keys; a block with no by, class or time is not read at all.
    /// </summary>
    public static GuideSourceBlock? TryParse(IReadOnlyList<string> paragraphs, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        problem = null;
        if (paragraphs.Count < 2 || !Opens(paragraphs[0])) { problem = "The item does not open with a motif-source fence."; return null; }
        string? by = null, kind = null;
        DateTimeOffset? at = null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in paragraphs.Skip(1))
        {
            var line = raw.Trim();
            if (line == ClosingFence) break;
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) continue;
            var key = line[..colon];
            var value = line[(colon + 2)..].Trim();
            switch (key)
            {
                case "by": by = value; break;
                case "class": kind = value; break;
                case "at":
                    if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    { problem = $"The source time is not a time: {value}"; return null; }
                    at = parsed;
                    break;
                default:
                    if (Keys.Contains(key) && value.Length > 0) fields[key] = value;
                    break;
            }
        }
        if (by is null || kind is null || at is null) { problem = "The block lacks its by, class or at line."; return null; }
        return new GuideSourceBlock(by, kind, at.Value, fields);
    }
}
