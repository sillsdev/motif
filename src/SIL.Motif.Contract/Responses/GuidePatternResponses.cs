namespace SIL.Motif.Contract.Responses;

/// <summary>One concurrent form a pattern call staged.</summary>
/// <param name="Id">The canonical id the form item will have once the Draft is applied.</param>
/// <param name="Name">The display text the item is named with.</param>
public sealed record GuidePatternFormStaged(string Id, string Name);

/// <summary>The outcome of a <c>guide pattern add</c> call.</summary>
/// <param name="Id">The canonical id the pattern item will have once the Draft is applied.</param>
/// <param name="Section">The owning Guide section's canonical id.</param>
/// <param name="Abbreviation">The section's <c>GDR-n</c> number, or empty.</param>
/// <param name="Forms">The concurrent forms.</param>
/// <param name="Stamp">The tagged hash of the section's claim parts the pattern records.</param>
/// <param name="DraftName">The Draft the operation is staged in.</param>
/// <param name="OperationCount">The Draft operations staged.</param>
public sealed record GuidePatternAddResponse(string Id, string Section, string Abbreviation, IReadOnlyList<GuidePatternFormStaged> Forms,
    string Stamp, string DraftName, int OperationCount);

/// <summary>The outcome of a <c>guide pattern retire</c> call.</summary>
/// <param name="Pattern">The pattern item's canonical id.</param>
/// <param name="DraftName">The Draft the operation is staged in.</param>
/// <param name="OperationCount">The Draft operations staged.</param>
public sealed record GuidePatternRetireResponse(string Pattern, string DraftName, int OperationCount);

/// <summary>The outcome of a <c>guide pattern approve</c> call.</summary>
/// <param name="Pattern">The pattern item's canonical id.</param>
/// <param name="DraftName">The Draft the operation is staged in.</param>
/// <param name="OperationCount">The Draft operations staged.</param>
public sealed record GuidePatternApproveResponse(string Pattern, string DraftName, int OperationCount);

/// <summary>One pattern a <c>guide reaffirm</c> restamped.</summary>
/// <param name="Pattern">The pattern item's canonical id.</param>
/// <param name="Section">The canonical id of the section that owns it.</param>
/// <param name="Abbreviation">The section's GDR-n; empty when it has none.</param>
/// <param name="Why"><c>claim</c>, <c>morphemes</c> or <c>claim+morphemes</c>: what changed since the pattern was stamped.</param>
public sealed record GuideReaffirmedPattern(string Pattern, string Section, string Abbreviation, string Why);

/// <summary>The outcome of a <c>guide reaffirm</c> call.</summary>
/// <param name="Reason">The reason recorded.</param>
/// <param name="Patterns">The patterns restamped, at most <see cref="GuideReaffirmResponse.Shown"/>; <paramref name="Total"/> counts them all.</param>
/// <param name="Total">How many patterns were reaffirmed.</param>
/// <param name="DraftName">The Draft they were staged into.</param>
/// <param name="OperationCount">How many operations the Draft gained.</param>
public sealed record GuideReaffirmResponse(string Reason, IReadOnlyList<GuideReaffirmedPattern> Patterns, int Total, string DraftName, int OperationCount)
{
    /// <summary>The most patterns an answer lists; the count is never cut.</summary>
    public const int Shown = 20;
}
