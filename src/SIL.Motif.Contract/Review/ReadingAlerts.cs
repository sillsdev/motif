using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>One kind of Alert a Trial raises on a reading change, and what the kind means for Apply.</summary>
/// <param name="Name">The kind as the summary, the rows and the readings subject spell it.</param>
/// <param name="Regression">Whether the kind is a regression: the Trial's own words for a loss no person has accepted.</param>
/// <param name="BlocksAutonomousApply">Whether an autonomous Apply needs an Answer for each Alert of the kind.</param>
public sealed record ReadingAlertKind(string Name, bool Regression, bool BlocksAutonomousApply);

/// <summary>The kinds of Alert a Trial's reading changes raise, in the order the summary lists them.</summary>
public static class ReadingAlertKinds
{
    /// <summary>A human approval's Reading is lost.</summary>
    public const string ApprovedLost = "approved-lost";

    /// <summary>The Readings of a word with a human approval change in some other way.</summary>
    public const string ApprovedChanged = "approved-changed";

    /// <summary>A word marked misspelled, in FieldWorks or in the Motif store, gains a Reading.</summary>
    public const string MisspelledGained = "misspelled-gained";

    /// <summary>A word gains a Reading that matches a human-disapproved analysis.</summary>
    public const string DisapprovedGained = "disapproved-gained";

    /// <summary>A human-approved word gains another Reading.</summary>
    public const string UnexpectedHomograph = "unexpected-homograph";

    /// <summary>Any other word keeps its Readings and gains one, and the words that do so are over the slop share.</summary>
    public const string NewlyDoubled = "newly-doubled";

    /// <summary>An assistant-approved Reading changes.</summary>
    public const string AssistantApprovedChanged = "assistant-approved-changed";

    /// <summary>A word gains a Reading that matches an assistant-disapproved analysis.</summary>
    public const string AssistantDisapprovedGained = "assistant-disapproved-gained";

    /// <summary>An Answer names a change or group that is not in the current Trial.</summary>
    public const string AnswersUnused = "answers-unused";

    /// <summary>A word the Trial measured only as a canary, from outside the Affected Set, changes a Reading: the set missed it.</summary>
    public const string CanaryChanged = "canary-changed";

    /// <summary>A Reading is lost from a word no person has approved.</summary>
    public const string Lost = "lost";

    /// <summary>A Reading changes on a word no person has approved, and the word still parses.</summary>
    public const string Changed = "changed";

    /// <summary>Every kind, with whether it is a regression and whether it blocks an autonomous Apply.</summary>
    public static readonly IReadOnlyList<ReadingAlertKind> All =
    [
        new(ApprovedLost, true, true), new(MisspelledGained, true, true), new(DisapprovedGained, true, true),
        new(ApprovedChanged, false, true), new(UnexpectedHomograph, false, true), new(NewlyDoubled, false, true),
        new(AssistantApprovedChanged, false, true), new(AssistantDisapprovedGained, false, true),
        new(CanaryChanged, false, true), new(AnswersUnused, false, false), new(Lost, false, true), new(Changed, false, true),
    ];

    /// <summary>The kind with this name, or null.</summary>
    public static ReadingAlertKind? Find(string name) => All.FirstOrDefault(kind => kind.Name == name);
}

/// <summary>One Alert: a reading change a Trial flags.</summary>
/// <param name="Word">The measured spelling, in NFC, or empty for an Answer that names no change.</param>
/// <param name="ChangeId">The change's id, or the id an unused Answer named.</param>
/// <param name="Group">The change's signature group, or empty for an unused Answer.</param>
/// <param name="Kind">One of <see cref="ReadingAlertKinds"/>.</param>
/// <param name="Mechanism">The swap's class (<see cref="ReadingMechanisms"/>, plus its alert-only classes), or null for an unused Answer. A display field: no id or digest reads it.</param>
public sealed record ReadingAlert(string Word, string ChangeId, string Group, string Kind, string? Mechanism = null);

/// <summary>One grouped feature change across <c>features-changed</c> alert readings.</summary>
/// <param name="Morpheme">Human-readable morpheme name (or canonical id if unavailable).</param>
/// <param name="Feature">Human-readable feature name (or canonical id path if unavailable).</param>
/// <param name="Value">Human-readable feature value name (or canonical id if unavailable).</param>
/// <param name="Change">Either <c>added</c> or <c>removed</c>.</param>
/// <param name="Count">Number of reading swaps showing this change.</param>
/// <param name="ExampleWord">One example word exhibiting this change.</param>
public sealed record FeatureChangeGroup(
    string Morpheme,
    string Feature,
    string Value,
    string Change,
    long Count,
    string ExampleWord);

/// <summary>How many Alerts a Trial raised, and the doubling measure behind <see cref="ReadingAlertKinds.NewlyDoubled"/>.</summary>
/// <param name="Total">Every Alert.</param>
/// <param name="Regressions">The Alerts whose kind is a regression.</param>
/// <param name="Kinds">The Alerts of each kind, every kind listed in the table's order.</param>
/// <param name="DoubledWords">The words that parsed before and have more Readings after, whether or not they raised an Alert.</param>
/// <param name="ParsedBefore">The measured words that parsed before the change.</param>
/// <param name="DoubledShare">The doubled words as a share of the measured words that parsed before, 0 when none parsed.</param>
/// <param name="Slop">The share of doubled words that raises no Alert.</param>
public sealed record ReadingAlertSummary(long Total, long Regressions, IReadOnlyDictionary<string, long> Kinds, long DoubledWords,
    long ParsedBefore, double DoubledShare, double Slop)
{
    /// <summary>Grouped feature diffs for <c>features-changed</c> alerts, largest count first.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FeatureChangeGroup>? FeatureChanges { get; init; }
}

/// <summary>The Alerts of one Trial, computed when the report is read.</summary>
/// <param name="Summary">The counts.</param>
/// <param name="Rows">Every Alert, never cut, ordered by word then change.</param>
public sealed record ReadingAlerts(ReadingAlertSummary Summary, IReadOnlyList<ReadingAlert> Rows);

/// <summary>The identity of a reading change and of the signature group it belongs to.</summary>
public static class ReadingChangeIds
{
    /// <summary>The side of a Reading only the Baseline parsed.</summary>
    public const string Retired = "retired";

    /// <summary>The side of a Reading only the Trial copy parsed.</summary>
    public const string Added = "added";

    /// <summary>The side of a pair of Readings that differ only in sense resolution.</summary>
    public const string Sense = "sense";

    /// <summary>The id of a retired or added Reading of a word: the sha256 of the word in NFD, the side and the signature.</summary>
    public static string Of(string word, string side, ReadingSignature signature) => Hash(word.Normalize(NormalizationForm.FormD), side, signature.Id);

    /// <summary>The id of a sense change: the Reading before and the Reading after are one change.</summary>
    public static string OfSense(string word, ReadingSignature before, ReadingSignature after) =>
        Hash(word.Normalize(NormalizationForm.FormD), Sense, before.Id + "\n" + after.Id);

    /// <summary>The signature group of a retired or added Reading: every word's change of that side and signature shares it.</summary>
    public static string GroupOf(string side, ReadingSignature signature) => Hash(side, signature.Id);

    /// <summary>The signature group of a sense change.</summary>
    public static string GroupOfSense(ReadingSignature before, ReadingSignature after) => Hash(Sense, before.Id + "\n" + after.Id);

    private static string Hash(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));
}
