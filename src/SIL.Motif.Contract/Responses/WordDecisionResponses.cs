namespace SIL.Motif.Contract.Responses;

/// <summary>One row of a decisions file that was not written, or has something to say.</summary>
/// <param name="Line">The line of the file, from 1.</param>
/// <param name="Word">The decided word.</param>
/// <param name="State">written, already-there, held, gone, person-decided, newer-stands, refused or not-a-decision.</param>
/// <param name="Why">What differs, or why it is not written.</param>
/// <param name="Key">The key its paragraph is found by; null when the row could not be read.</param>
public sealed record WordDecisionRow(int Line, string Word, string State, string? Why = null, string? Key = null);

/// <summary>How many rows got each answer.</summary>
public sealed record WordDecisionCounts(int Written, int AlreadyThere, int Held, int Gone, int PersonDecided,
    int NewerStands, int Refused, int NotADecision, int DecidedDifferently = 0);

/// <summary>What <c>word-decision import</c> did, counts first.</summary>
/// <param name="Counts">How many rows got each answer; without a Draft, "written" counts what a Draft would get.</param>
/// <param name="Rows">The first rows that are not written or have something to say.</param>
/// <param name="Unlisted">How many such rows are not listed; the report file has every row.</param>
/// <param name="Notices">What else the caller says once.</param>
/// <param name="Draft">The Draft the operations are in, or null when nothing was staged.</param>
/// <param name="Operations">How many operations writing the rows takes.</param>
/// <param name="Report">The file that lists every row, or null.</param>
public sealed record ImportWordDecisionsResponse(WordDecisionCounts Counts, IReadOnlyList<WordDecisionRow> Rows,
    int Unlisted, IReadOnlyList<string> Notices, string? Draft, int Operations, OutReceipt? Report = null);

/// <summary>What <c>word-decision export</c> wrote.</summary>
/// <param name="File">The decisions file.</param>
/// <param name="Person">Rows a person decided.</param>
/// <param name="Agent">Rows exported as an agent's.</param>
/// <param name="NotDecisions">Rows about a name or a loan, which an import lists and does not write.</param>
/// <param name="Notices">What else the caller says once.</param>
public sealed record ExportWordDecisionsResponse(OutReceipt File, int Person, int Agent, int NotDecisions,
    IReadOnlyList<string> Notices);
