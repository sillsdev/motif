using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>What lost readings of gold words have in common, and how many words lost a reading that contains it.</summary>
/// <param name="Cause">The declaration key: <c>allomorph</c>, <c>msa</c>, <c>entry</c> or <c>inflection-type</c>, a colon and the id.</param>
/// <param name="WordCount">How many gold words lost a reading under this cause.</param>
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

/// <summary>How a cause of lost readings is written, matched and declared.</summary>
public static class LostReadingCauses
{
    private static readonly (string Kind, Func<ReadingMorpheme, string?> Id)[] Kinds =
    [
        ("allomorph", morpheme => morpheme.AllomorphId),
        ("msa", morpheme => morpheme.MsaId),
        ("entry", morpheme => morpheme.EntryId),
        ("inflection-type", morpheme => morpheme.InflectionTypeId),
    ];

    /// <summary>Whether a reading contains the cause.</summary>
    public static bool Contains(ReadingSignature reading, string cause)
    {
        var split = cause.IndexOf(':', StringComparison.Ordinal);
        if (split < 0) return false;
        var kind = cause[..split];
        var id = cause[(split + 1)..];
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
        return "reading:" + lost.Id;
    }

    /// <summary>Reads <c>cause</c> TAB <c>reason</c> lines; the error names the first line that is not one.</summary>
    public static (IReadOnlyList<(string Cause, string Reason)> Lines, string? Error) Parse(IReadOnlyList<string>? lines,
        string input = "--expect-lost-reading")
    {
        var result = new List<(string, string)>();
        foreach (var (line, index) in (lines ?? []).Select((line, index) => (line, index)))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\t', 2);
            var cause = parts[0].Trim();
            var split = cause.IndexOf(':', StringComparison.Ordinal);
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]) || split < 0 || split == cause.Length - 1 ||
                !Kinds.Any(item => item.Kind == cause[..split]))
                return (result, $"{input} line {index + 1} is not a cause (allomorph:, msa:, entry: or inflection-type: and an id), " +
                    "a TAB and a reason.");
            result.Add((cause, parts[1].Trim()));
        }
        return (result, null);
    }
}
