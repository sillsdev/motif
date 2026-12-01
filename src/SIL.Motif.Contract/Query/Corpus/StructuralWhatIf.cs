using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>How exactly <c>--what-if-draft</c> can answer for one operation of a Draft.</summary>
public static class StructuralPrecision
{
    /// <summary>The stored corpus parse decides it: a word loses every reading or keeps some.</summary>
    public const string Exact = "exact";

    /// <summary>Only the words that touch the changed objects are known; a Trial parse gives the exact answer.</summary>
    public const string Candidate = "candidate";

    /// <summary>The operation is not one the stored parse can speak to; it is listed and never skipped silently.</summary>
    public const string NotAnalysed = "not-analysed";

    /// <summary>
    /// The operation moves an inflection class or retargets an analysis (part of speech, slot or class). The stored parse and the project's
    /// placement of classes, categories and slots decide some readings (those become <c>lost</c>); the others only a Trial parse can decide
    /// (those become <c>may-lose</c>).
    /// </summary>
    public const string Placement = "placement";

    /// <summary>The operation changes a placement the stored parse cannot cost soundly; it is refused for this operation and a Trial answers it.</summary>
    public const string Refused = "refused";

    /// <summary>The outcome of a word every one of whose readings depends on a moved or retargeted object and none of them is shown to survive; only a Trial parse tells whether it is lost.</summary>
    public const string MayLose = "may-lose";

    /// <summary>The outcome of a word the exact operations leave without a reading.</summary>
    public const string Lost = "lost";

    /// <summary>The outcome of a word that keeps some readings after the exact operations.</summary>
    public const string Reduced = "reduced";

    /// <summary>The outcome of a word that touches a changed object whose effect needs a Trial parse.</summary>
    public const string CandidateWord = "candidate";
    /// <summary>A word the cached parse may have capped, so its loss is unknown.</summary>
    public const string CappedWord = "capped";
    /// <summary>A word the parse has no answer for.</summary>
    public const string FailedWord = "failed";
}

/// <summary>One operation of the Draft and what it would do to the corpus.</summary>
/// <param name="OperationId">The operation's id in the Draft.</param>
/// <param name="Kind">The operation kind, such as <c>grammar/partOfSpeech/deleteAffixSlots</c>.</param>
/// <param name="Object">The id of the object it changes, or the forms retired; null when the operation names none.</param>
/// <param name="ObjectKind"><c>entry</c>, <c>msa</c>, <c>form</c>, <c>slot</c>, <c>template</c>, <c>inflection-class</c>, <c>compound</c> or <c>unknown</c>.</param>
/// <param name="Precision">One of <see cref="StructuralPrecision"/>.</param>
/// <param name="Note">What the answer rests on, or why the operation is not analysed.</param>
/// <param name="Lost">Words that would lose every reading through this operation alone; zero unless exact.</param>
/// <param name="Reduced">Words that would keep fewer readings through this operation alone; zero unless exact.</param>
/// <param name="Candidates">Words whose readings touch the changed objects, for a candidate operation: needs a Trial parse for an exact answer.</param>
/// <param name="MayLose">Words whose every reading depends on the moved or retargeted object and none is shown to survive; a placement operation only.</param>
/// <param name="Refusal">The registered refusal code when the operation is refused (precision <c>refused</c>); null otherwise.</param>
public sealed record DraftOperationRow(string OperationId, string Kind, string? Object, string ObjectKind, string Precision, string Note,
    TypesTokens Lost, TypesTokens Reduced, TypesTokens Candidates, TypesTokens MayLose,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Refusal = null);

/// <summary>One word the Draft affects.</summary>
/// <param name="Word">The word.</param>
/// <param name="Tokens">Its tokens.</param>
/// <param name="Outcome"><c>lost</c>, <c>may-lose</c>, <c>reduced</c>, <c>candidate</c>, <c>capped</c> or <c>failed</c>.</param>
/// <param name="Operations">The operations whose objects its readings use.</param>
public sealed record StructuralWord(string Word, long Tokens, string Outcome, IReadOnlyList<string> Operations);

/// <summary>The file <c>--out</c> wrote.</summary>
/// <param name="Path">The file.</param>
/// <param name="Words">Lines written.</param>
public sealed record StructuralWordsWritten(string Path, int Words);

/// <summary>What a Draft's structural change would do to the stored corpus parse, with no Trial parse; an estimate where it says so.</summary>
/// <param name="Draft">The Draft name or Proposal id asked for.</param>
/// <param name="Complete">Mirrors the corpus parse's completeness.</param>
/// <param name="Method">How it was computed.</param>
/// <param name="Note">The caution to read with it.</param>
/// <param name="Operations">One row per operation, in Draft order.</param>
/// <param name="Lost">Words that lose every reading once all exact operations apply.</param>
/// <param name="Reduced">Words that keep some readings after the exact operations.</param>
/// <param name="Capped">Words with a capped or timed-out parse that use an exactly changed object: a hidden reading may keep them.</param>
/// <param name="Failed">Words the batch gave no answer for: nothing is known about them.</param>
/// <param name="Candidates">Words that touch an object of a candidate operation and are not lost: candidates (needs parse).</param>
/// <param name="MayLose">Words every one of whose readings depends on a moved or retargeted object and none is shown to survive: a Trial parse decides.</param>
/// <param name="NotAnalysed">How many operations the stored parse cannot speak to.</param>
/// <param name="Refused">How many operations were refused as not soundly costed from the stored parse (run a Trial).</param>
/// <param name="WordTypes">Word types affected in any way, before the cap on <paramref name="Words"/>.</param>
/// <param name="Words">The affected words, lost then reduced then candidates, each by tokens; at most the limit.</param>
/// <param name="Written">The <c>--out</c> file; null when not asked.</param>
public sealed record StructuralWhatIfReport(string Draft, bool Complete, string Method, string Note, IReadOnlyList<DraftOperationRow> Operations,
    TypesTokens Lost, TypesTokens Reduced, TypesTokens Capped, TypesTokens Failed, TypesTokens Candidates, TypesTokens MayLose, int NotAnalysed, int Refused, int WordTypes,
    IReadOnlyList<StructuralWord> Words, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StructuralWordsWritten? Written = null);
