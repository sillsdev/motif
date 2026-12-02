namespace SIL.Motif.Contract.Responses;

/// <summary>One word of the Regression Selection, with its state and the record that explains why it is there.</summary>
/// <param name="Word">The word form, in NFD.</param>
/// <param name="State"><c>Active</c> when every Trial measures it, <c>Dormant</c> when it is set aside.</param>
/// <param name="AddedSource">Who added it: <c>person</c>, <c>lane</c>, <c>proposal</c> or <c>trial</c>.</param>
/// <param name="AddedBy">The person, lane, Proposal id or Trial id named by <paramref name="AddedSource"/>.</param>
/// <param name="AddedUtc">When it was added.</param>
/// <param name="AddedReason">Why it was added.</param>
/// <param name="SetAsideUtc">When it was set aside; null while Active.</param>
/// <param name="SetAsideReason">Why it was set aside; null while Active.</param>
/// <param name="GrammarObjects">The grammar objects its last analyses used; empty until a Trial records them.</param>
/// <param name="ResultChangedUtc">When its result last changed; null until a Trial records it.</param>
public sealed record RegressionWordProjection(
    string Word,
    string State,
    string AddedSource,
    string AddedBy,
    string AddedUtc,
    string AddedReason,
    string? SetAsideUtc,
    string? SetAsideReason,
    IReadOnlyList<string> GrammarObjects,
    string? ResultChangedUtc);

/// <summary>
/// The project's Regression Selection: its words in a stable order, the counts of Active and Dormant words over the whole
/// Selection, the word limit and the headroom left under it (the limit less the Active words).
/// </summary>
/// <param name="Exists">Whether the project has a Regression Selection.</param>
/// <param name="StateFilter">The state the word list was narrowed to, or null for both.</param>
/// <param name="Words">The words, ordered by form; narrowed by <paramref name="StateFilter"/> when it is set.</param>
/// <param name="ActiveCount">How many words are Active, whatever the filter.</param>
/// <param name="DormantCount">How many words are Dormant, whatever the filter.</param>
/// <param name="Limit">The project's word limit.</param>
/// <param name="Headroom">The limit less the Active words; negative when the Selection is over its limit.</param>
/// <param name="Note">When the project has no Regression Selection, what to do to make one.</param>
/// <param name="History">The edit history, oldest first, when it was asked for; otherwise null.</param>
public sealed record RegressionSelectionResponse(
    bool Exists,
    string? StateFilter,
    IReadOnlyList<RegressionWordProjection> Words,
    int ActiveCount,
    int DormantCount,
    int Limit,
    int Headroom,
    string? Note,
    IReadOnlyList<RegressionEditProjection>? History = null);

/// <summary>One edit of the Regression Selection, as the history reports it.</summary>
/// <param name="Utc">When the edit was made.</param>
/// <param name="EditedBy">The name it was made under.</param>
/// <param name="Kind"><c>person</c> or <c>lane</c>.</param>
/// <param name="Operation"><c>add</c>, <c>set-aside</c>, <c>restore</c> or <c>remove</c>.</param>
/// <param name="Word">The word, in NFD.</param>
/// <param name="Reason">Why; null for a restore.</param>
public sealed record RegressionEditProjection(string Utc, string EditedBy, string Kind, string Operation, string Word, string? Reason);

/// <summary>
/// What one edit of the Regression Selection did: the words it changed, any it left alone, who made the change and when,
/// and where the Selection stands against its word limit afterwards. The limit is reported, not enforced.
/// </summary>
/// <param name="Action"><c>add</c>, <c>set-aside</c>, <c>restore</c> or <c>remove</c>.</param>
/// <param name="Changed">The words the edit changed, in NFD.</param>
/// <param name="Unchanged">The words an <c>add</c> found already in the Selection and left as they were; empty for the other edits.</param>
/// <param name="Reason">The reason given, or null for a restore.</param>
/// <param name="By">Who made the change.</param>
/// <param name="Source"><c>person</c> or <c>lane</c>; a caller that cannot show it is a person is a lane.</param>
/// <param name="Utc">When the change was made.</param>
/// <param name="Created">Whether this edit created the Regression Selection.</param>
/// <param name="ActiveCount">How many words are Active after the edit.</param>
/// <param name="DormantCount">How many words are Dormant after the edit.</param>
/// <param name="Limit">The project's word limit.</param>
/// <param name="Headroom">The limit less the Active words; negative when the Selection is over its limit.</param>
public sealed record RegressionEditResponse(
    string Action,
    IReadOnlyList<string> Changed,
    IReadOnlyList<string> Unchanged,
    string? Reason,
    string By,
    string Source,
    string Utc,
    bool Created,
    int ActiveCount,
    int DormantCount,
    int Limit,
    int Headroom);
