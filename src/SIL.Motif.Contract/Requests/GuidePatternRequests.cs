namespace SIL.Motif.Contract.Requests;

/// <summary>Stages an ambiguity pattern under a Guide section: one item for the pattern and one child item for each concurrent form.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Section">The Guide section that explains the ambiguity, by <c>GDR-n</c> number or canonical id. An agent's call cites it.</param>
/// <param name="Forms">The concurrent forms, at least two. Each is the canonical ids of its morphological analyses in surface order, joined by <c>+</c>, or <c>(none)</c> for the alternative that is only the shared morphs (at most one).</param>
/// <param name="Pos">Narrows the pattern to one category, by canonical id; null for no narrowing.</param>
/// <param name="InflClass">Narrows the pattern to one inflection class, by canonical id; null for no narrowing.</param>
/// <param name="Slot">Narrows the pattern to one affix slot, by canonical id; null for no narrowing.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GuidePatternAddRequest(string ProjectPath, string Section, IReadOnlyList<string> Forms, string? Pos = null,
    string? InflClass = null, string? Slot = null, string? Draft = null);

/// <summary>Retires an ambiguity pattern: a mark in its block, so it counts for nothing. Nothing is deleted.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Pattern">The canonical id of the pattern item, as <c>query guide --select +patterns</c> shows it.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GuidePatternRetireRequest(string ProjectPath, string Pattern, string? Draft = null);

/// <summary>Approves an ambiguity pattern to the person tier (#1457): a mark in its block with who and when. Only a person approves.</summary>
/// <param name="ProjectPath">The recorded project path.</param>
/// <param name="Pattern">The canonical id of the pattern item, as <c>query guide --select +patterns</c> shows it.</param>
/// <param name="Draft">The name of an existing Draft to stage into; null stages into the pending changes.</param>
public sealed record GuidePatternApproveRequest(string ProjectPath, string Pattern, string? Draft = null);

/// <summary>
/// Reaffirms the ambiguity patterns this Proposal leaves stale (#1459): restamps each to the Proposal's after-state with a required
/// one-line reason. Scoped to the patterns the Draft makes stale, or, with <paramref name="Section"/>, to every stale pattern of that
/// section, which is how staleness from outside Motif is cleared.
/// </summary>
/// <param name="ProjectPath">The .fwdata file.</param>
/// <param name="Reason">One line, at most 200 characters, saying why the patterns still hold.</param>
/// <param name="Section">A Guide section (GDR-n or canonical id) to narrow to, or null for every pattern the Draft makes stale.</param>
/// <param name="Draft">The Draft to stage into, or null for the pending changes.</param>
public sealed record GuideReaffirmRequest(string ProjectPath, string Reason, string? Section = null, string? Draft = null);
