using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.Assess;

/// <summary>
/// What one side of a Trial has parsed so far, so a spelling that two writing systems ask for reaches the parser once.
/// </summary>
/// <remarks>
/// A parse takes a spelling, a grammar and limits, never a writing system. The writing system only chooses which
/// lowercase spellings are added, so each caller still gets rows for its own list, judged and recorded as its own.
/// </remarks>
public sealed class SharedParses : IDisposable
{
    private static readonly AsyncLocal<SharedParses?> Active = new();
    private readonly SharedParses? _outer = Active.Value;
    private readonly Dictionary<string, Parsed> _words = new(StringComparer.Ordinal);

    private SharedParses() { }

    /// <summary>Starts sharing parses for the calling context until this is disposed.</summary>
    public static SharedParses Begin()
    {
        var shared = new SharedParses();
        Active.Value = shared;
        return shared;
    }

    internal static SharedParses? Current => Active.Value;

    /// <summary>How many spellings a caller was answered from an earlier caller's parse.</summary>
    public int SharedWords { get; private set; }

    /// <summary>The evidence of the latest batch, which a caller with nothing left to parse stands on.</summary>
    internal BatchInvocationEvidence? Evidence { get; private set; }

    private (TimeSpan? Limit, ParserWorkLimit WorkLimit, TrialLimits? SecondPass) _limits;

    /// <summary>The earlier parses of these words that hold for this grammar and these limits.</summary>
    internal IReadOnlyDictionary<string, Parsed> Find(IReadOnlyList<string> words, string sourceSha256,
        AssessmentScope.Words scope)
    {
        var found = new Dictionary<string, Parsed>(StringComparer.Ordinal);
        if (Evidence?.SourceBytesSha256 != sourceSha256 ||
            _limits != (scope.PerWordLimit, scope.PerWordParserWorkLimit, scope.SecondPass))
            return found;
        foreach (var word in words)
            if (_words.TryGetValue(word, out var parsed)) found[word] = parsed;
        SharedWords += found.Count;
        return found;
    }

    internal void Keep(BatchInvocationEvidence evidence, AssessmentScope.Words scope, IEnumerable<Parsed> parsed)
    {
        var limits = (scope.PerWordLimit, scope.PerWordParserWorkLimit, scope.SecondPass);
        if (Evidence?.SourceBytesSha256 != evidence.SourceBytesSha256 || _limits != limits) _words.Clear();
        Evidence = evidence;
        _limits = limits;
        foreach (var item in parsed) _words[item.Row.Word] = item;
    }

    public void Dispose() => Active.Value = _outer;

    /// <summary>One spelling's row, before any writing system's casing or approvals are read over it.</summary>
    /// <param name="Row">The parser's row with its morphology.</param>
    /// <param name="Evidence">The batch that answered it, which says how a stopped word was tried again.</param>
    internal sealed record Parsed(WordAnalysis Row, BatchInvocationEvidence Evidence);
}
