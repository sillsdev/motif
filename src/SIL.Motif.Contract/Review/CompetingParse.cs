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
    /// Whether an approved (gold) word of a Reading delta is doubled: it keeps every Reading it had and has more after, as
    /// the lane gate counts it. A delta holds no approvals, so a word that parsed before takes its Baseline Readings as the
    /// approved reference and every Reading it gains is unapproved. A swap, or a word that retires any Reading, is not
    /// doubled: partial loss judges it. A word that parsed nothing before has no reference, so the caller gives how many
    /// approved Readings the word has (from the Trial's frozen inputs) and the rest are unapproved.
    /// </summary>
    /// <param name="form">The word's delta.</param>
    /// <param name="approvedReadings">The approved Readings of a word with no Baseline Reading, or null when unknown.</param>
    public static bool Gains(ReadingDeltaForm form, long? approvedReadings = null)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (form.BeforeCount > 0)
            return form.Retired.Count == 0 && Gains(0, form.AfterCount - form.BeforeCount);
        return approvedReadings is { } approved && Gains(0, Unapproved(form.AfterCount, approved));
    }

    /// <summary>
    /// Reads an expect-gold-doubled file: one word per line, a tab, then the reason, which is required. The words are NFC.
    /// </summary>
    /// <param name="lines">The file's lines; blank lines are skipped.</param>
    /// <returns>The words with their reasons, or the message of the first line that is not a declaration.</returns>
    public static (IReadOnlyList<(string Word, string Reason)> Waivers, string? Error) ParseWaivers(IReadOnlyList<string>? lines)
    {
        var waivers = new List<(string, string)>();
        for (var index = 0; index < (lines?.Count ?? 0); index++)
        {
            if (string.IsNullOrWhiteSpace(lines![index])) continue;
            var parts = lines[index].Split('\t', 2);
            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                return ([], $"--expect-gold-doubled line {index + 1}: each line is word<TAB>reason and the reason is required.");
            var word = parts[0].Trim().Normalize(System.Text.NormalizationForm.FormC);
            if (waivers.Any(item => item.Item1 == word)) return ([], $"--expect-gold-doubled line {index + 1}: {word} is declared twice.");
            waivers.Add((word, parts[1].Trim()));
        }
        return (waivers, null);
    }
}
