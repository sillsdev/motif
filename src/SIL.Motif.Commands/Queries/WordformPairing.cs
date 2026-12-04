using SIL.Motif.Contract.Query.Corpus;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// How the corpus words of <c>--at</c> and <c>--vs</c> are paired. When a Proposal changes wordform spellings or the default vernacular
/// writing system, a word's spelling differs between the sides, so pairing by spelling would make every word new; the pairing is then
/// by wordform object (guid). A word is paired when exactly one wordform holds it and that wordform is in both projects. The wordform
/// is found by its main spelling on either side, else by any spelling it holds, which is where a Transduce leaves the source form. A
/// word with no wordform, several, or one on a single side is unpaired.
/// </summary>
internal sealed class WordformPairing
{
    private readonly Dictionary<string, (string AtForm, string VsForm, bool Transduced)> _paired = new(StringComparer.Ordinal);

    private WordformPairing(string reason) => Reason = reason;

    /// <summary>What changed between the sides, which is why wordforms pair them.</summary>
    public string Reason { get; }

    /// <summary>Whether the word is paired by a wordform.</summary>
    public bool IsPaired(string word) => _paired.ContainsKey(word);

    /// <summary>The word's spelling on the <c>--at</c> side; the word itself when unpaired.</summary>
    public string AtForm(string word) => _paired.TryGetValue(word, out var found) ? found.AtForm : word;

    /// <summary>The word's spelling on the <c>--vs</c> side; the word itself when unpaired.</summary>
    public string VsForm(string word) => _paired.TryGetValue(word, out var found) ? found.VsForm : word;

    /// <summary>
    /// Decides the pairing; null when the sides' wordforms are spelled alike in one default writing system, so pairing by spelling is exact.
    /// </summary>
    public static WordformPairing? Decide(WordformInventory at, WordformInventory vs, IEnumerable<string> words)
    {
        var reasons = new List<string>();
        if (at.DefaultWritingSystem != vs.DefaultWritingSystem)
            reasons.Add($"the default vernacular writing system changed from {Name(vs.DefaultWritingSystem)} to {Name(at.DefaultWritingSystem)}");
        var changed = vs.Count == 0 ? 0 : AllGuids(vs).Count(guid => at.FormOf(guid) is { } now && now != vs.FormOf(guid));
        if (changed > 0) reasons.Add($"{changed} wordforms changed spelling");
        if (reasons.Count == 0) return null;
        var pairing = new WordformPairing(string.Join(" and ", reasons));
        foreach (var word in words)
        {
            var guid = Find(word, at, vs, out var transduced);
            if (guid is null) continue;
            pairing._paired[word] = (at.FormOf(guid)!, vs.FormOf(guid)!, transduced);
        }
        return pairing;
    }

    /// <summary>The count of paired word types that were found by a held spelling rather than a main one.</summary>
    public int ViaTransduction => _paired.Values.Count(value => value.Transduced);

    private static string Name(string tag) => tag.Length == 0 ? "(none)" : tag;

    private static IEnumerable<string> AllGuids(WordformInventory inventory) => inventory.Guids;

    private static string? Find(string word, WordformInventory at, WordformInventory vs, out bool transduced)
    {
        transduced = false;
        var main = new[] { at.GuidByMainForm(word), vs.GuidByMainForm(word) }.Where(guid => guid is not null).Distinct().ToList();
        if (main.Count == 1) return Both(main[0]!, at, vs);
        if (main.Count > 1) return null;
        var any = at.GuidsByAnyForm(word).Concat(vs.GuidsByAnyForm(word)).Distinct().ToList();
        if (any.Count != 1) return null;
        transduced = true;
        return Both(any[0], at, vs);
    }

    private static string? Both(string guid, WordformInventory at, WordformInventory vs) => at.Has(guid) && vs.Has(guid) ? guid : null;
}
