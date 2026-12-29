using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.HandAnalysis;

namespace SIL.Motif.Contract.Review;

/// <summary>
/// A Reading's signature as the grammar lanes write it: an ordered array of morpheme objects with keys sorted at every level.
/// </summary>
public static class ReadingManifestFormat
{
    /// <summary>Whether every morpheme names its entry, MSA, allomorph and a resolved or ambiguous sense.</summary>
    /// <param name="signature">The Reading to test.</param>
    /// <returns>False when the Reading cannot be stated completely.</returns>
    public static bool IsComplete(ReadingSignature signature) =>
        signature.Morphemes.Length > 0 && signature.Morphemes.All(morpheme =>
            morpheme.SenseStatus != ReadingSenseStatus.Unresolved && morpheme.EntryId is not null &&
            morpheme.MsaId is not null && morpheme.AllomorphId is not null &&
            (morpheme.SenseStatus == ReadingSenseStatus.Ambiguous || morpheme.SenseId is not null));

    /// <summary>The identity two signatures share when they are the same Reading: compact, key-sorted JSON.</summary>
    /// <param name="signature">A complete signature.</param>
    /// <returns>The compact encoding of the morpheme array.</returns>
    public static string Key(ReadingSignature signature) => Encode(Lane(signature), compact: true);

    /// <summary>The signature as an array of morpheme objects.</summary>
    /// <param name="signature">A complete signature.</param>
    /// <returns>The array of morpheme objects.</returns>
    public static JsonElement ToElement(ReadingSignature signature)
    {
        using var document = JsonDocument.Parse(Encode(Lane(signature), compact: true));
        return document.RootElement.Clone();
    }

    private static List<object?> Lane(ReadingSignature signature)
    {
        if (!IsComplete(signature)) throw new ArgumentException("The Reading has no complete identity.", nameof(signature));
        return [.. signature.Morphemes.Select(Morph)];
    }

    private static SortedDictionary<string, object?> Morph(ReadingMorpheme morpheme)
    {
        var features = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var feature in morpheme.FeatureValues)
            features[RoleName(feature.Role) + ":" + string.Join("/", feature.FeaturePath)] =
                string.Join(",", feature.ValueIds.Order(StringComparer.Ordinal));
        var result = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["allomorphId"] = morpheme.AllomorphId!, ["entryId"] = morpheme.EntryId!, ["features"] = features,
            ["isStem"] = morpheme.IsStem, ["msaId"] = morpheme.MsaId!,
        };
        if (morpheme.SenseStatus == ReadingSenseStatus.Ambiguous)
            result["senseCandidates"] = morpheme.SenseCandidates.Order(StringComparer.Ordinal).Cast<object?>().ToList();
        else result["senseId"] = morpheme.SenseId!;
        if (morpheme.InflectionTypeId is not null) result["inflectionTypeId"] = morpheme.InflectionTypeId;
        if (morpheme.Derivation is { } derivation)
            result["derivation"] = new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["fromCategoryId"] = derivation.FromCategoryId is null ? null : derivation.FromCategoryId,
                ["toCategoryId"] = derivation.ToCategoryId is null ? null : derivation.ToCategoryId,
            };
        return result;
    }

    private static string RoleName(ReadingFeatureRole role) => role switch
    {
        ReadingFeatureRole.Stem => "stem",
        ReadingFeatureRole.Inflection => "inflection",
        ReadingFeatureRole.DerivationInput => "derivation-input",
        ReadingFeatureRole.DerivationOutput => "derivation-output",
        _ => "derivational-step",
    };

    private static string Encode(object? value, bool compact)
    {
        var text = new StringBuilder();
        Append(text, value, compact);
        return text.ToString();
    }

    private static void Append(StringBuilder text, object? value, bool compact)
    {
        switch (value)
        {
            case null: text.Append("null"); break;
            case bool flag: text.Append(flag ? "true" : "false"); break;
            case long number: text.Append(number.ToString(CultureInfo.InvariantCulture)); break;
            case string content: Quote(text, content); break;
            case IReadOnlyDictionary<string, object?> map:
                text.Append('{');
                var first = true;
                foreach (var (name, item) in map)
                {
                    if (!first) text.Append(compact ? "," : ", ");
                    first = false;
                    Quote(text, name);
                    text.Append(compact ? ":" : ": ");
                    Append(text, item, compact);
                }
                text.Append('}');
                break;
            case IEnumerable<object?> items:
                text.Append('[');
                var separator = "";
                foreach (var item in items)
                {
                    text.Append(separator);
                    separator = compact ? "," : ", ";
                    Append(text, item, compact);
                }
                text.Append(']');
                break;
            default: throw new InvalidOperationException("Unsupported manifest value.");
        }
    }

    // Escapes only the quote, the backslash and control characters, leaving other text as written.
    private static void Quote(StringBuilder text, string value)
    {
        text.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                case '\b': text.Append("\\b"); break;
                case '\f': text.Append("\\f"); break;
                case < ' ': text.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: text.Append(character); break;
            }
        }
        text.Append('"');
    }
}
