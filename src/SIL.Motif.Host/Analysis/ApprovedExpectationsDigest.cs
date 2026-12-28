using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Analysis;

/// <summary>Identifies the approved morphology used to compute batch correctness.</summary>
public static class ApprovedExpectationsDigest
{
    /// <summary>
    /// Hashes each word that has an approved reading with those readings, independent of their enumeration order. A
    /// word without one adds nothing, whether FieldWorks holds a wordform for it or not.
    /// </summary>
    public static string Compute(IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> expectations)
    {
        ArgumentNullException.ThrowIfNull(expectations);
        return Hash(expectations.Where(pair => pair.Value.Count > 0));
    }

    /// <summary>
    /// Whether <paramref name="stored"/> names these approved readings, as <see cref="Compute"/> writes it or as a
    /// digest that also lists every word without one.
    /// </summary>
    public static bool Matches(string? stored, IReadOnlyDictionary<string, IReadOnlyList<ApprovedMorphology>> expectations) =>
        stored is not null && (stored == Compute(expectations) || stored == Hash(expectations));

    private static string Hash(IEnumerable<KeyValuePair<string, IReadOnlyList<ApprovedMorphology>>> expectations)
    {
        var canonical = expectations.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new
            {
                Word = pair.Key,
                Analyses = pair.Value.Select(value => JsonSerializer.Serialize(value)).Order(StringComparer.Ordinal).ToArray(),
            }).ToArray();
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(canonical));
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
