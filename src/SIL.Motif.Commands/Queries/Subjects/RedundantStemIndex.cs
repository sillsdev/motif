using System.Text;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Query.Subjects;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>One way a stem's lexeme form spells another stem plus a derivational affix.</summary>
/// <param name="Base">The base entry.</param>
/// <param name="BaseForm">The base's form that matched.</param>
/// <param name="Affix">The derivational affix entry.</param>
/// <param name="AffixForm">The affix allomorph that matched, without edge hyphens.</param>
/// <param name="Direction"><c>suffix</c> when the stem is base then affix, <c>prefix</c> when affix then base.</param>
/// <param name="CategoryCheck"><c>match</c>, <c>open</c>, <c>from-only</c>, <c>to-only</c> or <c>mismatch</c>.</param>
/// <param name="GlossMatch">True when the stem's first gloss contains the base's first gloss.</param>
internal sealed record RedundancyCandidate(ILexEntry Base, string BaseForm, ILexEntry Affix, string AffixForm, string Direction, string CategoryCheck, bool GlossMatch)
{
    /// <summary>The candidate's grade: <c>strong</c>, <c>category</c> or <c>form</c>.</summary>
    public string Grade => CategoryCheck == "match" ? GlossMatch ? "strong" : "category" : "form";
}

/// <summary>Finds, for each stem entry, the stems and derivational affixes whose forms spell it; one pass over the lexicon builds two spelling indexes.</summary>
internal sealed class RedundantStemIndex
{
    private readonly Dictionary<string, List<(ILexEntry Entry, string Form)>> _bases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(ILexEntry Entry, string Form, bool Suffix, bool Prefix)>> _affixes = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, List<IMoDerivAffMsa>> _derivations = [];
    private readonly Func<ILexEntry, string> _gloss;
    private readonly Func<IMoForm, string?> _text;

    public RedundantStemIndex(IEnumerable<ILexEntry> entries, Func<IMoForm, string?> text, Func<ILexEntry, string> gloss)
    {
        _text = text;
        _gloss = gloss;
        foreach (var entry in entries)
        {
            if (entry.LexemeFormOA is not { } lexeme) continue;
            var derivations = entry.MorphoSyntaxAnalysesOC.OfType<IMoDerivAffMsa>().ToList();
            if (derivations.Count > 0)
            {
                _derivations[entry.Guid] = derivations;
                foreach (var form in AllForms(entry, lexeme))
                {
                    if (Key(form, trimMarkers: true) is not { } key) continue;
                    var (suffix, prefix) = Directions(form.MorphTypeRA ?? lexeme.MorphTypeRA);
                    if (!_affixes.TryGetValue(key, out var list)) _affixes[key] = list = [];
                    list.Add((entry, key, suffix, prefix));
                }
            }
            if (lexeme is IMoAffixForm) continue;
            foreach (var form in AllForms(entry, lexeme))
            {
                if (Key(form, trimMarkers: false) is not { } key) continue;
                if (!_bases.TryGetValue(key, out var list)) _bases[key] = list = [];
                list.Add((entry, key));
            }
        }
    }

    /// <summary>True when <paramref name="entry"/> is a stem the index can test.</summary>
    public static bool IsStem(ILexEntry entry) => entry.LexemeFormOA is { } lexeme && lexeme is not IMoAffixForm;

    /// <summary>The candidates for a stem entry, strongest first.</summary>
    public IReadOnlyList<RedundancyCandidate> For(ILexEntry stem)
    {
        if (!IsStem(stem) || stem.LexemeFormOA is not { } lexeme || Key(lexeme, trimMarkers: false) is not { } form) return [];
        var found = new List<RedundancyCandidate>();
        for (var split = 1; split < form.Length; split++)
        {
            var (left, right) = (form[..split], form[split..]);
            if (_affixes.TryGetValue(right, out var suffixes) && _bases.TryGetValue(left, out var leftBases))
                Add(found, stem, leftBases, suffixes.Where(affix => affix.Suffix), "suffix");
            if (_affixes.TryGetValue(left, out var prefixes) && _bases.TryGetValue(right, out var rightBases))
                Add(found, stem, rightBases, prefixes.Where(affix => affix.Prefix), "prefix");
        }
        return [.. found.OrderByDescending(candidate => Rank(candidate)).ThenBy(candidate => candidate.Base.Guid).ThenBy(candidate => candidate.Affix.Guid)];
    }

    private void Add(List<RedundancyCandidate> found, ILexEntry stem, List<(ILexEntry Entry, string Form)> bases,
        IEnumerable<(ILexEntry Entry, string Form, bool Suffix, bool Prefix)> affixes, string direction)
    {
        foreach (var affix in affixes)
            foreach (var candidate in bases.Where(candidate => candidate.Entry.Guid != stem.Guid && candidate.Entry.Guid != affix.Entry.Guid).DistinctBy(candidate => candidate.Entry.Guid))
            {
                var baseGloss = Fold(_gloss(candidate.Entry));
                var glossMatch = baseGloss.Length > 0 && Fold(_gloss(stem)).Contains(baseGloss, StringComparison.Ordinal);
                if (found.Any(known => known.Base.Guid == candidate.Entry.Guid && known.Affix.Guid == affix.Entry.Guid && known.Direction == direction)) continue;
                found.Add(new RedundancyCandidate(candidate.Entry, candidate.Form, affix.Entry, affix.Form, direction,
                    CategoryCheck(candidate.Entry, affix.Entry, stem), glossMatch));
            }
    }

    private static int Rank(RedundancyCandidate candidate) => candidate.Grade switch { "strong" => 2, "category" => 1, _ => 0 };

    // The best relation over the affix's analyses; a side an analysis leaves unnamed counts as fitting.
    private string CategoryCheck(ILexEntry baseEntry, ILexEntry affix, ILexEntry stem)
    {
        var baseCategories = LexiconFilter.MsaCategories(baseEntry).ToList();
        var stemCategories = LexiconFilter.MsaCategories(stem).ToList();
        var best = "mismatch";
        foreach (var msa in _derivations[affix.Guid])
        {
            var from = msa.FromPartOfSpeechRA is { } fromCategory ? baseCategories.Any(category => Within(category, fromCategory)) : (bool?)null;
            var to = msa.ToPartOfSpeechRA is { } toCategory ? stemCategories.Any(category => Within(category, toCategory)) : (bool?)null;
            var check = (from, to) switch
            {
                (null, null) => "open",
                (true or null, true or null) => "match",
                (true, false) => "from-only",
                (false, true or null) => "to-only",
                (null, false) => "from-only",
                _ => "mismatch",
            };
            if (Strength(check) > Strength(best)) best = check;
        }
        return best;
    }

    private static int Strength(string check) => check switch { "match" => 3, "open" => 2, "mismatch" => 0, _ => 1 };

    // True when category is the target or one of its subcategories.
    private static bool Within(IPartOfSpeech category, IPartOfSpeech target)
    {
        for (ICmObject? current = category; current is IPartOfSpeech pos; current = pos.Owner)
            if (pos.Guid == target.Guid) return true;
        return false;
    }

    private static (bool Suffix, bool Prefix) Directions(IMoMorphType? type)
    {
        var id = type?.Guid;
        if (id == MoMorphTypeTags.kguidMorphSuffix || id == MoMorphTypeTags.kguidMorphEnclitic || id == MoMorphTypeTags.kguidMorphSuffixingInterfix) return (true, false);
        if (id == MoMorphTypeTags.kguidMorphPrefix || id == MoMorphTypeTags.kguidMorphProclitic || id == MoMorphTypeTags.kguidMorphPrefixingInterfix) return (false, true);
        return (true, true);
    }

    private static IEnumerable<IMoForm> AllForms(ILexEntry entry, IMoForm lexeme) => entry.AlternateFormsOS.Prepend(lexeme);

    private string? Key(IMoForm form, bool trimMarkers)
    {
        if (_text(form) is not { Length: > 0 } text) return null;
        var normal = text.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        if (trimMarkers) normal = normal.Trim('-', '=');
        return normal.Length == 0 ? null : normal;
    }

    private static string Fold(string text) => SubjectFilterRules.Fold(text);
}
