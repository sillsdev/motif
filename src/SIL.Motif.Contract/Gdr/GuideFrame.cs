using System.Text;
using System.Text.RegularExpressions;

namespace SIL.Motif.Contract.Gdr;

/// <summary>One name the Frame lists, with the kind of grammar object it says the name is.</summary>
/// <param name="Kind">One of <see cref="GuideFrame.Kinds"/>.</param>
/// <param name="Name">The name, in NFC.</param>
public sealed record GuideFrameEntry(string Kind, string Name);

/// <summary>
/// The Frame part of a Grammar Guide: one bullet per grammar object it names, written as
/// <c>- Noun (word class)</c>. A paragraph that does not end in a kind in brackets is prose and names nothing.
/// </summary>
public sealed partial class GuideFrame
{
    /// <summary>The kinds of object the Frame names, in the order the Frame lists them.</summary>
    public static IReadOnlyList<string> Kinds { get; } = ["word class", "slot", "class", "phoneme", "gloss"];

    private GuideFrame(IReadOnlyList<GuideFrameEntry> entries) => Entries = entries;

    /// <summary>The entries, in Guide order, each (kind, name) once.</summary>
    public IReadOnlyList<GuideFrameEntry> Entries { get; }

    /// <summary>Reads the entries from the paragraphs of the Frame part and its sections.</summary>
    public static GuideFrame Parse(IEnumerable<string> paragraphs)
    {
        ArgumentNullException.ThrowIfNull(paragraphs);
        var seen = new HashSet<GuideFrameEntry>();
        var entries = new List<GuideFrameEntry>();
        foreach (var paragraph in paragraphs)
        {
            // Strip at most one bullet marker followed by whitespace so names like '-' or '-a' survive.
            var line = paragraph.Trim();
            if (line.Length >= 2 && line[0] is '-' or '*' or '•' && char.IsWhiteSpace(line[1]))
                line = line[1..].TrimStart();
            var match = EntryPattern().Match(line);
            if (!match.Success) continue;
            var name = match.Groups["name"].Value.Trim().Normalize(NormalizationForm.FormC);
            var kind = Kinds.First(item => string.Equals(item, match.Groups["kind"].Value, StringComparison.OrdinalIgnoreCase));
            var entry = new GuideFrameEntry(kind, name);
            if (name.Length > 0 && seen.Add(entry)) entries.Add(entry);
        }
        return new GuideFrame(entries);
    }

    /// <summary>Whether a Guide part with this title is the Frame.</summary>
    public static bool IsFrameTitle(string? title) =>
        string.Equals(title?.Trim(), GdrTemplate.FramePartTitle, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(?<name>.+)\s\((?<kind>word class|slot|class|phoneme|gloss)\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EntryPattern();
}
