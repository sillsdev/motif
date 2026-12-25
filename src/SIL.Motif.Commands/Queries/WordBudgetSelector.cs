using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Commands.Queries;

/// <summary>The outcome of ordering and capping a run's candidate words against a <see cref="MaxWordsLimit"/>.</summary>
/// <param name="Selected">The words to parse (plus any free words), in deterministic selection order.</param>
/// <param name="NotParsed">The words left unparsed by the budget, in canonical ordinal order.</param>
/// <param name="ExplicitCount">How many explicitly named words were included unconditionally.</param>
/// <param name="FreeCount">How many words cost nothing toward the limit (already valid or settled without parsing).</param>
/// <param name="Seed">The seed used for the deterministic random half of tier (e).</param>
/// <param name="Limit">The limit applied.</param>
internal sealed record WordBudgetSelection(
    IReadOnlyList<string> Selected,
    IReadOnlyList<string> NotParsed,
    int ExplicitCount,
    int FreeCount,
    long Seed,
    MaxWordsLimit Limit)
{
    /// <summary>True when at least one candidate word was left unparsed.</summary>
    public bool IsLimited => NotParsed.Count > 0;

    /// <summary>Summary metadata for text and JSON responses.</summary>
    public MaxWordsReport ToReport(bool saved = true) => new(
        Limit.ToArgument(),
        Seed,
        Selected.Count,
        NotParsed.Count,
        Selected.Count + NotParsed.Count,
        ExplicitCount,
        IsLimited,
        saved);
}

/// <summary>
/// Orders candidate words for a <c>max-words</c> budget (Slice 1 of #2017, without (b)):
/// (a) explicitly named words (always parsed, even when exceeding N),
/// (c) words whose screen answer differs between two sides,
/// (d) words with two or more readings now (ambiguity),
/// (e) a deterministic sample of the rest: half highest-frequency first, half random by recorded seed.
/// Free words (such as valid cached rows or words settled by the screen) cost nothing toward N.
/// </summary>
internal static class WordBudgetSelector
{
    /// <summary>Selects words from <paramref name="candidates"/> under <paramref name="limit"/>.</summary>
    internal static WordBudgetSelection Select(
        IReadOnlyList<(string Word, long Frequency)> candidates,
        MaxWordsLimit limit,
        IReadOnlySet<string>? explicitWords = null,
        IReadOnlySet<string>? screenDiffers = null,
        IReadOnlySet<string>? ambiguous = null,
        IReadOnlySet<string>? freeWords = null,
        long seed = 0)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(limit);

        // Deduplicate while keeping the highest known frequency per word.
        var byWord = new Dictionary<string, long>(StringComparer.Ordinal);
        var order = new List<string>(candidates.Count);
        foreach (var (word, frequency) in candidates)
        {
            if (byWord.TryGetValue(word, out var existing))
            {
                if (frequency > existing) byWord[word] = frequency;
            }
            else
            {
                byWord[word] = frequency;
                order.Add(word);
            }
        }

        if (limit.IsAll)
        {
            var explicitCountAll = explicitWords is null ? 0 : order.Count(explicitWords.Contains);
            var freeCountAll = freeWords is null ? 0 : order.Count(freeWords.Contains);
            return new WordBudgetSelection(order, [], explicitCountAll, freeCountAll, seed, limit);
        }

        var budget = limit.Count!.Value;
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        var selected = new List<string>(Math.Min(order.Count, budget));
        var explicitCount = 0;
        var freeCount = 0;
        var spent = 0;

        bool IsFree(string word) => freeWords?.Contains(word) == true;

        void Take(string word, bool ignoreBudget = false)
        {
            if (!chosen.Add(word)) return;
            selected.Add(word);
            if (IsFree(word)) freeCount++;
            else if (!ignoreBudget || spent < budget) spent++;
            else spent++;
        }

        // (a) Explicitly named words: ALWAYS included, even when their count exceeds N.
        if (explicitWords is { Count: > 0 })
        {
            foreach (var word in order)
            {
                if (!explicitWords.Contains(word)) continue;
                if (chosen.Add(word))
                {
                    selected.Add(word);
                    explicitCount++;
                    if (IsFree(word)) freeCount++;
                    else spent++;
                }
            }
        }

        // Free words cost nothing toward N, so keep them regardless of remaining budget.
        if (freeWords is { Count: > 0 })
        {
            foreach (var word in order)
            {
                if (IsFree(word) && !chosen.Contains(word))
                    Take(word);
            }
        }

        var remaining = Math.Max(0, budget - spent);

        // (c) Words whose screen answer differs between two sides.
        if (remaining > 0 && screenDiffers is { Count: > 0 })
        {
            foreach (var word in order
                .Where(word => !chosen.Contains(word) && screenDiffers.Contains(word))
                .OrderByDescending(word => byWord[word])
                .ThenBy(word => word, StringComparer.Ordinal))
            {
                if (remaining == 0) break;
                chosen.Add(word);
                selected.Add(word);
                spent++;
                remaining--;
            }
        }

        // (d) Words with two or more readings now (ambiguity).
        if (remaining > 0 && ambiguous is { Count: > 0 })
        {
            foreach (var word in order
                .Where(word => !chosen.Contains(word) && ambiguous.Contains(word))
                .OrderByDescending(word => byWord[word])
                .ThenBy(word => word, StringComparer.Ordinal))
            {
                if (remaining == 0) break;
                chosen.Add(word);
                selected.Add(word);
                spent++;
                remaining--;
            }
        }

        // (e) Remaining words: half highest-frequency first, half random with the recorded seed.
        if (remaining > 0)
        {
            var rest = order.Where(word => !chosen.Contains(word)).ToList();
            if (rest.Count <= remaining)
            {
                foreach (var word in rest)
                {
                    chosen.Add(word);
                    selected.Add(word);
                }
            }
            else
            {
                var freqQuota = (remaining + 1) / 2;
                var randQuota = remaining - freqQuota;

                foreach (var word in rest
                    .OrderByDescending(word => byWord[word])
                    .ThenBy(word => word, StringComparer.Ordinal)
                    .Take(freqQuota))
                {
                    chosen.Add(word);
                    selected.Add(word);
                }

                if (randQuota > 0)
                {
                    foreach (var word in rest
                        .Where(word => !chosen.Contains(word))
                        .OrderBy(word => SampleHash(seed, word))
                        .ThenBy(word => word, StringComparer.Ordinal)
                        .Take(randQuota))
                    {
                        chosen.Add(word);
                        selected.Add(word);
                    }
                }
            }
        }

        var notParsed = order.Where(word => !chosen.Contains(word)).Order(StringComparer.Ordinal).ToArray();
        return new WordBudgetSelection(selected, notParsed, explicitCount, freeCount, seed, limit);
    }

    // Matches CorpusFormsQuery.Sample: deterministic across runs and independent of input order.
    private static ulong SampleHash(long seed, string form)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            seed.ToString(CultureInfo.InvariantCulture) + "\0" + form));
        return BinaryPrimitives.ReadUInt64BigEndian(bytes);
    }
}
