using SIL.LCModel;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// A stem a Draft adds with no value for a feature that nearly every like stem has one for. Such a stem agrees with every
/// value, so the parser reads forms the language does not have, and no lost or never word shows it.
/// </summary>
internal static class MissingFeatureValues
{
    /// <summary>The fewest like stems that say anything about what a new one should have.</summary>
    internal const int MinimumStems = 20;

    /// <summary>The share of the like stems, in percent, that must have a value for its absence to be told.</summary>
    internal const int MinimumPercentWithValue = 95;

    /// <param name="Entry">The owning entry.</param>
    /// <param name="Headword">What names it.</param>
    /// <param name="PartOfSpeech">The stem's part of speech.</param>
    /// <param name="InflectionClass">The class it is compared in, or null.</param>
    /// <param name="Features">Each feature it has a value for, as the ids from the outermost feature in.</param>
    internal sealed record Stem(Guid Entry, string Headword, Guid PartOfSpeech, Guid? InflectionClass,
        IReadOnlyCollection<string> Features);

    internal sealed record Gap(Guid PartOfSpeech, Guid? InflectionClass, string Feature, int Stems, int WithValue,
        IReadOnlyList<string> Headwords);

    /// <summary>The features the <paramref name="added"/> stems lack although the <paramref name="others"/> have them.</summary>
    internal static IReadOnlyList<Gap> Find(IReadOnlyList<Stem> others, IReadOnlyList<Stem> added)
    {
        var gaps = new List<Gap>();
        foreach (var group in added.GroupBy(stem => (stem.PartOfSpeech, stem.InflectionClass)))
        {
            // One entry counts once, whichever of its analyses names the value.
            var like = others.Where(stem => (stem.PartOfSpeech, stem.InflectionClass) == group.Key)
                .GroupBy(stem => stem.Entry)
                .Select(entry => entry.SelectMany(stem => stem.Features).ToHashSet(StringComparer.Ordinal)).ToArray();
            if (like.Length < MinimumStems) continue;
            foreach (var feature in like.SelectMany(features => features).Distinct().Order(StringComparer.Ordinal))
            {
                var with = like.Count(features => features.Contains(feature));
                if (with * 100 < like.Length * MinimumPercentWithValue) continue;
                var without = group.GroupBy(stem => stem.Entry)
                    .Where(entry => !entry.Any(stem => stem.Features.Contains(feature)))
                    .Select(entry => entry.First().Headword).ToArray();
                if (without.Length > 0)
                    gaps.Add(new Gap(group.Key.PartOfSpeech, group.Key.InflectionClass, feature, like.Length, with, without));
            }
        }
        return gaps;
    }

    /// <summary>The notices for <paramref name="proposal"/>, read from the copy it is applied to.</summary>
    public static IReadOnlyList<CheckMissingValue> Read(LcmCache cache, Contract.Model.Proposal proposal)
    {
        var created = proposal.Operations
            .Where(operation => operation.Kind == LexDbEntriesOperationKinds.Create && operation.EntityId is not null)
            .Select(operation => operation.EntityId!.Value.ToGuid()).ToHashSet();
        if (created.Count == 0) return [];
        var stems = cache.ServiceLocator.GetInstance<IMoStemMsaRepository>().AllInstances()
            .Where(msa => msa.PartOfSpeechRA is not null && msa.Owner is ILexEntry { DoNotUseForParsing: false })
            .ToLookup(msa => created.Contains(msa.Owner.Guid));
        if (!stems[true].Any()) return [];
        var added = stems[true].Select(msa => Of(msa, named: true)).ToArray();
        var compared = added.Select(stem => stem.PartOfSpeech).ToHashSet();
        var others = stems[false].Where(msa => compared.Contains(msa.PartOfSpeechRA.Guid)).Select(msa => Of(msa, named: false)).ToArray();

        var objects = cache.ServiceLocator.ObjectRepository;
        string Name(Guid id) => objects.GetObject(id) switch
        {
            ICmPossibility category => category.Name.BestAnalysisAlternative.Text,
            IMoInflClass inflectionClass => inflectionClass.Name.BestAnalysisAlternative.Text,
            IFsFeatDefn feature => feature.Name.BestAnalysisAlternative.Text,
            var other => other.ShortName,
        };
        return Find(others, added)
            .Select(gap => new CheckMissingValue(Name(gap.PartOfSpeech),
                gap.InflectionClass is { } id ? Name(id) : null,
                string.Join('.', gap.Feature.Split('/').Select(part => Name(Guid.Parse(part)))), gap.Stems,
                gap.WithValue, gap.Headwords.Count,
                gap.Headwords.Order(StringComparer.Ordinal).Take(CheckMissingValue.NamesShown).ToArray()))
            .OrderBy(row => row.PartOfSpeech, StringComparer.Ordinal)
            .ThenBy(row => row.InflectionClass, StringComparer.Ordinal)
            .ThenBy(row => row.Feature, StringComparer.Ordinal).ToArray();

        // A headword costs a read of the entry, and only added stems are named.
        static Stem Of(IMoStemMsa msa, bool named)
        {
            var values = new List<string>();
            Collect(msa.MsFeaturesOA, "", values);
            var headword = named ? ((ILexEntry)msa.Owner).HeadWord?.Text ?? msa.Owner.Guid.ToString("D") : "";
            return new Stem(msa.Owner.Guid, headword,
                msa.PartOfSpeechRA.Guid, (msa.InflectionClassRA ?? DefaultClass(msa.PartOfSpeechRA))?.Guid, values);
        }
    }

    // A stem that names no class takes its part of speech's default, or that of the nearest one above it.
    private static IMoInflClass? DefaultClass(IPartOfSpeech? category)
    {
        while (category is not null && category.DefaultInflectionClassRA is null) category = category.Owner as IPartOfSpeech;
        return category?.DefaultInflectionClassRA;
    }

    private static void Collect(IFsFeatStruc? structure, string prefix, List<string> values)
    {
        if (structure is null) return;
        foreach (var specification in structure.FeatureSpecsOC)
        {
            if (specification.FeatureRA is null) continue;
            var path = prefix + specification.FeatureRA.Guid.ToString("D");
            if (specification is IFsClosedValue { ValueRA: not null }) values.Add(path);
            else if (specification is IFsComplexValue { ValueOA: IFsFeatStruc nested }) Collect(nested, path + "/", values);
        }
    }
}
