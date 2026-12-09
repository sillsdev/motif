using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>One Grammar Guide section a Proposal affects.</summary>
/// <param name="Id">The section's canonical id.</param>
/// <param name="Number">The section's <c>GDR-n</c>; empty when it has none.</param>
/// <param name="Title">The section's name.</param>
/// <param name="Edited">Whether the Proposal itself edits the section, rather than only changing an object the section describes.</param>
public sealed record AffectedGuideSection(string Id, string Number, string Title, bool Edited);

/// <summary>
/// The Guide sections a Proposal affects (#1282): those whose Discussion links an object its operations change, or an owner of it,
/// and those it edits. One answer in Dry Run, <c>proposal show</c>, the Trial report and <c>query guide --affected</c>; an empty list
/// means the Proposal touches nothing the Guide cites.
/// </summary>
/// <param name="Total">How many sections are affected; never cut.</param>
/// <param name="Sections">The first sections in outline order, at most <see cref="Shown"/>.</param>
/// <param name="Next">The command that lists them all, with the objects each is affected through; null when every section is listed here.</param>
/// <param name="Unavailable">Why the Guide could not be read, such as no saved project; null otherwise, and then <paramref name="Sections"/> is the answer.</param>
public sealed record GuideSectionsAffected(
    int Total,
    IReadOnlyList<AffectedGuideSection> Sections,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Next = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unavailable = null)
{
    /// <summary>The most sections an embedded answer lists; the rest come from the query.</summary>
    public const int Shown = 20;

    /// <summary>One line for a text view: the sections by number (or title), edited ones marked.</summary>
    public string ToText()
    {
        if (Unavailable is not null) return "Guide sections affected: not read (" + Unavailable + ")";
        if (Total == 0) return "Guide sections affected: none";
        var names = string.Join(", ", Sections.Select(section =>
            (section.Number.Length > 0 ? section.Number : section.Title) + (section.Edited ? " (edited)" : "")));
        return $"Guide sections affected ({Total}): {names}" + (Next is null ? "" : $"; all: {Next}");
    }
}
