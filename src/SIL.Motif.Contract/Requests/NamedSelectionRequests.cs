namespace SIL.Motif.Contract.Requests;

/// <summary>Reads the saved default Selection for a project.</summary>
public sealed record ReadDefaultSelectionRequest(string ProjectPath);

/// <summary>
/// Chooses the Selection that Parsimony's Text group measures. With Text ids it saves a new Selection of that name
/// (or revises one that is not the Default Selection); without them it points at a Selection already saved.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Name">The Selection name.</param>
/// <param name="TextIds">The chosen Text identities, or null to reuse the Selection already saved under the name.</param>
public sealed record SetParsimonySelectionRequest(string ProjectPath, string Name,
    IReadOnlyList<Guid>? TextIds = null);

/// <summary>Records that the person chose to skip first-time project setup.</summary>
public sealed record SkipSetupRequest(string ProjectPath);

/// <summary>Reads the project's Regression Selection, optionally only its Active or its Dormant words.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="State"><c>active</c> or <c>dormant</c> to narrow the word list, or null for both.</param>
/// <param name="History">Whether to return the edit history: who added, set aside, restored or removed a word, when and why.</param>
/// <param name="Word">With <paramref name="History"/>, narrows the history to one word, which may since have been removed.</param>
/// <param name="Objects">True to list each word's grammar objects and name the kinds the parser does not report.</param>
public sealed record ReadRegressionSelectionRequest(string ProjectPath, string? State = null, bool History = false, string? Word = null,
    bool Objects = false);

/// <summary>
/// Adds words to the project's Regression Selection as Active words, creating the Selection on first use. A word already
/// in it is left as it is and reported. Nothing joins the Regression Selection except through this command, a person's
/// edit or a Proposal.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Words">The word forms to add. They are stored in NFD, so spellings that differ only in Unicode composition are one word.</param>
/// <param name="Reason">Why the words belong in the Regression Selection; kept with each word.</param>
/// <param name="By">The person or lane adding them; defaults to the signed-in user.</param>
public sealed record AddRegressionWordsRequest(string ProjectPath, IReadOnlyList<string> Words, string Reason, string? By = null);

/// <summary>Sets Active Regression Selection words aside as Dormant. Each keeps its record, and a Trial no longer measures it.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Words">The Active words to set aside.</param>
/// <param name="Reason">Why they are set aside; kept with each word.</param>
/// <param name="By">The person or lane setting them aside; defaults to the signed-in user.</param>
public sealed record SetAsideRegressionWordsRequest(string ProjectPath, IReadOnlyList<string> Words, string Reason, string? By = null);

/// <summary>Returns Dormant Regression Selection words to Active, so every Trial measures them again.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Words">The Dormant words to restore.</param>
/// <param name="By">The person or lane restoring them; defaults to the signed-in user.</param>
public sealed record RestoreRegressionWordsRequest(string ProjectPath, IReadOnlyList<string> Words, string? By = null);

/// <summary>
/// Deletes words from the Regression Selection for good, whether Active or Dormant; their records go with them. The reason
/// is kept in the project's log, not in the Selection.
/// </summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Words">The words to delete, such as non-words and typos.</param>
/// <param name="Reason">Why they are deleted.</param>
/// <param name="By">The person or lane deleting them; defaults to the signed-in user.</param>
public sealed record RemoveRegressionWordsRequest(string ProjectPath, IReadOnlyList<string> Words, string Reason, string? By = null);
