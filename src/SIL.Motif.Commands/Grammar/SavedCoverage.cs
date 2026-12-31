using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Grammar;

/// <summary>What is saved about one word: a measurement's row and its run, or else the standing an Apply recorded.</summary>
internal sealed record SavedWord(char Standing, AssessedWord? Row, AssessmentRecord? Run)
{
    /// <summary>Lower is better: a result, then a search the clock or memory stopped, then a word not parsed.</summary>
    internal int Rank => Standing switch { CoverageWord.StoppedByClock => 1, CoverageWord.Skipped => 2, _ => 0 };
}

/// <summary>
/// The one choice of saved figures for words on one grammar, parser build and work limit, which Apply's coverage and
/// grammar progress both make. A result beats a search stopped by the clock, even an older one; among equals the newest
/// row wins, and a row wins over an Apply's record.
/// </summary>
/// <param name="Words">The wanted words with something saved, by word.</param>
/// <param name="Held">Every saved Apply record, matching or not.</param>
/// <param name="Lost">Apply records whose word states are gone.</param>
/// <param name="State">The Apply record that supplied a word, or null when none did.</param>
internal sealed record SavedCoverage(IReadOnlyDictionary<string, SavedWord> Words, IReadOnlyList<CoverageState> Held,
    int Lost, CoverageState? State)
{
    internal static SavedCoverage Read(MotifDatabase database, GrammarCoverage.WordList list,
        IReadOnlySet<string> wanted, string grammar, string parser, long? workLimit)
    {
        var repository = new AssessmentRepository(database);
        var found = new Dictionary<string, SavedWord>(StringComparer.Ordinal);
        if (wanted.Count > 0)
            TakeRows(repository, repository.ListByGrammar(grammar, parser, PanGlossInterfaceVersions.GrammarDigestSemantics),
                header => GrammarProgressCommand.ReadLimits(header).Work == workLimit, wanted, found);
        if (found.Count == wanted.Count && found.Values.All(word => word.Rank == 0))
            return new SavedCoverage(found, [], 0, null);
        using var connection = database.OpenConnection();
        var held = CoverageStateStore.Read(connection, out var lost);
        var state = held.FirstOrDefault(item => item.Grammar == grammar && item.Parser == parser &&
            item.WorkLimit == workLimit && item.List == list.Hash && item.Words.Length == list.Words.Count);
        CoverageState? used = null;
        for (var at = 0; state is not null && at < list.Words.Count; at++)
        {
            if (!wanted.Contains(list.Words[at])) continue;
            var recorded = new SavedWord(state.Words[at], null, null);
            if (found.TryGetValue(list.Words[at], out var row) && row.Rank <= recorded.Rank) continue;
            found[list.Words[at]] = recorded;
            used = state;
        }
        return new SavedCoverage(found, held, lost, used);
    }

    /// <summary>Takes each wanted word's best row from runs listed newest first.</summary>
    internal static void TakeRows(AssessmentRepository repository, IEnumerable<string> newestFirst,
        Func<AssessmentRecord, bool> counts, IReadOnlySet<string> wanted, Dictionary<string, SavedWord> into)
    {
        var settled = into.Values.Count(word => word.Rank == 0);
        foreach (var id in newestFirst)
        {
            if (settled == wanted.Count) return;
            if (repository.GetHeader(id) is not { } header || !counts(header)) continue;
            // Only the words this run was given: its rows also hold what it was layered on.
            var words = header.Selection.Words
                .Where(word => wanted.Contains(word) && (!into.TryGetValue(word, out var best) || best.Rank > 0))
                .ToArray();
            if (words.Length == 0) continue;
            foreach (var batch in repository.ReadWordBatches(header.AssessmentId, words))
                foreach (var word in batch)
                {
                    if (word.LowercaseOf is not null) continue;
                    var read = new SavedWord(GrammarProgressMeasures.StandingCharOf(word), word, header);
                    if (into.TryGetValue(word.Word, out var best) && best.Rank <= read.Rank) continue;
                    into[word.Word] = read;
                    if (read.Rank == 0) settled++;
                }
        }
    }
}
