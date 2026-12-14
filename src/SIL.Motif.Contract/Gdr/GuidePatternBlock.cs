using System.Globalization;
using System.Text.RegularExpressions;

namespace SIL.Motif.Contract.Gdr;

/// <summary>
/// One paragraph of a pattern item as a reader sees it.
/// </summary>
/// <param name="Text">The paragraph's text, links included.</param>
/// <param name="Links">The object each hyperlink run names, in run order.</param>
/// <param name="Residue">The text left when the text of every hyperlink run is removed.</param>
public sealed record GuidePatternLine(string Text, IReadOnlyList<Guid> Links, string Residue);

/// <summary>
/// The fenced <c>motif-pattern</c> block that opens the Discussion of an ambiguity pattern item (#1455, ADR 0044): who stated
/// the pattern, when, the optional narrowing, and the stamp of the Guide section's claim parts when it was stated. FieldWorks
/// is the source of truth; Motif only reads it back. The concurrent forms are not in the block: each is a child item.
/// </summary>
/// <param name="By">Who staged the pattern: the caller identity at staging.</param>
/// <param name="Class"><c>agent</c> or <c>person</c>, as the caller was when it staged the pattern.</param>
/// <param name="At">When the pattern was staged, UTC.</param>
/// <param name="Pos">The category the pattern is narrowed to, or null.</param>
/// <param name="InflClass">The inflection class the pattern is narrowed to, or null.</param>
/// <param name="Slot">The affix slot the pattern is narrowed to, or null.</param>
/// <param name="Stamp">The tagged hash of the owning section's claim parts when the pattern was staged, as <c>c1:&lt;hex&gt;</c>.</param>
/// <param name="Morphemes">The tagged hash of the features, glosses and inflection-class data of every analysis the forms link, when the pattern was staged, as <c>c1:&lt;hex&gt;</c>.</param>
/// <param name="GlossWs">The writing systems the glosses of the linked analyses were in when the pattern was staged, sorted; the morphemes stamp covers only these, so a gloss added in another writing system later does not change it.</param>
/// <param name="Retirement">Who retired the pattern and when, or null while it counts. A retired pattern is kept and counts for nothing.</param>
/// <param name="Reaffirmations">Each time a caller restamped the pattern, oldest first, with the reason given (#1459). Empty for a pattern never reaffirmed.</param>
/// <param name="Approval">The person who approved the pattern and when (#1457), or null while it is only stated. Approval is the person tier; it never changes whether the pattern counts.</param>
public sealed record GuidePatternBlock(string By, string Class, DateTimeOffset At, Guid? Pos, Guid? InflClass, Guid? Slot, string Stamp, string Morphemes, IReadOnlyList<string> GlossWs,
    GuidePatternRetirement? Retirement = null, IReadOnlyList<GuidePatternReaffirmation>? Reaffirmations = null, GuidePatternApproval? Approval = null)
{
    /// <summary>The reaffirmations, never null.</summary>
    public IReadOnlyList<GuidePatternReaffirmation> Reaffirmed => Reaffirmations ?? [];

    /// <summary>Equal when every field is equal; the writing systems compare by value.</summary>
    public bool Equals(GuidePatternBlock? other) =>
        other is not null && By == other.By && Class == other.Class && At == other.At && Pos == other.Pos && InflClass == other.InflClass
        && Slot == other.Slot && Stamp == other.Stamp && Morphemes == other.Morphemes && GlossWs.SequenceEqual(other.GlossWs) && Equals(Retirement, other.Retirement)
        && Reaffirmed.SequenceEqual(other.Reaffirmed) && Equals(Approval, other.Approval);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(HashCode.Combine(By, Class, At, Pos, InflClass, Slot, Stamp, Morphemes), Approval);

    /// <summary>The tag after the opening fence.</summary>
    public const string Tag = "motif-pattern";

    /// <summary>The opening fence line, which also marks a Guide item as an ambiguity pattern.</summary>
    public const string OpeningFence = "```" + Tag;

    /// <summary>The closing fence line.</summary>
    public const string ClosingFence = "```";

    /// <summary>The block's format version, written as <c>version: 1</c>.</summary>
    public const int Version = 1;

    /// <summary>The format version of a block that carries <c>reaffirmed</c> lines (#1459). A new optional key bumps the version, so an older reader fails safe by reading the pattern <c>unreadable</c>.</summary>
    public const int ReaffirmedVersion = 2;

    /// <summary>The format version of a block that carries an <c>approved</c> line (#1457); a new optional key bumps the version.</summary>
    public const int ApprovedVersion = 3;

    /// <summary>The key of the approval line: <c>approved: &lt;by&gt; &lt;time&gt;</c>.</summary>
    public const string ApprovedKey = "approved";

    /// <summary>The block's version for what it carries.</summary>
    public int FormatVersion => Approval is not null ? ApprovedVersion : Reaffirmed.Count > 0 ? ReaffirmedVersion : Version;

    /// <summary>The key of a reaffirmation line: <c>reaffirmed: &lt;time&gt; &lt;by&gt; | &lt;reason&gt;</c>.</summary>
    public const string ReaffirmedKey = "reaffirmed";

    /// <summary>Separates the caller identity from the reason on a <c>reaffirmed:</c> line; the identity may hold spaces but never this.</summary>
    public const string ReaffirmedSeparator = " | ";

    /// <summary>True when <paramref name="text"/> is a non-empty single line: no control character and no line or paragraph separator.</summary>
    public static bool IsOneLine(string text) =>
        text.Length > 0 && text.All(character => !char.IsControl(character) && character is not ('\u2028' or '\u2029'));

    /// <summary>The longest reason a reaffirmation holds, in characters.</summary>
    public const int MaxReasonLength = 200;

    /// <summary>The start of every pattern item's name; with the fence and a section owner it marks the item.</summary>
    public const string NamePrefix = "Ambiguity: ";

    /// <summary>The fewest concurrent forms a pattern holds: one form is no ambiguity.</summary>
    public const int MinForms = 2;

    /// <summary>The separator between the morphemes of a concurrent form's line.</summary>
    public const string FormSeparator = " + ";

    /// <summary>The algorithm tag every stored hash starts with; a changed algorithm gets a new tag, so old stamps stay told apart.</summary>
    public const string HashTag = "c1";

    /// <summary>The line of the one concurrent form that has no morpheme: the alternative that is only the shared morphs.</summary>
    public const string NoneForm = "(none)";

    /// <summary>The key of the gloss writing systems line: ids joined by <c>, </c>, or <see cref="NoGlossWs"/> when no linked sense had a gloss.</summary>
    public const string GlossWsKey = "glossws";

    /// <summary>The value of the gloss writing systems line when there are none.</summary>
    public const string NoGlossWs = "-";

    /// <summary>The key of the retirement line.</summary>
    public const string RetiredKey = "retired";

    private static readonly Regex TaggedHash = new("^c[0-9]+:[0-9a-f]{16}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Whether <paramref name="value"/> is a tagged hash, <c>c&lt;n&gt;:</c> and 16 lower-case hex digits.</summary>
    public static bool IsTaggedHash(string value) => TaggedHash.IsMatch(value);

    /// <summary>The time format of the <c>at</c> and <c>retired</c> lines.</summary>
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>The key of the category narrowing line.</summary>
    public const string PosKey = "pos";

    /// <summary>The key of the inflection class narrowing line.</summary>
    public const string InflClassKey = "inflclass";

    /// <summary>The key of the affix slot narrowing line.</summary>
    public const string SlotKey = "slot";

    /// <summary>Whether <paramref name="firstParagraph"/> opens a pattern block, which is what marks an item as a pattern.</summary>
    public static bool Opens(string? firstParagraph) =>
        firstParagraph is not null && firstParagraph.Trim().Equals(OpeningFence, StringComparison.Ordinal);

    /// <summary>
    /// The lines of the block, fences included, one paragraph each. A narrowing line reads <c>key: label</c>, and the writer links
    /// the label to the object.
    /// </summary>
    /// <param name="label">The text shown for a narrowing object.</param>
    public IReadOnlyList<string> Lines(Func<Guid, string> label)
    {
        ArgumentNullException.ThrowIfNull(label);
        var lines = new List<string>
        {
            OpeningFence,
            "version: " + FormatVersion.ToString(CultureInfo.InvariantCulture),
            "by: " + By,
            "class: " + Class,
            "at: " + At.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture),
        };
        if (Pos is { } pos) lines.Add(PosKey + ": " + label(pos));
        if (InflClass is { } inflClass) lines.Add(InflClassKey + ": " + label(inflClass));
        if (Slot is { } slot) lines.Add(SlotKey + ": " + label(slot));
        lines.Add("stamp: " + Stamp);
        lines.Add("morphemes: " + Morphemes);
        lines.Add(GlossWsKey + ": " + (GlossWs.Count == 0 ? NoGlossWs : string.Join(", ", GlossWs)));
        foreach (var reaffirmation in Reaffirmed) lines.Add(reaffirmation.Line());
        if (Approval is { } approval) lines.Add(approval.Line());
        if (Retirement is { } retirement) lines.Add(retirement.Line());
        lines.Add(ClosingFence);
        return lines;
    }

    /// <summary>
    /// Reads a block from the paragraphs of a pattern item, or returns null with the reason. It never guesses: a line it does
    /// not know, a missing key, a bad time, a narrowing line without exactly one link, or a missing closing fence is a problem.
    /// </summary>
    public static GuidePatternBlock? TryParse(IReadOnlyList<GuidePatternLine> paragraphs, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        problem = null;
        paragraphs = [.. paragraphs.Where((paragraph, at) => at == 0 || paragraph.Text.Trim().Length > 0)];
        if (paragraphs.Count < 2 || !Opens(paragraphs[0].Text)) { problem = "The item does not open with a motif-pattern fence."; return null; }
        string? by = null, kind = null, stamp = null, morphemes = null;
        IReadOnlyList<string>? glossWs = null;
        GuidePatternRetirement? retirement = null;
        GuidePatternApproval? approval = null;
        var reaffirmations = new List<GuidePatternReaffirmation>();
        DateTimeOffset? at = null;
        var version = 0;
        var narrowing = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var closed = false;
        foreach (var paragraph in paragraphs.Skip(1))
        {
            if (closed) { problem = "Text follows the closing fence of the motif-pattern block."; return null; }
            var line = paragraph.Text.Trim();
            if (line == ClosingFence) { closed = true; continue; }
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) { problem = $"A line of the block is not 'key: value': {line}"; return null; }
            var key = line[..colon];
            var value = line[(colon + 2)..].Trim();
            switch (key)
            {
                case "version":
                    if (version != 0 || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedVersion) ||
                        parsedVersion is not (Version or ReaffirmedVersion or ApprovedVersion))
                    { problem = $"The block's version is not {Version}, {ReaffirmedVersion} or {ApprovedVersion}: {value}"; return null; }
                    version = parsedVersion;
                    break;
                case ReaffirmedKey:
                    var first = value.IndexOf(' ');
                    var bar = first < 0 ? -1 : value.IndexOf(ReaffirmedSeparator, first + 1, StringComparison.Ordinal);
                    if (first <= 0 || bar < 0 || !TryParseTime(value[..first], out var reaffirmedAt) || value[(first + 1)..bar].Trim().Length == 0 ||
                        value[(bar + ReaffirmedSeparator.Length)..].Trim().Length == 0)
                    { problem = $"The reaffirmed line is not 'time by | reason': {value}"; return null; }
                    reaffirmations.Add(new GuidePatternReaffirmation(value[(first + 1)..bar].Trim(), reaffirmedAt, value[(bar + ReaffirmedSeparator.Length)..].Trim()));
                    break;
                case ApprovedKey when approval is null:
                    var approvedGap = value.LastIndexOf(' ');
                    if (approvedGap <= 0 || !TryParseTime(value[(approvedGap + 1)..], out var approvedAt)) { problem = $"The approved line is not 'by time': {value}"; return null; }
                    approval = new GuidePatternApproval(value[..approvedGap].Trim(), approvedAt);
                    break;
                case "by" when by is null && value.Length > 0: by = value; break;
                case "class" when kind is null && value is AgentClass or PersonClass: kind = value; break;
                case "stamp" when stamp is null:
                    if (!IsTaggedHash(value)) { problem = $"The stamp is not a tagged hash like {HashTag}:0123456789abcdef: {value}"; return null; }
                    stamp = value;
                    break;
                case "morphemes" when morphemes is null:
                    if (!IsTaggedHash(value)) { problem = $"The morphemes line is not a tagged hash like {HashTag}:0123456789abcdef: {value}"; return null; }
                    morphemes = value;
                    break;
                case GlossWsKey when glossWs is null && value.Length > 0:
                    glossWs = value == NoGlossWs ? [] : [.. value.Split(", ")];
                    break;
                case "at" when at is null:
                    if (!TryParseTime(value, out var parsed)) { problem = $"The pattern time is not a time: {value}"; return null; }
                    at = parsed;
                    break;
                case RetiredKey:
                    // Two clones may each retire the pattern, and each adds a line: the first is kept.
                    var gap = value.LastIndexOf(' ');
                    if (gap <= 0 || !TryParseTime(value[(gap + 1)..], out var retiredAt)) { problem = $"The retired line is not 'by time': {value}"; return null; }
                    retirement ??= new GuidePatternRetirement(value[..gap].Trim(), retiredAt);
                    break;
                case PosKey or InflClassKey or SlotKey:
                    if (narrowing.ContainsKey(key) || paragraph.Links.Count != 1)
                    { problem = $"The {key} line needs exactly one link and may appear once: {line}"; return null; }
                    narrowing[key] = paragraph.Links[0];
                    break;
                default:
                    problem = $"A line of the block is not one this format knows, or repeats a key: {line}";
                    return null;
            }
        }
        if (!closed) { problem = "The motif-pattern block has no closing fence."; return null; }
        if (reaffirmations.Count > 0 && version < ReaffirmedVersion)
        { problem = $"A reaffirmed line needs version {ReaffirmedVersion} or later."; return null; }
        if (approval is not null && version != ApprovedVersion)
        { problem = $"An approved line needs version {ApprovedVersion}."; return null; }
        if (version == 0 || by is null || kind is null || at is null || stamp is null || morphemes is null || glossWs is null)
        { problem = "The block lacks its version, by, class, at, stamp, morphemes or glossws line."; return null; }
        return new GuidePatternBlock(by, kind, at.Value, narrowing.TryGetValue(PosKey, out var pos) ? pos : null,
            narrowing.TryGetValue(InflClassKey, out var inflClass) ? inflClass : null,
            narrowing.TryGetValue(SlotKey, out var slot) ? slot : null, stamp, morphemes, glossWs, retirement, reaffirmations, approval);
    }

    private static bool TryParseTime(string value, out DateTimeOffset time) =>
        DateTimeOffset.TryParseExact(value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);

    /// <summary>
    /// Reads the morphemes of a concurrent form's line, in surface order, or returns null with the reason. The line is one or more
    /// links to morphological analyses separated by <see cref="FormSeparator"/> and nothing else.
    /// </summary>
    public static IReadOnlyList<Guid>? TryParseForm(IReadOnlyList<GuidePatternLine> paragraphs, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        problem = null;
        paragraphs = [.. paragraphs.Where(paragraph => paragraph.Text.Trim().Length > 0)];
        if (paragraphs.Count == 1 && paragraphs[0].Links.Count == 0 && paragraphs[0].Text.Trim() == NoneForm) return [];
        if (paragraphs.Count != 1) { problem = $"A concurrent form holds one line of links; this one holds {paragraphs.Count} paragraph(s)."; return null; }
        var line = paragraphs[0];
        if (line.Links.Count == 0) { problem = "The form's line has no links."; return null; }
        var separators = line.Residue.Replace("+", "", StringComparison.Ordinal).Trim();
        if (separators.Length > 0 || line.Residue.Count(c => c == '+') != line.Links.Count - 1)
        { problem = $"The form's line is not links joined by '+': {line.Text}"; return null; }
        return line.Links;
    }

    /// <summary>The caller class of an agent.</summary>
    public const string AgentClass = "agent";

    /// <summary>The caller class of a person.</summary>
    public const string PersonClass = "person";
}

/// <summary>Who retired a pattern and when: the <c>retired: &lt;by&gt; &lt;time&gt;</c> line of its block.</summary>
/// <param name="By">The caller identity that retired it.</param>
/// <param name="At">When, UTC.</param>
public sealed record GuidePatternRetirement(string By, DateTimeOffset At)
{
    /// <summary>The block line.</summary>
    public string Line() => GuidePatternBlock.RetiredKey + ": " + By + " " + At.UtcDateTime.ToString(GuidePatternBlock.TimeFormat, CultureInfo.InvariantCulture);
}

/// <summary>One restamp of a pattern: who reaffirmed it, when, and the one-line reason, the <c>reaffirmed: &lt;by&gt; &lt;time&gt; &lt;reason&gt;</c> line of its block (#1459).</summary>
/// <param name="By">The caller identity that reaffirmed it; it may hold spaces, never the separator <c>" | "</c>.</param>
/// <param name="At">When, UTC.</param>
/// <param name="Reason">The required one-line reason.</param>
public sealed record GuidePatternReaffirmation(string By, DateTimeOffset At, string Reason)
{
    /// <summary>The block line.</summary>
    public string Line() => GuidePatternBlock.ReaffirmedKey + ": " + At.UtcDateTime.ToString(GuidePatternBlock.TimeFormat, CultureInfo.InvariantCulture) + " " + By + GuidePatternBlock.ReaffirmedSeparator + Reason;
}

/// <summary>Who approved a pattern and when: the <c>approved: &lt;by&gt; &lt;time&gt;</c> line of its block (#1457). Only a person records one.</summary>
/// <param name="By">The caller identity that approved it.</param>
/// <param name="At">When, UTC.</param>
public sealed record GuidePatternApproval(string By, DateTimeOffset At)
{
    /// <summary>The block line.</summary>
    public string Line() => GuidePatternBlock.ApprovedKey + ": " + By + " " + At.UtcDateTime.ToString(GuidePatternBlock.TimeFormat, CultureInfo.InvariantCulture);
}
