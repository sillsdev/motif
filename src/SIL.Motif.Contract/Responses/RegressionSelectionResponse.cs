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
/// <param name="GrammarObjects">
/// The grammar objects its last analyses used, each <c>kind:guid</c> in ordinal order, listed only when the read asked for
/// objects; null otherwise. The parser names category, morpheme, allomorph, msa and inflection-type; entry, inflection-class,
/// feature, slot-declared and template-declared are resolved from the MSAs when a Baseline is published, stored, and are
/// declared there, not filled in the parse.
/// </param>
/// <param name="ResultChangedUtc">When its analyses last changed; null until a Baseline parse measures it.</param>
/// <param name="ParseState"><c>not-measured</c>, <c>no-parse</c> (measured, no analysis) or <c>parsed</c>.</param>
/// <param name="Unresolved">
/// With objects, the recorded morphemes, allomorphs and MSAs the last Baseline publish could not resolve, each with the publish
/// it first failed at; their earlier derived objects are kept. Null without objects.
/// </param>
public sealed record RegressionWordProjection(
    string Word,
    string State,
    string AddedSource,
    string AddedBy,
    string AddedUtc,
    string AddedReason,
    string? SetAsideUtc,
    string? SetAsideReason,
    IReadOnlyList<string>? GrammarObjects,
    string? ResultChangedUtc,
    string ParseState = "not-measured",
    IReadOnlyList<RegressionUnresolvedProjection>? Unresolved = null);

/// <summary>A recorded grammar object a Baseline publish could not resolve.</summary>
/// <param name="Object">The recorded <c>kind:guid</c>, or the kind and the value when it is not a GUID.</param>
/// <param name="FirstFailedPublish">The semantic snapshot digest of the Baseline publish it first failed at.</param>
public sealed record RegressionUnresolvedProjection(string Object, string FirstFailedPublish);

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
/// <param name="UnavailableKinds">
/// With objects, the kinds the parser does not report per analysis (rules fired, the slot actually filled), so no word
/// records them; null otherwise.
/// </param>
/// <param name="ObjectsNote">With objects, how the derived kinds were read, or why none could be; null otherwise.</param>
public sealed record RegressionSelectionResponse(
    bool Exists,
    string? StateFilter,
    IReadOnlyList<RegressionWordProjection> Words,
    int ActiveCount,
    int DormantCount,
    int Limit,
    int Headroom,
    string? Note,
    IReadOnlyList<RegressionEditProjection>? History = null,
    IReadOnlyList<string>? UnavailableKinds = null,
    string? ObjectsNote = null);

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
/// and where the Selection stands against its word limit afterwards. An add or restore that would pass the limit is
/// refused unless it raised the limit or set words aside, and the answer then says which it did.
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
/// <param name="SetAside">The words this edit set aside to stay within the limit, as named; empty when none.</param>
/// <param name="LimitRaisedFrom">The limit before this edit raised it; null when it did not.</param>
/// <param name="Cost">The measured parse cost at the new size.</param>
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
    int Headroom,
    IReadOnlyList<string>? SetAside = null,
    int? LimitRaisedFrom = null,
    RegressionCostProjection? Cost = null);

/// <summary>
/// What the Active words cost to parse, from the last recorded parse time of each word. It is a measurement of the words
/// that have one, scaled to the Active count; a word never timed is counted at the mean of those that were.
/// </summary>
/// <param name="Words">The Active words the cost is stated for.</param>
/// <param name="MeasuredWords">How many of them have a recorded parse time.</param>
/// <param name="MeanMilliseconds">The mean recorded parse time of the measured words, in milliseconds; null when none is measured.</param>
/// <param name="EstimatedSeconds"><paramref name="Words"/> at the mean, in seconds; null when none is measured.</param>
public sealed record RegressionCostProjection(int Words, int MeasuredWords, double? MeanMilliseconds, double? EstimatedSeconds);

/// <summary>
/// The Regression Selection's word limit against its Active words, with the measured parse cost at that size. Headroom is
/// negative when the Active words are over a limit that was set below them.
/// </summary>
/// <param name="Exists">Whether the project has a Regression Selection; a project without one reports the default limit.</param>
/// <param name="Limit">The project's word limit.</param>
/// <param name="ActiveCount">How many words are Active.</param>
/// <param name="DormantCount">How many words are Dormant.</param>
/// <param name="Headroom">The limit less the Active words.</param>
/// <param name="Cost">The measured parse cost at the Active count.</param>
/// <param name="PreviousLimit">The limit before this call changed it; null when it only showed the limit or set the same value.</param>
/// <param name="History">Every change of the limit, oldest first, with who, when and why.</param>
public sealed record RegressionLimitResponse(
    bool Exists,
    int Limit,
    int ActiveCount,
    int DormantCount,
    int Headroom,
    RegressionCostProjection Cost,
    int? PreviousLimit,
    IReadOnlyList<RegressionLimitChangeProjection> History);

/// <summary>One change of the word limit, as the limit's history reports it.</summary>
/// <param name="Utc">When the limit changed.</param>
/// <param name="ChangedBy">The name it was changed under.</param>
/// <param name="Kind"><c>person</c> or <c>lane</c>.</param>
/// <param name="OldLimit">The limit before.</param>
/// <param name="NewLimit">The limit after.</param>
/// <param name="Reason">Why; for a raise that rode on an add or restore, the reason of that edit.</param>
public sealed record RegressionLimitChangeProjection(string Utc, string ChangedBy, string Kind, int OldLimit, int NewLimit, string? Reason);
