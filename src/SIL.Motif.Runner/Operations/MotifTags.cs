using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Operations;

/// <summary>What a Motif tag says about the word it covers.</summary>
public enum MotifTagKind
{
    RightReading,
    WrongReading,
    Misspelled,
    ForeignWord,
    Abbreviation,
    Numeral,
    NonWord,
    Withdrawn,
}

/// <summary>
/// The "Motif" group in the project's Text Markup Tags list and its eight tags. Each has a fixed id, so two installations
/// that make them make one set, and a person may rename or translate them.
/// </summary>
public static class MotifTags
{
    /// <summary>The group's id in every project.</summary>
    public static readonly Guid GroupId = new("2f4c8d15-9b6a-4e0f-8a37-5c1d9e2b4a60");

    private static readonly (MotifTagKind Kind, string Slug, string Name, string Abbreviation, Guid Id)[] All =
    [
        (MotifTagKind.RightReading, "right-reading", "right reading", "right", new("a1d6f0c4-3b72-4d9e-9f15-7c8a2e60b193")),
        (MotifTagKind.WrongReading, "wrong-reading", "wrong reading", "wrong", new("7e3b9a52-0c4d-4f81-a6d9-1b5c8f27e4a0")),
        (MotifTagKind.Misspelled, "misspelled", "misspelled", "misspelled", new("c5a82e19-6f07-4b3c-8d41-9e0b7a5f2c36")),
        (MotifTagKind.ForeignWord, "foreign-word", "foreign word", "foreign", new("0b94d7e3-5a18-4c6f-b2a7-f4e19c830d5b")),
        (MotifTagKind.Abbreviation, "abbreviation", "abbreviation", "abbrev", new("d2f1c6a8-8e59-4a02-97b4-3a6d0e5c1f78")),
        (MotifTagKind.Numeral, "numeral", "numeral", "numeral", new("49c7b05e-1d86-4e2a-bc90-6f8a3d247e15")),
        (MotifTagKind.NonWord, "non-word", "non-word", "non-word", new("f8053ad6-72cb-49f4-8e1d-b0c9475a62e3")),
        (MotifTagKind.Withdrawn, "withdrawn", "withdrawn", "withdrawn", new("63ea1b74-c29f-4085-a53e-2d7f91c0b846")),
    ];

    /// <summary>The tag's id in every project.</summary>
    public static Guid IdOf(MotifTagKind kind) => All.Single(tag => tag.Kind == kind).Id;

    /// <summary>The tag's name as Motif makes it and as its payloads and notes write it.</summary>
    public static string NameOf(MotifTagKind kind) => All.Single(tag => tag.Kind == kind).Name;

    /// <summary>The payload value for <paramref name="kind"/>.</summary>
    public static string SlugOf(MotifTagKind kind) => All.Single(tag => tag.Kind == kind).Slug;

    /// <summary>The kind a payload value names, or null.</summary>
    public static MotifTagKind? OfSlug(string slug) =>
        All.Where(tag => tag.Slug == slug).Select(tag => (MotifTagKind?)tag.Kind).SingleOrDefault();

    /// <summary>The kind a Note decision name represents, or null.</summary>
    public static MotifTagKind? OfName(string? name) =>
        name is null ? null : All.Where(tag => tag.Name == name).Select(tag => (MotifTagKind?)tag.Kind).SingleOrDefault();

    /// <summary>The project's tag for <paramref name="kind"/>, made with its group when the project has neither.</summary>
    internal static ICmPossibility Ensure(LcmCache cache, MotifTagKind kind)
    {
        var list = FieldWorksLists.EnsureTags(cache);
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var ws = cache.DefaultAnalWs;
        ICmPossibility Named(ICmPossibility possibility, string name, string abbreviation)
        {
            possibility.Name.set_String(ws, TsStringUtils.MakeString(name, ws));
            possibility.Abbreviation.set_String(ws, TsStringUtils.MakeString(abbreviation, ws));
            return possibility;
        }
        var tag = All.Single(item => item.Kind == kind);
        if (repository.TryGetObject(tag.Id, out var found))
            return found as ICmPossibility ??
                throw TextTagRefusalException.Conflict(CanonicalId.FromGuid(tag.Id),
                    $"The id of the tag \"{tag.Name}\" names a {found.ClassName}.");
        var group = repository.TryGetObject(GroupId, out var held)
            ? held as ICmPossibility ??
                throw TextTagRefusalException.Conflict(CanonicalId.FromGuid(GroupId),
                    $"The id of the Motif tag group names a {held.ClassName}.")
            : Named(cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(MotifTags.GroupId, list),
                MotifGenre.Name, MotifGenre.Name);
        // FieldWorks makes a tag's row from its group, so the whole set is made with the group.
        foreach (var item in All)
            if (!repository.TryGetObject(item.Id, out _))
                Named(cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create(item.Id, group),
                    item.Name, item.Abbreviation);
        return (ICmPossibility)repository.GetObject(tag.Id);
    }
}
