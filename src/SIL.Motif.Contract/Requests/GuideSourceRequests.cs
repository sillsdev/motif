namespace SIL.Motif.Contract.Requests;

/// <summary>Stages a typed source in the project's "Guide Sources" list, which the same Draft creates when the project has none.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Kind">What the source is: <c>grammar</c>, <c>dictionary</c>, <c>corpus</c>, <c>analyser</c>, <c>article</c> or <c>person</c>.</param>
/// <param name="Title">The source's title on one line, at most 200 characters.</param>
/// <param name="Citation">How to cite it: author, year, edition, publisher or the like, on one line. A grammar, dictionary, corpus or article needs this or a URL; a person needs this.</param>
/// <param name="Url">Where to read it.</param>
/// <param name="Repo">The repository of an analyser. Required for an analyser.</param>
/// <param name="Revision">The exact revision, tag or version of an analyser. Required for an analyser.</param>
/// <param name="Author">Who wrote or made it.</param>
/// <param name="Edition">The edition or version of a published work.</param>
/// <param name="License">The licence it is used under.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GuideSourceAddRequest(string ProjectPath, string Kind, string Title, string? Citation = null, string? Url = null,
    string? Repo = null, string? Revision = null, string? Author = null, string? Edition = null, string? License = null, string? Draft = null);

/// <summary>Stages a citation: a link from a Guide section to a typed source, the form the evidence commands look for.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Section">The Guide section, by number or canonical id.</param>
/// <param name="Source">The source, by canonical id from <c>guide source list</c>, or by its title when only one source has it. A source staged in the same pending changes counts.</param>
/// <param name="At">Where in the source: <c>p. 214</c>, a section, a corpus range. Written on the citation line as <c>at: ...</c>.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GuideSourceLinkRequest(string ProjectPath, string Section, string Source, string? At = null, string? Draft = null);

/// <summary>One line of a <c>guide source link --batch</c> file.</summary>
/// <param name="Row">The 1-based line in the file.</param>
/// <param name="Section">The Guide section, by number or canonical id.</param>
/// <param name="Source">The source, by canonical id or unique title.</param>
/// <param name="At">Where in the source, or null.</param>
/// <param name="Problem">Why the line could not be read, or null.</param>
public sealed record GuideSourceLinkRow(int Row, string Section, string Source, string? At = null, string? Problem = null);

/// <summary>Stages many citations in one Draft save, all or none.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Rows">The citations, in file order.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GuideSourceLinkBatchRequest(string ProjectPath, IReadOnlyList<GuideSourceLinkRow> Rows, string? Draft = null);

/// <summary>Lists the typed sources in the current Baseline and the Guide sections that cite each.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Kind">Only sources of this kind.</param>
/// <param name="Section">Only sources this Guide section cites, by number or canonical id.</param>
/// <param name="Source">Only this source, by canonical id or unique title.</param>
/// <param name="Limit">The page size; null uses the default.</param>
/// <param name="Cursor">The cursor a previous page returned; null starts at the beginning.</param>
public sealed record GuideSourceListRequest(string ProjectPath, string? Kind = null, string? Section = null, string? Source = null,
    int? Limit = null, string? Cursor = null);
