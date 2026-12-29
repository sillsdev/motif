namespace SIL.Motif.Contract.Review;

/// <summary>
/// The definition of a new competing parse: an approved word whose after-state has more unapproved Reading identities
/// than its before-state. The App's difference view, the Trial Reading delta and the Trial gate verdict judge with it.
/// The held words of a Trial report also hold a word that retires a Reading but keeps at least one Baseline Reading,
/// gains more Readings and has an exact identity on every Reading; the delta judges that word as a partial loss.
/// </summary>
public static class CompetingParse
{
    /// <summary>The class name in the Reading delta, the gate findings and the rows a Trial writes.</summary>
    public const string Name = "new-competing-parse";

    /// <summary>Whether an approved word gained an unapproved Reading.</summary>
    /// <param name="unapprovedBefore">The unapproved Reading identities of the before-state.</param>
    /// <param name="unapprovedAfter">The unapproved Reading identities of the after-state.</param>
    public static bool Gains(long unapprovedBefore, long unapprovedAfter) => unapprovedAfter > unapprovedBefore;

    /// <summary>Whether a set role is a gold set: a word of one is held to the competing-parse rule, approved or not.</summary>
    public static bool IsGoldRole(string role) => role is "reference" or "regression";

    /// <summary>The Reading identities that no approval accounts for.</summary>
    public static long Unapproved(long identities, long approvedMatched) => Math.Max(0, identities - approvedMatched);

    /// <summary>
    /// Whether an approved (gold) word of a Reading delta is doubled: it parsed before, keeps every Reading it had and has
    /// more after, as the lane gate counts it. A delta holds no approvals, so the Baseline Readings are the approved
    /// reference and every Reading gained is unapproved. A swap, or a word that retires any Reading, is not doubled here: partial
    /// loss judges it (the Trial report's hold is wider; see the type remarks). A word that parsed nothing before has gained its first parse, which is never a competing parse.
    /// </summary>
    /// <param name="form">The word's delta.</param>
    public static bool Gains(ReadingDeltaForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return form.BeforeCount > 0 && form.Retired.Count == 0 && Gains(0, form.AfterCount - form.BeforeCount);
    }

    /// <summary>
    /// Reads an expect-gold-doubled or expect-open file: one word per line, a tab, then the reason, which is required. The words are NFC.
    /// </summary>
    /// <param name="lines">The file's lines; blank lines are skipped.</param>
    /// <param name="flag">The flag the file was given to, named in the message.</param>
    /// <returns>The words with their reasons, or the message of the first line that is not a declaration.</returns>
    public static (IReadOnlyList<(string Word, string Reason)> Waivers, string? Error) ParseWaivers(
        IReadOnlyList<string>? lines, string flag = "--expect-gold-doubled")
    {
        var waivers = new List<(string, string)>();
        var sawContentLine = false;
        for (var index = 0; index < (lines?.Count ?? 0); index++)
        {
            if (string.IsNullOrWhiteSpace(lines![index])) continue;
            var parts = lines[index].Split('\t', 2);
            if (!sawContentLine && parts.Length == 2 &&
                parts[0].Trim().Equals("word", StringComparison.OrdinalIgnoreCase) &&
                parts[1].Trim().Equals("reason", StringComparison.OrdinalIgnoreCase))
            {
                sawContentLine = true;
                continue;
            }
            sawContentLine = true;
            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                return ([], $"{flag} line {index + 1}: each line is word<TAB>reason and the reason is required.");
            var word = parts[0].Trim().Normalize(System.Text.NormalizationForm.FormC);
            if (waivers.Any(item => item.Item1 == word)) return ([], $"{flag} line {index + 1}: {word} is declared twice.");
            waivers.Add((word, parts[1].Trim()));
        }
        return (waivers, null);
    }
}
