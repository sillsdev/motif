using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>Lost readings of gold words that one declaration line names: a cause they share, or one word.</summary>
/// <param name="Cause">What the line names: <c>@allomorph:</c>, <c>@msa:</c>, <c>@entry:</c> or <c>@inflection-type:</c> and an id, or a word.</param>
/// <param name="WordCount">How many gold words lost a reading under it.</param>
/// <param name="Words">The first <see cref="TrialGateEvaluation.MaxNamedHeldWords"/> of them in ordinal order.</param>
/// <param name="ApprovedWordCount">How many of them lost a reading somebody approved.</param>
/// <param name="Reason">Why the loss is intended, when it was declared; null for a group that holds the Trial.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialLostCause(
    [property: JsonRequired] string Cause,
    [property: JsonRequired] long WordCount,
    [property: JsonRequired] IReadOnlyList<string> Words,
    [property: JsonRequired] long ApprovedWordCount,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>The line that declares this group, for a file given to <c>--expect-lost-reading</c>.</summary>
    public string DeclarationLine(string reason) => Cause + "\t" + reason;

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Cause is null || Words is null || Words.Any(item => item is null) || WordCount is < 0 or > 9007199254740991L ||
            ApprovedWordCount < 0 || ApprovedWordCount > WordCount)
            throw new JsonException("Invalid TrialLostCause.");
    }
}

/// <summary>The readings of a word whose lost reading was declared, before and after the change, as reading identities.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialDeclaredReadings(
    [property: JsonRequired] string Word,
    [property: JsonRequired] IReadOnlyList<string> OldReadings,
    [property: JsonRequired] IReadOnlyList<string> NewReadings) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (Word is null || OldReadings is null || OldReadings.Any(item => item is null) ||
            NewReadings is null || NewReadings.Any(item => item is null))
            throw new JsonException("Invalid TrialDeclaredReadings.");
    }
}

/// <summary>How a declaration of lost readings is written and matched.</summary>
public static class LostReadingCauses
{
    /// <summary>What starts a cause, so that it is never read as a word.</summary>
    public const char CauseMark = '@';

    /// <summary>The placeholder the hold prints where a reason goes; a line that keeps it has no reason.</summary>
    public const string ReasonPlaceholder = "<reason>";

    private static readonly (string Kind, Func<ReadingMorpheme, string?> Id)[] Kinds =
    [
        ("@allomorph", morpheme => morpheme.AllomorphId),
        ("@msa", morpheme => morpheme.MsaId),
        ("@entry", morpheme => morpheme.EntryId),
        ("@inflection-type", morpheme => morpheme.InflectionTypeId),
    ];

    // For a reading whose parts carry no id at all.
    private const string ReadingKind = "@reading";

    private const string Example = "Example line: walked\tthe old reading was wrong";

    /// <summary>Whether what a line names is a cause and not a word.</summary>
    public static bool IsCause(string what) => what.Length > 0 && what[0] == CauseMark;

    /// <summary>Whether a reading contains the cause.</summary>
    public static bool Contains(ReadingSignature reading, string cause)
    {
        var split = cause.IndexOf(':', StringComparison.Ordinal);
        if (split < 0) return false;
        var kind = cause[..split];
        var id = cause[(split + 1)..];
        if (kind == ReadingKind) return reading.Id == id;
        return Kinds.Any(item => item.Kind == kind && reading.Morphemes.Any(morpheme => item.Id(morpheme) == id));
    }

    /// <summary>The cause that best names why <paramref name="lost"/> went: the first part no remaining reading has.</summary>
    public static string Of(ReadingSignature lost, IReadOnlyCollection<ReadingSignature> remaining)
    {
        foreach (var (kind, id) in Kinds)
            foreach (var morpheme in lost.Morphemes)
                if (id(morpheme) is { } value && !remaining.Any(reading => Contains(reading, kind + ":" + value)))
                    return kind + ":" + value;
        // Every part survives elsewhere, so the loss is of this combination; name its first affix, else its first part.
        var named = lost.Morphemes.FirstOrDefault(morpheme => !morpheme.IsStem) ?? lost.Morphemes[0];
        foreach (var (kind, id) in Kinds)
            if (id(named) is { } value) return kind + ":" + value;
        return ReadingKind + ":" + lost.Id;
    }

    /// <summary>Reads lines of a word or a cause, a TAB and a reason; the error names the first line that is not one.</summary>
    public static (IReadOnlyList<(string What, string Reason)> Lines, string? Error) Parse(IReadOnlyList<string>? lines,
        string input = "--expect-lost-reading")
    {
        var result = new List<(string, string)>();
        var seen = new Dictionary<string, (string Reason, int Line)>(StringComparer.Ordinal);
        var sawContentLine = false;
        foreach (var (line, index) in (lines ?? []).Select((line, index) => (line, index)))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\t', 2);
            if (!sawContentLine && parts.Length == 2 &&
                parts[0].Trim().ToLowerInvariant() is "cause" or "word" &&
                parts[1].Trim().Equals("reason", StringComparison.OrdinalIgnoreCase))
            {
                sawContentLine = true;
                continue;
            }
            sawContentLine = true;
            var what = parts[0].Trim().Normalize(System.Text.NormalizationForm.FormC);
            if (parts.Length != 2 || what.Length == 0 || string.IsNullOrWhiteSpace(parts[1]) || parts[1].Trim() == ReasonPlaceholder)
                return (result, $"{input} line {index + 1}: each line is a word or a cause, a TAB and a reason, and the reason is required. {Example}");
            var split = what.IndexOf(':', StringComparison.Ordinal);
            if (IsCause(what) && (split < 0 || split == what.Length - 1 || (what[..split] != ReadingKind && !Kinds.Any(item => item.Kind == what[..split]))))
                return (result, $"{input} line {index + 1}: a cause is @allomorph:, @msa:, @entry: or @inflection-type: and an id. {Example}");
            var reason = parts[1].Trim();
            if (seen.TryGetValue(what, out var first) && first.Reason != reason)
                return (result, $"{input} lines {first.Line} and {index + 1}: {what} has two different reasons; keep one line.");
            seen.TryAdd(what, (reason, index + 1));
            result.Add((what, reason));
        }
        return (result, null);
    }
}
