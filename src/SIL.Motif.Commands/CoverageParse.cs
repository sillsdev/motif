using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Host;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Corpus.Ledger;
using SIL.Motif.Host.Corpus;

namespace SIL.Motif.Commands;

/// <summary>What <c>coverage</c> measured at: the checks of the live parse, the revision they were made at, and how the index was got.</summary>
internal sealed record LiveParse(
    IReadOnlyDictionary<string, TypeCheck> Checks, string GrammarRevision, bool IndexBuilt, double IndexSeconds,
    long WordsInIndex, long WordsStopped, long WordsFailed, long ReadingTypesSetAside = 0)
{
    /// <summary>What the answer must say about how the grammar was read, or null.</summary>
    public string? Note { get; init; }
}

/// <summary>Reads the Reading of a parsed analysis as the ledger names one, sense left out; a test replaces <see cref="CoverageParse.OpenProjector"/>.</summary>
internal interface IReadingProjector : IDisposable
{
    /// <summary>The <c>entry//msa|allomorphs|features</c> projection of a reading made of these morphs (form id, analysis id, inflection type id).</summary>
    string Project(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs);
}

/// <summary>
/// Measures each word type at the live grammar from the whole-corpus parse index that <c>query words --at baseline</c> uses: the same
/// word list (the project's Active corpus Sources as listed), the same cache and the same builder, so a warm index is loaded and a cold one is
/// built once. It reads the index once and keeps one small check per type, so the corpus is never held twice. Every parsed type gets the count of
/// its distinct analyses (form, analysis and inflection type ids in surface order) for the ambiguity measure, read from the index alone; a type
/// whose ledger row (or the protected set) names Readings also gets the Readings its parse produced, read against the project.
/// </summary>
internal static class CoverageParse
{
    /// <summary>Opens the reader that projects a parsed analysis to a ledger Reading; a test replaces it.</summary>
    internal static readonly TestHook<Func<string, IReadingProjector>> OpenProjector = new();

    /// <summary>
    /// Builds or loads the parse index of the project's grammar and reads one check per type from it. Anything that stops it, with no Source, no
    /// parser or an index that cannot be built, is a refusal: coverage never reports a state it did not measure.
    /// </summary>
    public static CommandOutcome<LiveParse> Load(string fwdata, string fold, IReadOnlySet<string> needReadings, Func<IRealizesIndexBuilder> builder,
        string cacheRoot, Action<string> notice, CancellationToken cancellationToken, Func<string, CommandOutcome<ResolvedCorpus>>? resolve = null)
    {
        try
        {
            var corpus = (resolve ?? (path => ProjectSources.Resolve(null, path)))(fwdata);
            if (!corpus.Succeeded)
                return CommandOutcome<LiveParse>.Refused(corpus.Refusal!.Code == RefusalCodes.CorpusNoSource
                    ? new(RefusalCodes.CoverageNoCorpusSource, FailureReason.InvalidArgument,
                        "The project has no Active corpus or word-list Source to parse, so coverage has no live parse to measure each word type from.")
                    : corpus.Refusal);
            var words = Words(fwdata, corpus.Value!.Path, notice);
            if (words.Count == 0)
                return CommandOutcome<LiveParse>.Refused(new(RefusalCodes.CoverageNoCorpusSource, FailureReason.InvalidArgument,
                    "The project's Active corpus Sources hold no word to parse, so coverage has no live parse to measure each word type from."));
            var built = RealizesParseIndexCache.GetOrBuild(cacheRoot, fwdata, words, builder(), notice, cancellationToken, fwdata,
                vernacularWritingSystem: RealizesParseIndexCache.TryReadDefaultVernacular(fwdata));
            using var projector = new LazyProjector(fwdata);
            var checks = ChecksOf(built.Index, fold, built.GrammarDigest, needReadings, projector);
            var (stopped, failed) = Marked(built.Index);
            return CommandOutcome<LiveParse>.Success(new(checks, built.GrammarDigest, built.Built, built.Seconds, built.Index.Words.Count, stopped, failed)
            { Note = built.Note });
        }
        catch (RealizesIndexException unavailable) { return Unavailable(unavailable.Message); }
        catch (QueryRefusalException refused) { return CommandOutcome<LiveParse>.Refused(refused.Refusal); }
        catch (ReadingProjectException unreadable) { return Unavailable("the project could not be opened to read each Reading's identity: " + unreadable.Message); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
        {
            return CommandOutcome<LiveParse>.Refused(new(RefusalCodes.CoverageFileUnreadable, FailureReason.NotFound,
                "The project's corpus Sources could not be read: " + exception.Message));
        }
    }

    private static CommandOutcome<LiveParse> Unavailable(string detail) =>
        CommandOutcome<LiveParse>.Refused(new(RefusalCodes.CoverageParseUnavailable, FailureReason.Refused,
            $"coverage could not parse the corpus with the live grammar, so no word type is measured: {detail} " +
            "Next: fix the parser (install the PanGloss release Motif pins, or set MOTIF_PANGLOSS_EXE), then run coverage again."));

    /// <summary>One NFD form per corpus type: what the parser is sent and the index keys on.</summary>
    private static List<string> Words(string fwdata, string corpusPath, Action<string> notice)
    {
        var corpus = CorpusWordList.LoadMany(CorpusWordList.SplitSources(corpusPath), FieldWorksWordSplitter.For(fwdata, new CorpusOptions()), out _);
        foreach (var warning in corpus.Warnings) notice(warning);
        return [.. corpus.Words.Select(word => WordTypeKey.Of(word.Form)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>How many words stopped at a work limit or timeout with no analysis, and how many the batch never answered.</summary>
    internal static (long Stopped, long Failed) Marked(RealizesParseIndex index)
    {
        long stopped = 0, failed = 0;
        foreach (var word in index.Words.Values)
        {
            if (word.Analyses.Count > 0) continue;
            if (word.Status == IndexedStatus.Failed) failed++;
            else if (word.Status is IndexedStatus.Capped or IndexedStatus.MemoryCapped or IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut) stopped++;
        }
        return (stopped, failed);
    }

    /// <summary>
    /// One check per ledger key, read from the index in one pass. A parsed word is proved present (and, when its Readings are needed, carries the
    /// Readings it produced), a finished search with no analysis (or a word the grammar cannot segment) is a proved miss, a search that stopped at
    /// its limit with none proves neither, and a word the batch never answered is Failed. Forms the ledger's fold joins into one type keep the
    /// strongest answer: parsed over stopped over failed over missed.
    /// </summary>
    internal static IReadOnlyDictionary<string, TypeCheck> ChecksOf(RealizesParseIndex index, string fold, string revision,
        IReadOnlySet<string> needReadings, IReadingProjector? projector)
    {
        var present = new TypeCheck(CheckCompleteness.Partial, true);
        var miss = new TypeCheck(CheckCompleteness.Complete, false, false, Array.Empty<string>());
        var stopped = new TypeCheck(CheckCompleteness.Partial, false, Stopped: true);
        var failed = new TypeCheck(CheckCompleteness.Partial, false, Failed: true);
        var checks = new Dictionary<string, TypeCheck>(StringComparer.Ordinal);
        var produced = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var counted = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var unfinished = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (form, word) in index.Words)
        {
            var key = Key(form, fold);
            // A search that stopped may have missed Readings, so the type's count is a lower bound.
            if (word.Status is IndexedStatus.Capped or IndexedStatus.MemoryCapped or IndexedStatus.TimedOut or IndexedStatus.CappedAndTimedOut or IndexedStatus.Failed) unfinished.Add(key);
            if (word.Analyses.Count > 0)
            {
                if (!counted.TryGetValue(key, out var seen)) counted[key] = seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var analysis in word.Analyses)
                    seen.Add(string.Join('\u001f', analysis.Morphs.Select(morph => $"{morph.Form}\u001e{morph.Msa}\u001e{morph.InflType}")));
            }
            if (word.Analyses.Count > 0 && word.Status == IndexedStatus.Ok && projector is not null && needReadings.Contains(key))
            {
                if (!produced.TryGetValue(key, out var set)) produced[key] = set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var analysis in word.Analyses)
                    set.Add(projector.Project([.. analysis.Morphs.Select(morph => (morph.Form, morph.Msa, morph.InflType))]));
                continue;
            }
            var check = word.Analyses.Count > 0 ? present
                : word.Status is IndexedStatus.Ok or IndexedStatus.Unsegmentable ? miss
                : word.Status == IndexedStatus.Failed ? failed : stopped;
            if (!checks.TryGetValue(key, out var held) || Rank(held) < Rank(check)) checks[key] = check;
        }
        // A sibling form that stopped or failed keeps the type Partial; one that finished with none adds nothing.
        foreach (var (key, set) in produced)
            checks[key] = !checks.TryGetValue(key, out var sibling) || ReferenceEquals(sibling, miss)
                ? new TypeCheck(CheckCompleteness.Complete, true, false, set) : present;
        foreach (var (key, seen) in counted)
            checks[key] = checks[key] with { DistinctReadings = seen.Count, ReadingsComplete = !unfinished.Contains(key) };
        return checks;
    }

    /// <summary>
    /// A ledger whose expected Readings match no Reading the parse produced, for any type, is read as a format the projector does not write,
    /// not as every type lost: each such type's check becomes Partial (its Readings unproved) and is counted, so the states and Done say
    /// unmeasured rather than Lost.
    /// </summary>
    internal static (IReadOnlyDictionary<string, TypeCheck> Checks, long SetAside) SetAsideUnmatchedReadings(
        IReadOnlyDictionary<string, TypeCheck> checks, IReadOnlyCollection<(string Type, string Reading)> expected)
    {
        var compared = expected.Where(pair => checks.TryGetValue(pair.Type, out var check) && check is { Completeness: CheckCompleteness.Complete, ProducedReadings.Count: > 0 }).ToArray();
        if (compared.Length == 0 || compared.Any(pair => checks[pair.Type].ProducedReadings!.Select(ReadingProjection.SenseFree)
                .Contains(ReadingProjection.SenseFree(pair.Reading), StringComparer.Ordinal)))
            return (checks, 0);
        var set = compared.Select(pair => pair.Type).ToHashSet(StringComparer.Ordinal);
        return (checks.ToDictionary(item => item.Key, item => set.Contains(item.Key)
            ? new TypeCheck(CheckCompleteness.Partial, true, DistinctReadings: item.Value.DistinctReadings, ReadingsComplete: item.Value.ReadingsComplete)
            : item.Value, StringComparer.Ordinal), set.Count);
    }

    private static int Rank(TypeCheck check) => check.ProvedPresent ? 3 : check.Stopped ? 2 : check.Failed ? 1 : 0;

    private static string Key(string form, string fold) => LedgerJoiner.Key(fold switch
    {
        "lower" => form.ToLowerInvariant(),
        "lower+apostrophe" => form.ToLowerInvariant().Replace('’', '\'').Replace('ʼ', '\'').Replace('‘', '\''),
        _ => form,
    });

    /// <summary>The project is opened for Readings only when the first word that needs them is reached.</summary>
    private sealed class LazyProjector(string fwdata) : IReadingProjector
    {
        private IReadingProjector? _open;

        public string Project(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs)
        {
            if (_open is null)
            {
                try { _open = (OpenProjector.Value ?? (path => new LcmProjector(ReadingIdentityResolver.Open(path))))(fwdata); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    throw new ReadingProjectException(exception.Message, exception);
                }
            }
            return _open.Project(morphs);
        }

        public void Dispose() => _open?.Dispose();
    }

    private sealed class ReadingProjectException(string message, Exception inner) : Exception(message, inner);

    private sealed class LcmProjector(ReadingIdentityResolver resolver) : IReadingProjector
    {
        public string Project(IReadOnlyList<(string Form, string Msa, string? InflType)> morphs)
        {
            var signature = resolver.Signature(morphs);
            var features = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var feature in signature.FeatureValues)
                foreach (var value in feature.ValueIds)
                    features.Add($"{(feature.FeaturePath.IsDefaultOrEmpty ? "" : feature.FeaturePath[^1])}={value}");
            return $"{signature.EntryId}//{signature.MsaId}|{string.Join(',', signature.Morphemes.Select(morph => morph.AllomorphId))}|{string.Join(',', features)}";
        }

        public void Dispose() => resolver.Dispose();
    }
}
