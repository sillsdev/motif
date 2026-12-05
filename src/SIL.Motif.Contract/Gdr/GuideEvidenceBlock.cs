using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Dispositions;

namespace SIL.Motif.Contract.Gdr;

/// <summary>One word an evidence batch names: its form, the wordform it links to when the project has one, and its Readings.</summary>
/// <param name="Form">The word form as written, in NFC.</param>
/// <param name="WordId">The FieldWorks wordform's id, or null when the project holds no wordform of that spelling.</param>
/// <param name="Readings">The Reading signature ids the row names; empty when the batch names the word only.</param>
public sealed record GuideEvidenceRow(string Form, Guid? WordId, IReadOnlyList<string> Readings)
{
    /// <summary>The word type this row is about; the identity a later batch of the same role replaces it by.</summary>
    public string Key => WordTypeKey.Of(Form);
}

/// <summary>
/// One staging batch: the fenced <c>motif-evidence</c> block that is the text of an evidence sub-item of a Grammar Guide
/// section. FieldWorks is the source of truth for it; Motif only reads it back. A batch is append-only: it is written once,
/// and a word leaves it only when someone clears that word.
/// </summary>
/// <param name="Role"><c>expected</c> (the word's whole set of Readings is sanctioned) or <c>attests</c>.</param>
/// <param name="By">Who staged the batch: the caller identity at staging.</param>
/// <param name="Class"><c>agent</c> or <c>person</c>, as the caller was when it staged the batch.</param>
/// <param name="At">When the batch was staged, UTC; the later batch wins for a word that two batches name.</param>
/// <param name="Guides">The Guide sections the batch cites; the first owns the batch.</param>
/// <param name="Note">An optional one-line note.</param>
/// <param name="Rows">The words, in the order written.</param>
public sealed record GuideEvidenceBlock(
    string Role, string By, string Class, DateTimeOffset At, IReadOnlyList<Guid> Guides, string? Note, IReadOnlyList<GuideEvidenceRow> Rows)
{
    /// <summary>The tag after the opening fence.</summary>
    public const string Tag = "motif-evidence";

    /// <summary>The opening fence line, which also marks a Guide item as an evidence sub-item.</summary>
    public const string OpeningFence = "```" + Tag;

    /// <summary>The closing fence line.</summary>
    public const string ClosingFence = "```";

    /// <summary>The block's format version, written as <c>version: 1</c>.</summary>
    public const int Version = 1;

    /// <summary>The role of a batch that sanctions a word's whole set of Readings.</summary>
    public const string Expected = "expected";

    /// <summary>The caller class of an agent.</summary>
    public const string AgentClass = "agent";

    /// <summary>The caller class of a person.</summary>
    public const string PersonClass = "person";

    /// <summary>The most characters in a note.</summary>
    public const int MaxNote = 500;

    /// <summary>The start of every evidence sub-item's name; with the fence and a section owner it marks the item.</summary>
    public const string NamePrefix = "Evidence: ";

    private const string RowKey = "word: ";
    private const string Separator = " | ";
    private const string Absent = "-";

    /// <summary>Whether <paramref name="firstParagraph"/> opens an evidence block, which is what marks an item as evidence.</summary>
    public static bool Opens(string? firstParagraph) =>
        firstParagraph is not null && firstParagraph.Trim().Equals(OpeningFence, StringComparison.Ordinal);

    /// <summary>The lines of the block, fences included, one paragraph each.</summary>
    public IReadOnlyList<string> Lines()
    {
        var lines = new List<string>
        {
            OpeningFence,
            "version: " + Version.ToString(CultureInfo.InvariantCulture),
            "role: " + Role,
            "by: " + By,
            "class: " + Class,
            "at: " + At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            "guides: " + string.Join(", ", Guides.Select(guide => guide.ToString("D"))),
        };
        if (Note is { Length: > 0 }) lines.Add("note: " + Note);
        foreach (var row in Rows)
            lines.Add(RowKey + row.Form.Normalize(NormalizationForm.FormC) + Separator +
                (row.WordId?.ToString("D") ?? Absent) + Separator + (row.Readings.Count == 0 ? Absent : string.Join(",", row.Readings)));
        lines.Add(ClosingFence);
        return lines;
    }

    /// <summary>
    /// Reads a block from the paragraph texts of an evidence item, or returns null with the reason. A line it does not know is
    /// ignored, so a later format can add keys; a block with no role, no guide, a bad time or a bad row is not read at all.
    /// </summary>
    public static GuideEvidenceBlock? TryParse(IReadOnlyList<string> paragraphs, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        problem = null;
        if (paragraphs.Count < 2 || !Opens(paragraphs[0])) { problem = "The item does not open with a motif-evidence fence."; return null; }
        string? role = null, by = null, kind = null, note = null;
        DateTimeOffset? at = null;
        var guides = new List<Guid>();
        var rows = new List<GuideEvidenceRow>();
        foreach (var raw in paragraphs.Skip(1))
        {
            var line = raw.Trim();
            if (line == ClosingFence) break;
            if (line.StartsWith(RowKey, StringComparison.Ordinal))
            {
                var parts = line[RowKey.Length..].Split(Separator);
                if (parts.Length != 3 || parts[0].Length == 0) { problem = $"A word line is not 'form | id | readings': {line}"; return null; }
                Guid? word = null;
                if (parts[1] != Absent)
                {
                    if (!Guid.TryParse(parts[1], out var guid)) { problem = $"A word line has a bad wordform id: {line}"; return null; }
                    word = guid;
                }
                var readings = parts[2] == Absent ? [] : parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                rows.Add(new GuideEvidenceRow(parts[0], word, readings));
                continue;
            }
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) continue;
            var value = line[(colon + 2)..].Trim();
            switch (line[..colon])
            {
                case "role": role = value; break;
                case "by": by = value; break;
                case "class": kind = value; break;
                case "note": note = value; break;
                case "at":
                    if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    { problem = $"The batch time is not a time: {value}"; return null; }
                    at = parsed;
                    break;
                case "guides":
                    foreach (var text in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!Guid.TryParse(text, out var guide)) { problem = $"A guide id is not an id: {text}"; return null; }
                        guides.Add(guide);
                    }
                    break;
            }
        }
        if (role is null || by is null || kind is null || at is null || guides.Count == 0)
        { problem = "The block lacks its role, by, class, at or guides line."; return null; }
        return new GuideEvidenceBlock(role, by, kind, at.Value, guides, note, rows);
    }
}
