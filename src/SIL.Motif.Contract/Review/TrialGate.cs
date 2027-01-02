using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Review;

/// <summary>How a finished Trial reads to a script: nothing lost, a word lost, not fully measured, or grammar left out.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<TrialGateState>))]
public enum TrialGateState
{
    [JsonStringEnumMemberName("green")] Green,
    [JsonStringEnumMemberName("loss")] Loss,
    [JsonStringEnumMemberName("unmeasured")] Unmeasured,
    [JsonStringEnumMemberName("dropped-grammar")] DroppedGrammar,
}

/// <summary>The spelling a gate state has on the wire and in text.</summary>
public static class TrialGateStateNames
{
    /// <summary>The state as <c>gate.state</c> writes it.</summary>
    public static string Name(this TrialGateState state) =>
        state == TrialGateState.DroppedGrammar ? "dropped-grammar" : state.ToString().ToLowerInvariant();
}

/// <summary>
/// The gate of a Trial report. <see cref="TrialGateState.Loss"/> means a measured word went from analysed to
/// no analysis, or lost a confirmed reading, and the author did not list it as an expected loss; the gate reads the retained evidence, so
/// the review sets chosen for the Trial do not change it.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialGate(
    [property: JsonRequired] TrialGateState State,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason,
    [property: JsonRequired] long LostWords,
    [property: JsonRequired] IReadOnlyList<string> ExpectedLosses,
    [property: JsonRequired] IReadOnlyList<string> UnexpectedLosses,
    [property: JsonRequired] IReadOnlyList<string> StoppedWords) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>How many stopped words the gate judged when <see cref="StoppedWords"/> was cut to the first few; null when it names them all.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StoppedWordsTotal { get; init; }

    /// <summary>
    /// Every kind of hold, in the order <see cref="Reason"/> lists them; empty for a green gate. Null on a report saved
    /// without typed holds, which says nothing about which holds it has.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialHold>? Holds { get; init; }

    /// <summary>Whether <see cref="Reason"/> ends by saying what clears the gate; null when <see cref="Holds"/> was not saved.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReasonEndsWithRemedy { get; init; }

    /// <summary>Registered <c>[[review-word-set]]</c> ids omitted from <c>[gate] word-sets</c> at capture, sorted ordinally; absent when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnlistedWordSets { get; init; }

    /// <summary><c>SharedSettings/*.jsonl</c> files not registered in <c>.motif.toml</c> at capture, sorted ordinally; absent when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnregisteredWordSets { get; init; }

    /// <summary>Registered or <c>SharedSettings</c> review word set files that could not be loaded at capture, sorted ordinally; absent when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UnreadableWordSet>? UnreadableWordSets { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (!Enum.IsDefined(State) || LostWords is < 0 or > 9007199254740991L ||
            ExpectedLosses is null || ExpectedLosses.Any(item => item is null) ||
            UnexpectedLosses is null || UnexpectedLosses.Any(item => item is null) ||
            StoppedWords is null || StoppedWords.Any(item => item is null) || Holds?.Any(item => item is null) == true ||
            UnlistedWordSets?.Any(item => item is null) == true ||
            UnregisteredWordSets?.Any(item => item is null) == true ||
            UnreadableWordSets?.Any(item => item is null || string.IsNullOrWhiteSpace(item.Path) || string.IsNullOrWhiteSpace(item.Reason)) == true)
            throw new JsonException("Invalid TrialGate.");
    }
}

/// <summary>A named stopped case with its producer-attributed cause on one side of a Trial.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialStoppedWord(
    [property: JsonRequired] string CaseKey,
    [property: JsonRequired] string Word,
    [property: JsonRequired] Side Side,
    [property: JsonRequired] IReadOnlyList<string> Reasons,
    [property: JsonRequired] IReadOnlyList<string> Details) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>The producer outcome, including an observed stop with no morphology packet.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (CaseKey is null || Word is null || !Enum.IsDefined(Side) || Reasons is null ||
            Reasons.Any(item => item is null) || Details is null || Details.Any(item => item is null))
            throw new JsonException("Invalid TrialStoppedWord.");
    }
}

/// <summary>A named reading lost from a word, including its frozen expectation identities.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialLostReading(
    [property: JsonRequired] string Word,
    [property: JsonRequired] string CaseKey,
    [property: JsonRequired] string ReadingIdentity,
    [property: JsonRequired] bool Approved,
    [property: JsonRequired] bool ReferenceConfirmed,
    [property: JsonRequired] IReadOnlyList<string> AssertionIds) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>
    /// The canonical Reading that lost copies, shared with the export. Present on a retirement row for a waived word,
    /// where <see cref="ReadingIdentity"/> is its <see cref="ReadingSignature.Id"/> and the assertion fields name any
    /// frozen expectation the lost Reading matched. Rows with a signature (the retirement multiset) and rows without
    /// one (confirmed losses of frozen expectations) describe the same loss from two sides: a gate must read each kind
    /// on its own and must not sum across the two kinds.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReadingSignature? Signature { get; init; }

    /// <summary>The copies of <see cref="Signature"/> the parser emitted before this case and no longer emits after it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Count { get; init; }

    /// <summary>The lexicon-backed Reading copies the case still emits after the change, whatever their signature.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RemainingReadingCount { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Word is null || CaseKey is null || ReadingIdentity is null || AssertionIds is null ||
            AssertionIds.Any(item => item is null)) throw new JsonException("Invalid TrialLostReading.");
        var counted = Signature is not null;
        if (counted != (Count is not null) || counted != (RemainingReadingCount is not null) ||
            Count is < 1 or > 9007199254740991L || RemainingReadingCount is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid TrialLostReading retirement counts.");
    }
}

/// <summary>
/// States, bound to one saved report, whether the signature rows of <see cref="TrialLosses.NewlyLostReadings"/> cover the
/// full retirement multiset of the waived words across every measured case. A script may rely on the rows only when
/// <see cref="Complete"/> is true.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialRetirementAttestation(
    [property: JsonRequired] string ReportDigest,
    [property: JsonRequired] bool Complete,
    [property: JsonRequired] IReadOnlyList<string> WaivedWords,
    [property: JsonRequired] long CaseCount,
    [property: JsonRequired] long LostCopies,
    [property: JsonRequired] long RowCount,
    [property: JsonRequired] IReadOnlyList<string> Limitations) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>The cursor for the next page of signature rows. Absent on the stored report and on the last page; set by a read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>Each waived word whose evidence cannot be relied on, as the word, a TAB and the reason; absent when every word was measured.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnresolvedWords { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (UnresolvedWords is not null && UnresolvedWords.Any(item => item is null))
            throw new JsonException("Invalid TrialRetirementAttestation.");
        if (ReportDigest is null || WaivedWords is null || WaivedWords.Any(item => item is null) ||
            Limitations is null || Limitations.Any(item => item is null) ||
            CaseCount is < 0 or > 9007199254740991L || LostCopies is < 0 or > 9007199254740991L ||
            RowCount is < 0 or > 9007199254740991L ||
            Complete && Limitations.Count > 0)
            throw new JsonException("Invalid TrialRetirementAttestation.");
    }
}

/// <summary>
/// Counts distinct spellings that lost at least one reading (or copy) and still have at least one reading left. A reading
/// that changed only its feature values, swapped an affix allomorph, or narrowed unresolved stem senses is not lost.
/// Advisory only; never a hold.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialPartialLosses(
    [property: JsonRequired] long WordCount,
    [property: JsonRequired] long UndeclaredWordCount) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>
    /// The words whose readings changed only their feature values. Null when there is none, and on a report that counted
    /// them as partial losses.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialFeatureOnlyChanges? FeatureOnly { get; init; }

    /// <summary>
    /// The words whose readings swapped only an affix allomorph of the same entry and MSA. Null when there is none, and
    /// on a report that counted them as partial losses.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialAllomorphOnlyChanges? AllomorphOnly { get; init; }

    /// <summary>
    /// The words whose readings narrowed or changed unresolved stem sense candidates while keeping every resolved sense.
    /// Null when there is none, and on a report that counted them as partial losses.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialSenseReducedChanges? SenseReduced { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (WordCount is < 0 or > 9007199254740991L ||
            UndeclaredWordCount is < 0 or > 9007199254740991L ||
            UndeclaredWordCount > WordCount)
            throw new JsonException("Invalid TrialPartialLosses.");
    }
}

/// <summary>Words whose readings changed only their feature values.</summary>
/// <param name="WordCount">The words, each counted once.</param>
/// <param name="Changes">Each feature value added to or removed from a morpheme; the count is of words.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialFeatureOnlyChanges(
    [property: JsonRequired] long WordCount,
    [property: JsonRequired] IReadOnlyList<FeatureChangeGroup> Changes);

/// <summary>One affix allomorph swap grouped across words.</summary>
/// <param name="EntryId">The lexical entry id (or display name after read-time naming).</param>
/// <param name="MsaId">The morphosyntactic analysis id.</param>
/// <param name="OldAllomorphId">The replaced allomorph id (or display form after read-time naming).</param>
/// <param name="NewAllomorphId">The replacement allomorph id (or display form after read-time naming).</param>
/// <param name="Count">The distinct words affected.</param>
/// <param name="ExampleWord">The ordinally smallest example word.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AllomorphChangeGroup(
    [property: JsonRequired] string EntryId,
    [property: JsonRequired] string MsaId,
    [property: JsonRequired] string OldAllomorphId,
    [property: JsonRequired] string NewAllomorphId,
    [property: JsonRequired] long Count,
    [property: JsonRequired] string ExampleWord) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (EntryId is null || MsaId is null || OldAllomorphId is null || NewAllomorphId is null ||
            ExampleWord is null || Count is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid AllomorphChangeGroup.");
    }
}

/// <summary>Words whose readings swapped only an affix allomorph.</summary>
/// <param name="WordCount">The words, each counted once.</param>
/// <param name="Changes">Each distinct allomorph swap; the count is of words.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialAllomorphOnlyChanges(
    [property: JsonRequired] long WordCount,
    [property: JsonRequired] IReadOnlyList<AllomorphChangeGroup> Changes) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (WordCount is < 0 or > 9007199254740991L || Changes is null || Changes.Any(item => item is null))
            throw new JsonException("Invalid TrialAllomorphOnlyChanges.");
    }
}

/// <summary>One unresolved sense-candidate narrowing grouped across words.</summary>
/// <param name="EntryId">The lexical entry id (or display name after read-time naming).</param>
/// <param name="MsaId">The morphosyntactic analysis id.</param>
/// <param name="RemovedSenseIds">The sense ids removed from the candidate set (or display glosses after read-time naming).</param>
/// <param name="Count">The distinct words affected.</param>
/// <param name="ExampleWord">The ordinally smallest example word.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SenseReducedGroup(
    [property: JsonRequired] string EntryId,
    [property: JsonRequired] string MsaId,
    [property: JsonRequired] IReadOnlyList<string> RemovedSenseIds,
    [property: JsonRequired] long Count,
    [property: JsonRequired] string ExampleWord) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (EntryId is null || MsaId is null || RemovedSenseIds is null || RemovedSenseIds.Any(item => item is null) ||
            ExampleWord is null || Count is < 0 or > 9007199254740991L)
            throw new JsonException("Invalid SenseReducedGroup.");
    }
}

/// <summary>Words whose readings narrowed unresolved stem senses.</summary>
/// <param name="WordCount">The words, each counted once.</param>
/// <param name="Changes">Each distinct sense-candidate narrowing; the count is of words.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialSenseReducedChanges(
    [property: JsonRequired] long WordCount,
    [property: JsonRequired] IReadOnlyList<SenseReducedGroup> Changes) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (WordCount is < 0 or > 9007199254740991L || Changes is null || Changes.Any(item => item is null))
            throw new JsonException("Invalid TrialSenseReducedChanges.");
    }
}

/// <summary>Exact named losses retained with the summary when optional detail rows are unavailable.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialLosses(
    [property: JsonRequired] IReadOnlyList<string> NewNoParseWords,
    [property: JsonRequired] IReadOnlyList<string> NewApprovedLossWords,
    [property: JsonRequired] IReadOnlyList<TrialLostReading> NewlyLostReadings) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>Present when the Trial waived words; see <see cref="TrialRetirementAttestation"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialRetirementAttestation? RetirementAttestation { get; init; }

    /// <summary>
    /// Counts distinct spellings that lost at least one reading (or copy) and still have at least one reading left.
    /// Advisory only; never a hold. Absent on reports saved before this count was recorded.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrialPartialLosses? PartialLosses { get; init; }

    /// <summary>
    /// Readings lost from gold words that keep another reading, grouped by cause: the groups that hold the Trial and the
    /// declared ones. Null on a report made before this was judged, which says nothing about such losses.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialLostCause>? LostGoldReadings { get; init; }

    /// <summary>The old and new readings of each word with a declared lost reading; absent when none was declared.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialDeclaredReadings>? DeclaredLostReadings { get; init; }

    /// <summary>What the declared lines name that matched no lost reading; absent when every line matched.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnmatchedLostReadingLines { get; init; }

    /// <summary>
    /// The distinct spellings affected by any measured loss. A retirement row that matched no frozen expectation records
    /// a waived word's lost copy; it is not itself a confirmed loss and adds no word.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> Words => NewNoParseWords.Concat(NewApprovedLossWords)
        .Concat(NewlyLostReadings.Where(reading => reading.Signature is null || reading.Approved || reading.ReferenceConfirmed)
            .Select(reading => reading.Word)).Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal).ToArray();

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (NewNoParseWords is null || NewNoParseWords.Any(item => item is null) ||
            NewApprovedLossWords is null || NewApprovedLossWords.Any(item => item is null) ||
            NewlyLostReadings is null || NewlyLostReadings.Any(item => item is null))
            throw new JsonException("Invalid TrialLosses.");
    }
}
