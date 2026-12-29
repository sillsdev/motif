using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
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

    /// <summary>The project's Genre "Motif", made when the project has none.</summary>
    internal static ICmPossibility Ensure(LcmCache cache, string kind)
    {
        var genres = cache.LangProject.GenreListOA ??
            throw new InvalidOperationException(
                $"'{kind}': the project has no Genres list (LangProject.GenreList) to hold the Genre \"{Name}\"; " +
                "nothing was applied.");
        if (cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(Id, out var found))
            return found as ICmPossibility ??
                throw new InvalidOperationException($"'{kind}': the id of the Genre \"{Name}\" names a {found.ClassName}.");
        foreach (var other in genres.ReallyReallyAllPossibilities)
            if (other.Name.AvailableWritingSystemIds.Any(ws => string.Equals(other.Name.get_String(ws).Text?.Trim(), Name,
                    StringComparison.OrdinalIgnoreCase)))
                throw new MotifGenreNameTakenException(other.Guid);
        var genre = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(MotifGenre.Id, genres);
        genre.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(Name, cache.DefaultAnalWs));
        return genre;
    }
}

/// <summary>A Genre that Motif did not make already has the name of the Genre "Motif".</summary>
internal sealed class MotifGenreNameTakenException(Guid genre)
    : ProposalRefusalException(RefusalCodes.TextMotifGenreNameTaken, FailureReason.Refused,
        $"The project already has a Genre named \"{MotifGenre.Name}\" ({CanonicalId.FromGuid(genre).Value}) that Motif did " +
        "not make, so nothing was applied. Rename that Genre in FieldWorks (Lists, Genres), then try again.",
        new Dictionary<string, string> { ["genre"] = CanonicalId.FromGuid(genre).Value });
