using SIL.Motif.Commands.Queries;

namespace SIL.Motif.Commands.Screen;

/// <summary>What a screen backend is asked to screen.</summary>
/// <param name="GrammarPath">The grammar to screen against: the project file.</param>
/// <param name="Words">The word types, in the order their rows are indexed by.</param>
/// <param name="Project">The project, named in the notices a waiting query hears.</param>
/// <param name="Waiting">How to wait for another query that is building the same parse; null to wait as long as it takes.</param>
internal sealed record ScreenInput(string GrammarPath, IReadOnlyList<string> Words, string? Project, BuildWaiting? Waiting);

/// <summary>What a backend returned: one row per word, and what the screen was made with.</summary>
/// <param name="Backend">The backend's name, shown beside every result.</param>
/// <param name="ParserIdentity">The parser build the answer depends on.</param>
/// <param name="Rows">One row per word, by index.</param>
/// <param name="Reused">Whether the answer came from a cache.</param>
/// <param name="Seconds">The seconds it took.</param>
internal sealed record ScreenRun(string Backend, string ParserIdentity, IReadOnlyList<ScreenRow> Rows, bool Reused, double Seconds);

/// <summary>
/// The one seam of a corpus screen: a word list in, one yes, no or undecided row per word out. Today the only backend is a full parse of
/// the corpus.
/// </summary>
internal interface IScreenSource
{
    /// <summary>The name shown beside every result.</summary>
    string Backend { get; }

    /// <summary>Screens the words; the caller's token ends a long run.</summary>
    ScreenRun Screen(ScreenInput input, Action<string> notice, CancellationToken cancellationToken);
}

/// <summary>
/// The interim backend: the corpus parse index, one <c>pangloss batch</c> over every word type, cached by grammar, corpus and parser
/// build and shared with the queries that read readings. A finished parse with a reading is yes and one with none is no; a parse that
/// stopped, a word the grammar cannot segment and a word the batch did not answer are undecided, with the status as the reason.
/// </summary>
internal sealed class FullParseScreenSource(IRealizesIndexBuilder builder, string cacheRoot) : IScreenSource
{
    /// <summary>The name this backend gives its results.</summary>
    public const string Name = "interim: full parse";

    public string Backend => Name;

    public ScreenRun Screen(ScreenInput input, Action<string> notice, CancellationToken cancellationToken)
    {
        var built = RealizesParseIndexCache.GetOrBuild(cacheRoot, input.GrammarPath, input.Words, builder, notice, cancellationToken,
            input.Project, input.Waiting,
            vernacularWritingSystem: RealizesParseIndexCache.TryReadDefaultVernacular(input.GrammarPath)
                ?? RealizesParseIndexCache.TryReadDefaultVernacular(input.Project));
        return new ScreenRun(Name, builder.Identity, Map(built.Index, input.Words), !built.Built, built.Seconds);
    }

    /// <summary>Maps the index's answer for each word to a screen row; a word the index lacks is undecided, failed.</summary>
    internal static IReadOnlyList<ScreenRow> Map(RealizesParseIndex index, IReadOnlyList<string> words)
    {
        var rows = new ScreenRow[words.Count];
        for (var at = 0; at < rows.Length; at++)
        {
            var entry = index.Get(words[at]);
            var (outcome, reason) = entry is null ? (ScreenOutcomes.Undecided, ScreenInterimReasons.Failed) : entry.Status switch
            {
                IndexedStatus.Ok => (entry.Analyses.Count > 0 ? ScreenOutcomes.Yes : ScreenOutcomes.No, (string?)null),
                IndexedStatus.Capped => (ScreenOutcomes.Undecided, ScreenInterimReasons.Capped),
                IndexedStatus.MemoryCapped => (ScreenOutcomes.Undecided, ScreenInterimReasons.MemoryCapped),
                IndexedStatus.TimedOut => (ScreenOutcomes.Undecided, ScreenInterimReasons.TimedOut),
                IndexedStatus.CappedAndTimedOut => (ScreenOutcomes.Undecided, ScreenInterimReasons.CappedAndTimedOut),
                IndexedStatus.Unsegmentable => (ScreenOutcomes.Undecided, ScreenInterimReasons.Unsegmentable),
                _ => (ScreenOutcomes.Undecided, ScreenInterimReasons.Failed),
            };
            rows[at] = new ScreenRow(at, words[at], outcome, reason);
        }
        return rows;
    }
}
