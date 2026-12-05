using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// For each environment a Dry Run creates or rewrites, prints the letters of every phoneme in its contexts beside the
/// phoneme's label. A label is a romanised name, so a dependent vowel sign and an independent vowel can carry the same one;
/// the letters tell them apart before the environment is applied.
/// </summary>
internal static class EnvironmentLetterNotes
{
    internal static void Append(LcmCache cache, IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var seen = new HashSet<Guid>();
        foreach (var operation in operations)
        {
            if (operation.Kind != PhEnvironmentStringRepresentationOperationKinds.Set || operation.Target is not { } target ||
                operation.After is not { ValueKind: JsonValueKind.Object } after ||
                !repository.TryGetObject(target.ToGuid(), out var found) || found is not IPhEnvironment environment ||
                !seen.Add(environment.Guid)) continue;
            var sides = new List<string>();
            foreach (var side in new[] { "left", "right" })
                if (Letters(cache, repository, after, side) is { Length: > 0 } text) sides.Add($"{side} {text}");
            if (sides.Count == 0) continue;
            var note = $"Environment '{environment.Name.BestAnalysisAlternative.Text}' " +
                $"({environment.StringRepresentation?.Text}), phoneme letters beside labels: {string.Join("; ", sides)}.";
            effects.Add(new(CanonicalId.FromGuid(environment.Guid), ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = note }, JsonSerializer.SerializeToElement(new { warning = note })));
        }
    }

    private static string Letters(LcmCache cache, ICmObjectRepository repository, JsonElement after, string side)
    {
        if (!after.TryGetProperty(side, out var contexts) || contexts.ValueKind != JsonValueKind.Array) return "";
        var items = new List<string>();
        foreach (var context in contexts.EnumerateArray())
        {
            if (!context.TryGetProperty("phoneme", out var id) || id.GetString() is not { } text ||
                !CanonicalId.TryParse(text, out var parsed) || !repository.TryGetObject(parsed.ToGuid(), out var found) ||
                found is not IPhPhoneme phoneme) continue;
            items.Add($"{PhonemeLetters.Describe(cache, phoneme)}");
        }
        return string.Join(", ", items);
    }
}

/// <summary>The label and written letters of a phoneme, as one short description.</summary>
public static class PhonemeLetters
{
    /// <summary>The letters of each code of <paramref name="phoneme"/>, the default vernacular writing system first, one per writing system.</summary>
    public static IReadOnlyList<string> Of(LcmCache cache, IPhPhoneme phoneme)
    {
        var letters = new List<string>();
        foreach (var code in phoneme.CodesOS)
        {
            var ids = code.Representation.AvailableWritingSystemIds.OrderBy(ws => ws == cache.DefaultVernWs ? 0 : 1).ThenBy(ws => ws);
            foreach (var ws in ids)
                if (code.Representation.get_String(ws)?.Text is { Length: > 0 } text)
                {
                    var tag = cache.WritingSystemFactory.GetStrFromWs(ws);
                    letters.Add(ws == cache.DefaultVernWs ? text : $"{tag}: {text}");
                }
        }
        return letters.Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static string Describe(LcmCache cache, IPhPhoneme phoneme)
    {
        var label = phoneme.Name.BestAnalysisAlternative.Text;
        var letters = Of(cache, phoneme);
        return $"'{label}' [letters {(letters.Count == 0 ? "none" : string.Join(" / ", letters.Select(letter => $"'{letter}'")))}]";
    }
}
