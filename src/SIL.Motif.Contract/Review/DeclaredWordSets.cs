using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Review;

/// <summary>One declared gate word set as a Trial gated it, in a form a lane can recompute from its own word list.</summary>
/// <param name="Id">The set's id.</param>
/// <param name="Kind">What the gate judges it as: <c>gold</c>, <c>negative</c> or <c>control</c>.</param>
/// <param name="Count">How many distinct words it names.</param>
/// <param name="Sha256">The SHA-256 of its distinct words, each in NFD, ordered by ordinal, each followed by a line feed.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclaredWordSet(
    [property: JsonRequired] string Id,
    [property: JsonRequired] string Kind,
    [property: JsonRequired] long Count,
    [property: JsonRequired] string Sha256) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Kind) || Count < 0 || string.IsNullOrWhiteSpace(Sha256))
            throw new JsonException("Invalid DeclaredWordSet.");
    }

    /// <summary>The set whose words are <paramref name="words"/>, however they are spelled or repeated.</summary>
    public static DeclaredWordSet Of(string id, string kind, IEnumerable<string> words)
    {
        var distinct = words.Select(word => word.Normalize(NormalizationForm.FormD)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        var text = new StringBuilder();
        foreach (var word in distinct) text.Append(word).Append('\n');
        return new DeclaredWordSet(id, kind, distinct.Length,
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))));
    }
}

/// <summary>The declared gate word sets a Trial gated and one digest over all of them.</summary>
/// <param name="Digest">The SHA-256 over each set's id, kind, count and sha256, ordered by id.</param>
/// <param name="Sets">The sets, ordered by id.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DeclaredWordSets(
    [property: JsonRequired] string Digest,
    [property: JsonRequired] IReadOnlyList<DeclaredWordSet> Sets) : IJsonOnDeserialized, IJsonOnSerializing
{
    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(Digest) || Sets is null || Sets.Any(set => set is null))
            throw new JsonException("Invalid DeclaredWordSets.");
    }

    /// <summary>The sets in id order with their overall digest.</summary>
    public static DeclaredWordSets Of(IEnumerable<DeclaredWordSet> sets)
    {
        var ordered = sets.OrderBy(set => set.Id, StringComparer.Ordinal).ToArray();
        var text = new StringBuilder();
        foreach (var set in ordered)
            text.Append(set.Id).Append('\t').Append(set.Kind).Append('\t').Append(set.Count).Append('\t').Append(set.Sha256).Append('\n');
        return new DeclaredWordSets("sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))), ordered);
    }

    /// <summary>The digest as <c>sha256:</c> and 64 lowercase hex digits from a bare or prefixed digest in any case, or null when it is neither.</summary>
    public static string? NormalizeDigest(string? text)
    {
        var hex = (text ?? "").Trim().ToLowerInvariant();
        if (hex.StartsWith("sha256:", StringComparison.Ordinal)) hex = hex["sha256:".Length..];
        return hex.Length == 64 && hex.All(char.IsAsciiHexDigitLower) ? "sha256:" + hex : null;
    }

    /// <summary>One line naming the digest and each set, for text output and gate messages.</summary>
    public string Summary() => Digest + " (" + string.Join(", ", Sets.Select(set => $"{set.Id} {set.Kind} {set.Count}")) + ")";
}
