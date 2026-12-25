using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>One Grammar Guide section a Proposal affects.</summary>
/// <param name="Id">The section's canonical id.</param>
/// <param name="Number">The section number; empty when it has none.</param>
/// <param name="Title">The section's name.</param>
/// <param name="Reason"><c>created</c> or <c>changed</c> when the Proposal itself adds, edits, moves or deletes the section, <c>reaffirmed</c> when it reaffirms a pattern in the section, <c>links-changed-object</c> when it only changes an object the section links or an owner/sibling of one.</param>
/// <param name="AddedCount">How many operations created objects affecting this section when known; omitted when zero.</param>
/// <param name="ChangedCount">How many operations edited or deleted objects affecting this section when known; omitted when zero.</param>
public sealed record AffectedGuideSection(
    string Id,
    string Number,
    string Title,
    string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int AddedCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int ChangedCount = 0);

/// <summary>
/// The Guide sections a Proposal affects (#1282): those whose Discussion links an object its operations change, or an owner of it,
/// and those it creates or edits. One answer in Dry Run, <c>proposal show</c>, the Trial report and <c>query guide --affected</c>; an empty list
/// means the Proposal touches nothing the Guide cites.
/// </summary>
/// <param name="Total">How many sections are affected; never cut.</param>
/// <param name="Sections">The first sections in outline order, at most <see cref="Shown"/> when embedded; every affected section in <c>show --out</c>.</param>
/// <param name="Next">The command that lists them all, with the objects each is affected through; null when every section is listed here.</param>
/// <param name="GuideState">Which Guide the links were joined from, and what that leaves out; always present.</param>
/// <param name="Unavailable">Why the Guide could not be read, such as no saved project; null otherwise, and then <paramref name="Sections"/> is the answer.</param>
public sealed record GuideSectionsAffected(
    int Total,
    IReadOnlyList<AffectedGuideSection> Sections,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Next = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unavailable = null,
    string GuideState = GuideSectionsAffected.BaselineState)
{
    /// <summary>The Guide state every list is joined from: links a Proposal adds to a section are not read until the Guide is read at the Proposal's state.</summary>
    public const string BaselineState = "baseline; links this Proposal adds are not followed";

    /// <summary>The most sections an embedded answer lists; the rest come from the query.</summary>
    public const int Shown = 20;

    /// <summary>A text view: the sections by number (or title), created and changed ones marked, then the Guide state.</summary>
    public string ToText()
    {
        var state = "\nguideState: " + GuideState;
        if (Unavailable is not null) return "Guide sections affected: not read (" + Unavailable + ")" + state;
        if (Total == 0) return "Guide sections affected: none" + state;
        var names = string.Join(", ", Sections.Select(FormatSection));
        return $"Guide sections affected ({Total}): {names}" + (Next is null ? "" : $"; all: {Next}") + state;
    }

    private static string FormatSection(AffectedGuideSection section)
    {
        var label = section.Number.Length > 0 ? section.Number : section.Title;
        if (section.Reason != "links-changed-object") return $"{label} ({section.Reason})";
        var counts = (section.AddedCount, section.ChangedCount) switch
        {
            ( > 0, > 0) => $": {section.AddedCount} added, {section.ChangedCount} changed",
            ( > 0, 0) => $": {section.AddedCount} added",
            (0, > 0) => $": {section.ChangedCount} changed",
            _ => "",
        };
        return $"{label} (left as it is{counts})";
    }
}
