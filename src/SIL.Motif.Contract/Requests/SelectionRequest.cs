using System;
using System.Collections.Generic;
using SIL.Motif.Contract.Assess;

namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Which of the four agreed sources (design decision 4) a Selection should draw from, and how. Every
/// source is optional and they combine: a caller wanting the union of two sources sets both.
/// </summary>
/// <param name="AllWordforms">Every wordform currently in the project.</param>
/// <param name="TextIds">The wordforms of these chosen Texts, by their own <c>IText</c> identity.</param>
/// <param name="Words">
/// A pasted or typed list, one word per entry. Entries that are empty or all whitespace are dropped
/// rather than treated as a blank word.
/// </param>
/// <param name="RetryFailed">The words the previous Baseline run found no analysis for.</param>
/// <param name="RetryWorkOver">
/// Non-null to include words whose recorded parser work strictly exceeds this number of parser work.
/// Words without a recorded work count are not selected.
/// </param>
/// <param name="RetrySourceAssessmentId">
/// The exact Baseline ParseTime Assessment to use for retry. It is required when either retry option is set
/// and must be omitted otherwise.
/// </param>
/// <param name="PerWordParserWorkLimit">A per-run parser work limit; null keeps the project's configured cap.</param>
/// <param name="ExcludedTextIds">
/// Texts kept out of the words <paramref name="TextIds"/> gives. When <paramref name="TextIds"/> is empty and this is
/// not, every other Text of the project is chosen. Null or empty excludes nothing.
/// </param>
public sealed record SelectionRequest(
    bool AllWordforms,
    IReadOnlyList<Guid> TextIds,
    IReadOnlyList<string> Words,
    bool RetryFailed,
    long? RetryWorkOver,
    string? RetrySourceAssessmentId = null,
    ParserWorkLimit? PerWordParserWorkLimit = null,
    IReadOnlyList<Guid>? ExcludedTextIds = null);
