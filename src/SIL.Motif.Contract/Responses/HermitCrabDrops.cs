using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Contract.Responses;

/// <summary>A stem or affix form that FieldWorks's HermitCrab leaves out when it loads the grammar.</summary>
/// <param name="EntryId">The lexical entry's id in Motif's portable form.</param>
/// <param name="Headword">The entry's headword.</param>
/// <param name="Form">The allomorph's form as stored.</param>
/// <param name="Affix">True for an affix or clitic rule form, false for a stem.</param>
/// <param name="Letter">The first character of the form that no phoneme spelling or boundary marker covers.</param>
public sealed record HermitCrabDroppedForm(string EntryId, string Headword, string Form, bool Affix, string Letter);

/// <summary>
/// The forms a Draft puts out of HermitCrab's reach. Motif and PanGloss read them by the project's own spelling, so
/// the list is advice only.
/// </summary>
/// <param name="Introduced">The forms the Draft adds or makes unreadable to HermitCrab, at most <see cref="MaxListed"/>.</param>
/// <param name="AlreadyThere">How many such forms the project had and still has.</param>
public sealed record HermitCrabDrops(IReadOnlyList<HermitCrabDroppedForm> Introduced, int AlreadyThere)
{
    /// <summary>How many introduced forms were left out of <see cref="Introduced"/>.</summary>
    public int Omitted { get; init; }

    public const int MaxListed = 25;

    /// <summary>What a user can do about it in FieldWorks.</summary>
    public const string WayOut =
        "In FieldWorks, add the letter to the spellings of a phoneme, or respell the entry.";

    /// <summary>The lines a text report prints.</summary>
    public IReadOnlyList<string> Describe()
    {
        var lines = new List<string>
        {
            $"Forms FieldWorks's HermitCrab would drop because of the Draft: {Introduced.Count + Omitted}",
        };
        lines.AddRange(Introduced.Select(form =>
            $"  {(form.Affix ? "affix" : "stem")} '{form.Form}' of {form.Headword}: no phoneme is spelled '{form.Letter}'"));
        if (Omitted > 0) lines.Add($"  and {Omitted} more");
        if (AlreadyThere > 0) lines.Add($"  {AlreadyThere} such form(s) were already in the project.");
        lines.Add("  " + WayOut);
        return lines;
    }
}
