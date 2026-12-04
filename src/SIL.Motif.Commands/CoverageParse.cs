using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Worker.Corpus.Ledger;

namespace SIL.Motif.Commands;

/// <summary>What <c>coverage</c> measured at: the checks of the live parse and where they came from, or why there are none.</summary>
internal sealed record LiveParse(
    IReadOnlyDictionary<string, TypeCheck>? Checks, string? GrammarRevision, string? StaleReason, bool? IndexBuilt, long WordsParsed)
{
    public static LiveParse Stale(string reason) => new(null, null, reason, null, 0);
}

/// <summary>
/// Measures each word type at the live grammar from the whole-corpus parse index that <c>query corpus forms --at baseline</c> uses: the same
/// word list (the project's Active corpus Sources as listed), the same cache and the same builder, so a warm index is loaded and a cold one is
/// built once. It reads the index once and keeps one small check per type, so the corpus is never held twice.
/// </summary>
internal static class CoverageParse
{
    /// <summary>Builds or loads the parse index of the project's grammar; any reason it cannot be had comes back as a stale <see cref="LiveParse"/>.</summary>
    public static LiveParse Load(string fwdata, string fold, Func<IRealizesIndexBuilder> builder, string cacheRoot, Action<string> notice,
        CancellationToken cancellationToken, Func<string, CommandOutcome<ResolvedCorpus>>? resolve = null)
    {
        try
        {
            var corpus = (resolve ?? (path => ProjectSources.Resolve(null, path)))(fwdata);
            if (!corpus.Succeeded)
                return LiveParse.Stale(corpus.Refusal!.Code == RefusalCodes.CorpusNoSource
                    ? "The project has no Active corpus or word-list Source to parse; register one with: motif source add <id> --kind corpus --path <folder> --project <fwdata> --apply"
                    : corpus.Refusal.Message);
            var words = Words(corpus.Value!.Path);
            if (words.Count == 0) return LiveParse.Stale("The project's Active corpus Sources hold no word to parse.");
            var built = RealizesParseIndexCache.GetOrBuildAt(cacheRoot, fwdata, words, builder(), notice, cancellationToken, fwdata);
            return new(ChecksOf(built.Index, fold, built.GrammarDigest), built.GrammarDigest, null, built.Built, built.Index.Words.Count);
        }
        catch (RealizesIndexException failed) { return LiveParse.Stale("The parse index could not be built: " + failed.Message); }
        catch (QueryRefusalException refused) { return LiveParse.Stale(refused.Refusal.Message); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
        {
            return LiveParse.Stale("The project's corpus Sources could not be read: " + exception.Message);
        }
    }

    private static List<string> Words(string corpusPath) =>
        [.. CorpusWordList.LoadMany(CorpusWordList.SplitSources(corpusPath), new CorpusOptions(), out _).Words.Select(word => word.Form)];

    /// <summary>
    /// One check per ledger key, read from the index in one pass. A parsed word is proved present, a finished search with no analysis (or a word the
    /// grammar cannot segment) is a proved miss, and a search that stopped at its limit with none proves neither. Forms the ledger's fold joins
    /// into one type keep the strongest answer: parsed over stopped over missed.
    /// </summary>
    internal static IReadOnlyDictionary<string, TypeCheck> ChecksOf(RealizesParseIndex index, string fold, string revision)
    {
        var present = new TypeCheck(CheckCompleteness.Partial, true, true, false, null, revision);
        var miss = new TypeCheck(CheckCompleteness.Complete, true, false, false, Array.Empty<string>(), revision);
        var stopped = new TypeCheck(CheckCompleteness.Partial, true, false, false, null, revision, true);
        var checks = new Dictionary<string, TypeCheck>(StringComparer.Ordinal);
        foreach (var (form, word) in index.Words)
        {
            var check = word.Analyses.Count > 0 ? present
                : word.Status is IndexedStatus.Ok or IndexedStatus.Unsegmentable ? miss : stopped;
            var key = Key(form, fold);
            checks[key] = checks.TryGetValue(key, out var held) && Rank(held) >= Rank(check) ? held : check;
        }
        return checks;
    }

    private static int Rank(TypeCheck check) => check.ProvedPresent ? 2 : check.Stopped ? 1 : 0;

    private static string Key(string form, string fold) => LedgerJoiner.Key(fold switch
    {
        "lower" => form.ToLowerInvariant(),
        "lower+apostrophe" => form.ToLowerInvariant().Replace('’', '\'').Replace('ʼ', '\'').Replace('‘', '\''),
        _ => form,
    });
}
