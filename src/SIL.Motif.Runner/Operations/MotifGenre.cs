using System.Globalization;
using System.Text;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// The Genre "Motif", which marks the Texts Motif writes itself. The fixed id decides, never the name, which a person may
/// translate or change, so two installations that make the Genre make one.
/// </summary>
public static class MotifGenre
{
    /// <summary>The Genre's id in every project.</summary>
    public static readonly Guid Id = new("6b9a3f0e-52c1-4d7a-9a84-3c1e0b7d2f55");

    /// <summary>The name Motif gives the Genre it makes.</summary>
    public const string Name = "Motif";

    /// <summary>Whether <paramref name="text"/> is in the Genre.</summary>
    public static bool Holds(IText text) => text.GenresRC.Any(genre => genre.Guid == Id);

    private const string DecisionsPrefix = "Motif · Decisions · ";

    /// <summary>The name of the Source's Decisions Text with that number.</summary>
    public static string DecisionsTitle(string source, int number) => number == 1
        ? DecisionsPrefix + source
        : string.Create(CultureInfo.InvariantCulture, $"{DecisionsPrefix}{source} {number}");

    /// <summary>
    /// Whether Motif wrote <paramref name="text"/> and it is no longer in the Genre: its id is the one Motif derives from
    /// the Source and number its title names, so a retitled Text is not recognised.
    /// </summary>
    public static bool Lost(IText text) => !Holds(text) && text.Name.AvailableWritingSystemIds
        .Select(ws => text.Name.get_String(ws).Text ?? string.Empty)
        .Where(name => name.Normalize(NormalizationForm.FormC).StartsWith(DecisionsPrefix, StringComparison.Ordinal))
        .SelectMany(name => Identities(name.Normalize(NormalizationForm.FormC)[DecisionsPrefix.Length..]))
        .Any(id => id.ToGuid() == text.Guid);

    private static IEnumerable<CanonicalId> Identities(string named)
    {
        var candidates = new List<(string Source, int Number)> { (named, 1) };
        var space = named.LastIndexOf(' ');
        if (space > 0 && int.TryParse(named[(space + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            candidates.Add((named[..space], number));
        // LibLCM stores a title decomposed, whatever form the Source was in when the id was derived from it.
        return candidates.SelectMany(candidate => new[] { NormalizationForm.FormC, NormalizationForm.FormD }
            .Select(form => MotifTextComposer.TextIdentity(candidate.Source.Normalize(form), candidate.Number)));
    }

    /// <summary>The project's Genre "Motif", made, with the Genres list, when the project has none.</summary>
    internal static ICmPossibility Ensure(LcmCache cache, string kind) =>
        EnsureById(cache, kind, Id, Name);

    internal static ICmPossibility EnsureById(LcmCache cache, string kind, Guid id, string name)
    {
        var genres = FieldWorksLists.EnsureGenres(cache);
        if (cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(id, out var found))
            return found as ICmPossibility ??
                throw new InvalidOperationException($"'{kind}': the id of the Genre \"{name}\" names a {found.ClassName}.");
        foreach (var other in genres.ReallyReallyAllPossibilities)
            if (other.Name.AvailableWritingSystemIds.Any(ws => string.Equals(other.Name.get_String(ws).Text?.Trim(), name,
                    StringComparison.OrdinalIgnoreCase)))
                throw new MotifGenreNameTakenException(other.Guid, name);
        var genre = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(id, genres);
        genre.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name, cache.DefaultAnalWs));
        return genre;
    }
}

/// <summary>
/// The Genre "Motif Corpus", which durably marks corpus Texts created by Motif or an agent so clean,
/// unjudged ones may be deleted autonomously while remaining counted as corpus evidence.
/// </summary>
public static class MotifCorpusGenre
{
    /// <summary>The Genre's id in every project.</summary>
    public static readonly Guid Id = new("4f7b2c8e-19d6-4e3a-b5c2-8a0f6d3e91b4");

    /// <summary>The name Motif gives the Genre it makes.</summary>
    public const string Name = "Motif Corpus";

    /// <summary>Whether <paramref name="text"/> carries the Motif-owned corpus Genre marker.</summary>
    public static bool Holds(IText text) => text.GenresRC.Any(genre => genre.Guid == Id);

    /// <summary>
    /// The project's Genre "Motif Corpus", made with the Genres list when the project lacks it.
    /// </summary>
    internal static ICmPossibility Ensure(LcmCache cache, string kind) =>
        MotifGenre.EnsureById(cache, kind, Id, Name);
}

/// <summary>A Genre that Motif did not make already has the name of a Motif Genre.</summary>
internal sealed class MotifGenreNameTakenException(Guid genre, string name = MotifGenre.Name)
    : ProposalRefusalException(RefusalCodes.TextMotifGenreNameTaken, FailureReason.Refused,
        $"The project already has a Genre named \"{name}\" ({CanonicalId.FromGuid(genre).Value}) that Motif did " +
        "not make, so nothing was applied. Rename that Genre in FieldWorks (Lists, Genres), then try again.",
        new Dictionary<string, string> { ["genre"] = CanonicalId.FromGuid(genre).Value });
