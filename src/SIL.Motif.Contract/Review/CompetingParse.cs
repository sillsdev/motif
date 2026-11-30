namespace SIL.Motif.Contract.Review;

/// <summary>
/// The one definition of a new competing parse: an approved word whose after-state has more unapproved Reading identities
/// than its before-state, counting from zero parses. The App's difference view, the Trial Reading delta, the Trial gate
/// verdict and the held words of a Trial report all judge with it.
/// </summary>
public static class CompetingParse
{
    /// <summary>The class name in the Reading delta, the gate findings and the rows a Trial writes.</summary>
    public const string Name = "new-competing-parse";

    /// <summary>Whether an approved word gained an unapproved Reading.</summary>
    /// <param name="unapprovedBefore">The unapproved Reading identities of the before-state.</param>
    /// <param name="unapprovedAfter">The unapproved Reading identities of the after-state.</param>
    public static bool Gains(long unapprovedBefore, long unapprovedAfter) => unapprovedAfter > unapprovedBefore;

    /// <summary>The Reading identities that no approval accounts for.</summary>
    public static long Unapproved(long identities, long approvedMatched) => Math.Max(0, identities - approvedMatched);

    /// <summary>
    /// Whether an approved word of a Reading delta gained an unapproved Reading. A delta holds no approvals, so the
    /// word's Baseline Readings are its approved reference and every Reading it gains beyond those it retires (a swap or a sense-resolution change adds none) is
    /// unapproved; a word with no Baseline Reading has no reference and is judged by the Trial report's held words.
    /// </summary>
    public static bool Gains(ReadingDeltaForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return form.BeforeCount > 0 && Gains(0, form.Added.Sum(item => item.Count) - form.Retired.Sum(item => item.Count));
    }
}
