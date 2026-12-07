namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Where one word's parser work went: the grammar objects that reserved the most work in a fresh parse of that word,
/// with the work limit the parse ran under. It is read from the parser's own per-object counters, so an object that
/// reserved no work is absent and the figures repeat exactly for a word that was not stopped by the time safety net.
/// </summary>
/// <param name="Word">The spelling that was parsed, exactly as given.</param>
/// <param name="TracedAgainst"><c>baseline</c>, or <c>after Proposal &lt;id&gt;, built from ...</c> for the grammar after that Proposal.</param>
/// <param name="WorkLimit">The work limit the parse ran under and where it came from, in words.</param>
/// <param name="ParserWork">The word's total parser work.</param>
/// <param name="AttributedWork">The work reserved inside grammar objects, over every object and not only the listed ones.</param>
/// <param name="UnattributedWork">The remainder outside any object, such as segmentation and search orchestration.</param>
/// <param name="ObjectCount">How many objects reserved any work; more than <see cref="Objects"/> lists when the list was cut.</param>
/// <param name="Stopped">The parse was stopped at a work or memory limit, timed out or had an invalid shape, so the figures describe a prefix of the search.</param>
/// <param name="Reproducible">False for a timed-out parse, whose figures depend on how fast this computer ran.</param>
/// <param name="Objects">The costliest objects, most work first.</param>
public sealed record WordWorkResponse(
    string Word,
    string TracedAgainst,
    string WorkLimit,
    long ParserWork,
    long AttributedWork,
    long UnattributedWork,
    int ObjectCount,
    bool Stopped,
    bool Reproducible,
    IReadOnlyList<WordWorkObject> Objects)
{
    /// <summary>Sentences about what these figures do and do not establish.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>
    /// The same read for the lowercase form FieldWorks also parses for a capitalised word, or null when the word has no
    /// different lowercase form. Its work is real work on top of the figures above.
    /// </summary>
    public WordWorkResponse? Lowercase { get; init; }

    /// <summary>Why the lowercase read failed, or null.</summary>
    public string? LowercaseFailure { get; init; }
}

/// <summary>The work one grammar object reserved for the word in one stratum and direction.</summary>
/// <param name="Kind">The parser's kind: <c>morphRule</c>, <c>phonRule</c>, <c>lexEntry</c>, <c>rootIndex</c>, <c>guesser</c>, <c>overlay</c> or <c>parser</c>.</param>
/// <param name="Id">The object's canonical Motif id, or null when the parser's key does not name an authored object (a compiled or synthetic object).</param>
/// <param name="ParserKey">The key the parser's stats use for the object, kept so an unmapped object can still be told apart.</param>
/// <param name="Name">The name the grammar gives the object.</param>
/// <param name="Stratum">The stratum the object ran in, when the parser names one.</param>
/// <param name="Direction">The direction the parser used the object in.</param>
/// <param name="ParserWork">The work this object reserved.</param>
/// <param name="ShareOfWork">That work as a fraction of the word's total, 0 through 1.</param>
/// <param name="Attempts">How many times the object was tried.</param>
/// <param name="Outputs">How many attempts produced something.</param>
public sealed record WordWorkObject(
    string Kind,
    string? Id,
    string ParserKey,
    string Name,
    string? Stratum,
    string Direction,
    long ParserWork,
    double ShareOfWork,
    long Attempts,
    long Outputs);
