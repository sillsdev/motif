using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// Settled words an earlier run stored under the same grammar, parser and limits, offered to a later run in place of
/// parsing them again. The caller decides which words qualify; a sample of them is parsed anyway.
/// </summary>
public sealed class StoredParses
{
    /// <summary>How many offered words are parsed anyway and compared, when a batch runs for other words.</summary>
    public const int SampleSize = 20;

    private readonly Dictionary<string, SharedParses.Parsed> _words = new(StringComparer.Ordinal);
    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ParserWorkLimit> _secondPass = new(StringComparer.Ordinal);
    private readonly string _grammarDigest;

    /// <param name="grammarDigest">The whole-grammar digest both runs share, which chooses the sample.</param>
    /// <param name="sourceTrialJobId">The Trial the words come from.</param>
    /// <param name="words">
    /// Each settled word with the evidence of the run that parsed it. They are read once, and only a row and, where one
    /// applies, a second-pass limit are kept of each.
    /// </param>
    public StoredParses(string grammarDigest, string sourceTrialJobId,
        IEnumerable<(AssessedWord Word, BatchInvocationEvidence Run)> words)
    {
        _grammarDigest = grammarDigest;
        SourceTrialJobId = sourceTrialJobId;
        foreach (var (word, run) in words)
        {
            if (word.Morphology is not { } morphology || !word.Outcome.TryParseStoredOutcome(out var outcome)) continue;
            var row = new WordAnalysis(0, word.Word, morphology.ElapsedMs, outcome,
                outcome != WordOutcome.Analysed ? "-" : morphology.Analyses.Count > 0 ? "analysed" : "unavailable")
            {
                Morphology = morphology,
                ParserWork = word.ParserWork,
                Screened = morphology.Screened,
            };
            if (_words.TryAdd(word.Word, new SharedParses.Parsed(row, run)) && run.SecondPassWorkLimit is { } second &&
                !SettledFirst(run, morphology.Screened, morphology.ElapsedMs, word.ParserWork))
                _secondPass[word.Word] = second;
        }
    }

    public string SourceTrialJobId { get; }

    /// <summary>Whether some word of the run is offered none, so a batch runs that a sample can ride along with.</summary>
    public bool BatchRunsAnyway { get; set; }

    public int Offered => _words.Count;

    /// <summary>How many distinct words were answered from the earlier run.</summary>
    public int Taken => Rejected ? 0 : _taken.Count;

    /// <summary>How many sampled words were parsed anyway and compared.</summary>
    public int Compared { get; private set; }

    /// <summary>How many of the compared words answered differently.</summary>
    public int Differences { get; private set; }

    public bool Rejected => Differences > 0;

    public bool Offers(string word) => !Rejected && _words.ContainsKey(word);

    internal SharedParses.Parsed Parsed(string word) => _words[word];

    /// <summary>Takes words, and gives those no earlier list had taken.</summary>
    internal IReadOnlyList<string> Take(IEnumerable<string> words) => words.Where(_taken.Add).ToArray();

    internal void Return(IEnumerable<string> words) => _taken.ExceptWith(words);

    /// <summary>What an Assessment records of the words it took, or null when it took none.</summary>
    internal TakenOverParses? Record(IReadOnlyCollection<string> words) => words.Count == 0 ? null
        : new TakenOverParses(SourceTrialJobId, words.Count,
            words.Select(word => _secondPass.TryGetValue(word, out var limit) ? (ParserWorkLimit?)limit : null)
                .FirstOrDefault(limit => limit is not null));

    /// <summary>The offered words to parse anyway; none once a comparison has been made.</summary>
    internal IReadOnlyList<string> Sample(IEnumerable<string> offered) => Compared > 0 ? [] : offered
        .OrderBy(word => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_grammarDigest + "\n" + word))),
            StringComparer.Ordinal)
        .Take(SampleSize).ToArray();

    internal void Compare(IEnumerable<WordAnalysis> parsed)
    {
        foreach (var row in parsed)
        {
            // Time and memory stops depend on the machine, so they say nothing about the grammar.
            if (row.Outcome is WordOutcome.TimedOut or WordOutcome.MemoryCapped) continue;
            var stored = _words[row.Word].Row;
            Compared++;
            if (stored.Outcome != row.Outcome || !Readings(stored).SetEquals(Readings(row))) Differences++;
        }
    }

    private static bool SettledFirst(BatchInvocationEvidence run, bool screened, int elapsedMs, long? parserWork) =>
        !screened && parserWork is { } work && run.PerWordParserWorkLimit.Work is { } first && work <= first &&
        (run.PerWordTimeoutMs is not { } limit || elapsedMs <= limit);

    private static HashSet<string> Readings(WordAnalysis row) => row.Morphology!.Analyses
        .Select(analysis => string.Join('\u001e', analysis.Morphs.Select(morph =>
            string.Join('\u001f', morph.Form, morph.Msa, morph.InflType, morph.GuessedString))))
        .ToHashSet(StringComparer.Ordinal);
}
