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
        using var prepared = new PanGlossIndexBuilder(executable, ParseReadLimits.For(fwDataPath, null, executable))
            .Prepare(fwDataPath, RealizesParseIndexCache.DefaultRoot, CancellationToken.None);
        return new CorpusGrammar(prepared.Digest, BatchInvocationEvidence.DigestFile(executable));
    }
}

/// <summary>
/// What is saved about each word of the Sources on one grammar, parser build and work limit: the rows of saved measurements,
/// and for a word an Apply carried over, the standing it recorded.
/// </summary>
/// <param name="Words">The words with something saved, by word.</param>
/// <param name="Newest">The newest measurement read, or null when none was.</param>
/// <param name="Carried">Words known only from an Apply's record, which keeps no readings, approvals or parser work.</param>
internal sealed record CorpusCoverage(IReadOnlyDictionary<string, AssessedWord> Words, AssessmentRecord? Newest, int Carried)
{
    internal static CorpusCoverage Read(MotifDatabase database, GrammarCoverage.WordList list, CorpusGrammar grammar,
        long? workLimit)
    {
        var repository = new AssessmentRepository(database);
        var wanted = list.Words.ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        AssessmentRecord? newest = null;
        foreach (var id in repository.ListByGrammar(grammar.Digest, grammar.Parser,
                     PanGlossInterfaceVersions.GrammarDigestSemantics))
        {
            if (found.Count == wanted.Count) break;
            if (repository.GetHeader(id) is not { } header || !Measures(repository, header, workLimit)) continue;
            // Only the words this run was given: its rows also hold what it was layered on.
            var words = header.Selection.Words.Where(word => wanted.Contains(word) && !found.ContainsKey(word)).ToArray();
            if (words.Length == 0) continue;
            newest ??= header;
            foreach (var batch in repository.ReadWordBatches(header.AssessmentId, words))
                foreach (var word in batch)
                    if (word.LowercaseOf is null) found.TryAdd(word.Word, word);
        }
        var carried = 0;
        if (found.Count < wanted.Count)
        {
            using var connection = database.OpenConnection();
            var state = CoverageStateStore.Read(connection, out _).FirstOrDefault(item => item.Grammar == grammar.Digest &&
                item.Parser == grammar.Parser && item.WorkLimit == workLimit && item.List == list.Hash &&
                item.Words.Length == list.Words.Count);
            for (var at = 0; state is not null && at < list.Words.Count; at++)
                if (found.TryAdd(list.Words[at], GrammarProgressMeasures.WordOf(list.Words[at], state.Words[at])))
                    carried++;
        }
        return new CorpusCoverage(found, newest, carried);
    }

    // A rerun of stopped words under a wider limit still belongs to the run whose words it replaces.
    private static bool Measures(AssessmentRepository repository, AssessmentRecord header, long? workLimit) =>
        GrammarProgressCommand.ReadLimits(header).Work == workLimit ||
        (header.ReplacesAssessmentId is { } replaced && repository.GetHeader(replaced) is { } original &&
            GrammarProgressCommand.ReadLimits(original).Work == workLimit);
}
