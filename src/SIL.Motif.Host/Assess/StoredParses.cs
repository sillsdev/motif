using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// Settled words an earlier run stored under the same grammar, parser and limits, offered to a later run in place of
/// parsing them again. The caller decides which words qualify; a sample of them is parsed anyway. Words a Before side
/// parsed from another file than the Baseline's are offered only after a larger sample of them agreed.
/// </summary>
public sealed class StoredParses
{
    /// <summary>How many offered words are parsed anyway and compared, when a batch runs for other words.</summary>
    public const int SampleSize = 20;

    /// <summary>How many words from a Before run over another file are parsed and compared before the rest are taken.</summary>
    public const int OtherFileSampleSize = 200;

    /// <summary>The fewest such words worth sampling; with fewer offered, all of them are parsed.</summary>
    public const int OtherFileFloor = 400;

    /// <summary>How many of that sample must finish and compare, or every word is parsed.</summary>
    public const int OtherFileComparedNeeded = 150;

    /// <summary>The fewest of one run's words drawn, so that a few stopped ones still leave enough to compare.</summary>
    public const int RunSampleFloor = 30;

    private readonly Dictionary<string, SharedParses.Parsed> _words = new(StringComparer.Ordinal);
    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BatchInvocationEvidence> _secondPass = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fromBefore = new(StringComparer.Ordinal);
    private readonly HashSet<string> _otherFile = new(StringComparer.Ordinal);
    private readonly List<string> _wrongBeforeWords = [];
    private readonly string _grammarDigest;
    private int _ownCompared;
    private int _otherFileCompared;
    private bool _otherFileSampled;

    /// <param name="grammarDigest">The whole-grammar digest both runs share, which chooses the sample.</param>
    /// <param name="sourceTrialJobId">The earlier Trial the words come from, or null for the Trial's own Before side.</param>
    /// <param name="words">
    /// Each settled word with the evidence of the run that parsed it. They are read once, and only a row and, where one
    /// applies, a second-pass limit are kept of each.
    /// </param>
    public StoredParses(string grammarDigest, string? sourceTrialJobId,
        IEnumerable<(AssessedWord Word, BatchInvocationEvidence Run)> words)
    {
        _grammarDigest = grammarDigest;
        SourceTrialJobId = sourceTrialJobId;
        Add(words, fromBefore: sourceTrialJobId is null);
    }

    /// <summary>Offers the Before side's words for those no earlier Trial's words cover.</summary>
    public void AddFromBefore(IEnumerable<(AssessedWord Word, BatchInvocationEvidence Run)> words) =>
        Add(words, fromBefore: true);

    /// <summary>
    /// Offers the words of Before runs over another file than the Baseline's, unless there are fewer than
    /// <see cref="OtherFileFloor"/> of them.
    /// </summary>
    public void AddFromOtherFile(IEnumerable<(AssessedWord Word, BatchInvocationEvidence Run)> words)
    {
        var held = _words.Keys.ToHashSet(StringComparer.Ordinal);
        Add(words, fromBefore: true);
        var added = _words.Keys.Where(word => !held.Contains(word)).ToArray();
        if (added.Length >= OtherFileFloor) _otherFile.UnionWith(added);
        else
            foreach (var word in added)
            {
                _words.Remove(word);
                _secondPass.Remove(word);
                _fromBefore.Remove(word);
            }
    }

    /// <summary>Chooses the other-file sample; a Trial gives its job id, so each Trial checks other rows.</summary>
    public string? Seed { get; init; }

    /// <summary>How many of these words a Before run over another file offers.</summary>
    public int CountFromOtherFile(IEnumerable<string> words) => words.Count(_otherFile.Contains);

    /// <summary>The words whose stored Before row answered differently from a fresh parse.</summary>
    public IReadOnlyList<string> WrongBeforeWords => _wrongBeforeWords;

    /// <summary>Why too few of the other-file sample compared to take the rest, or null.</summary>
    public string? TooFewCompared => _otherFileSampled && _otherFileCompared < OtherFileComparedNeeded
        ? $"only {_otherFileCompared:N0} sampled word(s) from a Before run over another file finished, fewer than " +
          $"{OtherFileComparedNeeded:N0}"
        : null;

    private void Add(IEnumerable<(AssessedWord Word, BatchInvocationEvidence Run)> words, bool fromBefore)
    {
        // A source that fails partway offers none of its words.
        var added = new Dictionary<string, (SharedParses.Parsed Parsed, bool SecondPass)>(StringComparer.Ordinal);
        foreach (var (word, run) in words)
        {
            if (word.Morphology is not { } stored || !word.Outcome.TryParseStoredOutcome(out var outcome)) continue;
            // A signature says what the other run's project verified; this run verifies the reading itself.
            var morphology = stored with
            {
                Analyses = [.. stored.Analyses.Select(analysis => analysis with { Signature = null })],
            };
            var row = new WordAnalysis(0, word.Word, morphology.ElapsedMs, outcome,
                outcome != WordOutcome.Analysed ? "-" : morphology.Analyses.Count > 0 ? "analysed" : "unavailable")
            {
                Morphology = morphology,
                ParserWork = word.ParserWork,
                Screened = morphology.Screened,
            };
            added.TryAdd(word.Word, (new SharedParses.Parsed(row, run), run.SecondPassWorkLimit is not null &&
                (morphology.Screened || !run.SettledByFirstPass(morphology.ElapsedMs, word.ParserWork))));
        }
        foreach (var (word, (parsed, secondPass)) in added)
        {
            if (!_words.TryAdd(word, parsed)) continue;
            if (secondPass) _secondPass[word] = parsed.Evidence;
            if (fromBefore) _fromBefore.Add(word);
        }
    }

    public string? SourceTrialJobId { get; }

    /// <summary>Whether any offered word is an earlier Trial's rather than the Before side's.</summary>
    public bool OffersEarlierTrial => _words.Count > _fromBefore.Count;

    /// <summary>Whether some word of the run is offered none, so a batch runs that a sample can ride along with.</summary>
    public bool BatchRunsAnyway { get; set; }

    public int Offered => _words.Count;

    /// <summary>How many distinct words were answered from the earlier run.</summary>
    public int Taken => Rejected ? 0 : _taken.Count;

    /// <summary>How many of the taken words came from the Before side.</summary>
    public int TakenFromBefore => Rejected ? 0 : _taken.Count(_fromBefore.Contains);

    /// <summary>How many sampled words were parsed anyway and compared.</summary>
    public int Compared => _ownCompared + _otherFileCompared;

    /// <summary>How many of the compared words answered differently.</summary>
    public int Differences { get; private set; }

    public bool Rejected => Differences > 0 || TooFewCompared is not null;

    public bool Offers(string word) => !Rejected && _words.ContainsKey(word);

    internal SharedParses.Parsed Parsed(string word) => _words[word];

    /// <summary>Takes words, and gives those no earlier list had taken.</summary>
    internal IReadOnlyList<string> Take(IEnumerable<string> words) => words.Where(_taken.Add).ToArray();

    internal void Return(IEnumerable<string> words) => _taken.ExceptWith(words);

    /// <summary>What an Assessment records of the words it took, or null when it took none.</summary>
    internal TakenOverParses? Record(IReadOnlyCollection<string> words)
    {
        if (words.Count == 0) return null;
        var second = words.Select(word => _secondPass.GetValueOrDefault(word)).FirstOrDefault(run => run is not null);
        var fromBefore = words.Count(_fromBefore.Contains);
        return new TakenOverParses(fromBefore == words.Count ? null : SourceTrialJobId, words.Count)
        {
            WordsFromBefore = fromBefore,
            SecondPassWorkLimit = second?.SecondPassWorkLimit,
            SecondPassTimeLimitMs = second?.SecondPassTimeLimitMs,
        };
    }

    /// <summary>The offered words to parse anyway; none of a kind once a comparison of that kind has been made.</summary>
    /// <param name="offered">The offered words of one word list.</param>
    /// <param name="rides">Whether a batch runs for other words, which the small sample needs.</param>
    internal IReadOnlyList<string> Sample(IReadOnlyCollection<string> offered, bool rides = true)
    {
        var otherFile = _otherFileSampled ? []
            : Ranked(offered.Where(_otherFile.Contains), Seed ?? _grammarDigest, OtherFileSampleSize);
        var own = _ownCompared > 0 || (!rides && otherFile.Length == 0) ? []
            : Ranked(offered.Where(word => !_otherFile.Contains(word)), _grammarDigest, SampleSize);
        return [.. own, .. otherFile];
    }

    private static string[] Ranked(IEnumerable<string> words, string seed, int count) => words
        .OrderBy(word => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed + "\n" + word))),
            StringComparer.Ordinal)
        .Take(count).ToArray();

    internal void Compare(IEnumerable<WordAnalysis> parsed)
    {
        foreach (var row in parsed)
        {
            var otherFile = _otherFile.Contains(row.Word);
            _otherFileSampled |= otherFile;
            // Time and memory stops depend on the machine, so they say nothing about the grammar.
            if (row.Outcome is WordOutcome.TimedOut or WordOutcome.MemoryCapped) continue;
            var stored = _words[row.Word].Row;
            if (otherFile) _otherFileCompared++;
            else _ownCompared++;
            if (stored.Outcome == row.Outcome && Readings(stored).SetEquals(Readings(row))) continue;
            Differences++;
            if (_fromBefore.Contains(row.Word)) _wrongBeforeWords.Add(row.Word);
        }
    }

    private static HashSet<string> Readings(WordAnalysis row) => row.Morphology!.Analyses
        .Select(analysis => string.Join('\u001e', analysis.Morphs.Select(morph =>
            string.Join('\u001f', morph.Form, morph.Msa, morph.InflType, morph.GuessedString))))
        .ToHashSet(StringComparer.Ordinal);
}
