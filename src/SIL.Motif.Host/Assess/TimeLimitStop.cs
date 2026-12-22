using System.Globalization;

namespace SIL.Motif.Host.Assess;

/// <summary>What a Trial says when its time limit stops a parse.</summary>
internal static class TimeLimitStop
{
    // A longer run than a day is not worth suggesting; the words have to be split.
    private const int LongestSuggestedSeconds = 24 * 60 * 60;

    /// <param name="limit">The time limit that fired.</param>
    /// <param name="done">Parser spellings with a finished first parse.</param>
    /// <param name="total">Parser spellings to parse.</param>
    /// <param name="parsing">How long the parser had run, or <see langword="null"/> when it had not started.</param>
    /// <param name="pastFirstPass">Whether the time ran out after a first pass, in work that reports no words.</param>
    /// <param name="secondPass">Whether words stopped at the work limit are parsed again.</param>
    internal static string Message(TimeSpan limit, int done, int total, TimeSpan? parsing, bool pastFirstPass, bool secondPass)
    {
        const string larger = " Run it again with a larger `motif trial --max-seconds <seconds>`.";
        var head = string.Create(CultureInfo.InvariantCulture,
            $"Parsing stopped at the time limit of {limit.TotalSeconds:0} seconds: ");
        const string saved = " No Assessment was saved.";
        if (parsing is not { } spent) return head + "parsing had not started." + saved + larger;

        var notDone = Math.Max(0, total - done);
        var stopped = head + string.Create(CultureInfo.InvariantCulture, $"{done} words done, {notDone} not done.") + saved;
        if (pastFirstPass || (total > 0 && notDone == 0))
            return stopped + " The first pass had finished when the time ran out, and the work after it has no measured " +
                "rate, so there is no estimate." + larger;
        // Words run in input order, so a few slow early ones must not set the whole list's rate.
        if (done < Math.Max(1, Math.Min(100, (total + 9) / 10)))
            return stopped + " Too few words were done to measure a rate, so there is no estimate." + larger;

        var wholeRun = limit.TotalSeconds + notDone * spent.TotalSeconds / done;
        var suggested = Math.Ceiling(wholeRun * 1.25 / 300) * 300;
        if (suggested > LongestSuggestedSeconds)
            return stopped + " At the measured rate the whole run would need a limit over 24 hours: the word list is " +
                "too large for one run, so parse fewer words.";
        return stopped + string.Create(CultureInfo.InvariantCulture,
            $" Run it again with `motif trial --max-seconds {suggested:0}`. That is an estimate: the whole run at the measured rate, times 1.25, rounded up to 5 minutes.") +
            (secondPass ? " It leaves out the second pass for words stopped at the work limit." : "");
    }
}
