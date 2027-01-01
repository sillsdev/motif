using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Grammar;

/// <summary>The grammar saved now and the parser build that would read it.</summary>
internal sealed record CorpusGrammar(string Digest, string Parser)
{
    /// <summary>Reads the saved project's grammar digest, which parses no word; null when PanGloss is not found.</summary>
    internal static CorpusGrammar? Read(string fwDataPath)
    {
        if (PanGlossExecutable.TryLocate() is not { } executable) return null;
        var refused = ListedStemGuesses.RefusedFor(fwDataPath);
        using var prepared = new PanGlossIndexBuilder(executable, ParseReadLimits.For(fwDataPath, null, executable), refused)
            .Prepare(fwDataPath, RealizesParseIndexCache.DefaultRoot, CancellationToken.None);
        return new CorpusGrammar(prepared.Digest, ListedStemGuesses.ParserKeyOfFile(executable, refused));
    }
}

/// <summary>The words of the Sources that the saved figures measure; a word only a stopped clock answered is not one.</summary>
/// <param name="Words">The measured words, by word.</param>
/// <param name="Runs">The measurements that supplied them, newest first.</param>
/// <param name="Carried">Words known only from an Apply's record, which keeps no readings, approvals or parser work.</param>
/// <param name="Clocked">Words left out because every saved search of them stopped at a time or memory limit.</param>
internal sealed record CorpusCoverage(IReadOnlyDictionary<string, AssessedWord> Words,
    IReadOnlyList<AssessmentRecord> Runs, int Carried, int Clocked)
{
    internal static CorpusCoverage Read(MotifDatabase database, GrammarCoverage.WordList list, CorpusGrammar grammar,
        long? workLimit)
    {
        var saved = SavedCoverage.Read(database, list, list.Words.ToHashSet(StringComparer.Ordinal), grammar.Digest,
            grammar.Parser, workLimit).Words;
        var measured = saved.Where(pair => pair.Value.Standing != CoverageWord.StoppedByClock).ToArray();
        return new CorpusCoverage(
            measured.ToDictionary(pair => pair.Key,
                pair => pair.Value.Row ?? GrammarProgressMeasures.WordOf(pair.Key, pair.Value.Standing), StringComparer.Ordinal),
            [.. measured.Select(pair => pair.Value.Run).OfType<AssessmentRecord>()
                .DistinctBy(run => run.AssessmentId).OrderByDescending(run => run.SavedUtc, StringComparer.Ordinal)],
            measured.Count(pair => pair.Value.Row is null), saved.Count - measured.Length);
    }
}
