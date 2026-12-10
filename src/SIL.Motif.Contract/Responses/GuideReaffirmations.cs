using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>One ambiguity pattern a Proposal reaffirms, with who said so and why.</summary>
/// <param name="Pattern">The pattern item's canonical id.</param>
/// <param name="By">The caller identity that staged the reaffirmation.</param>
/// <param name="Reason">The one-line reason given.</param>
public sealed record GuideReaffirmation(string Pattern, string By, string Reason);

/// <summary>
/// The reaffirmations a Proposal makes (#1459): a stale ambiguity pattern restamped with a reason, so staleness is never accepted silently.
/// The Trial report counts them and shows each reason, within the 8 KB read budget.
/// </summary>
/// <param name="Total">How many patterns the Proposal reaffirms; never cut.</param>
/// <param name="Items">The first reaffirmations, at most <see cref="Shown"/>.</param>
/// <param name="Next">The command that shows the Proposal's operations when more exist than are listed here; null otherwise.</param>
public sealed record GuideReaffirmations(int Total, IReadOnlyList<GuideReaffirmation> Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Next = null)
{
    /// <summary>The most reaffirmations an embedded answer lists.</summary>
    public const int Shown = 10;

    /// <summary>A text view: the count, then each pattern with its reason.</summary>
    public string ToText() =>
        $"Reaffirmed ambiguity patterns ({Total}): " + string.Join("; ", Items.Select(item => $"{item.Pattern} by {item.By}: {item.Reason}")) +
        (Next is null ? "" : $"; more: {Next}");
}
