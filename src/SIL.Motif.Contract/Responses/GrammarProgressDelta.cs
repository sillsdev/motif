namespace SIL.Motif.Contract.Responses;

/// <summary>Why the change of a <see cref="GrammarProgressChange"/> is missing or cannot be checked.</summary>
public static class ProgressComparability
{
    /// <summary>The first and last rows were measured differently, so there is no change to report.</summary>
    public const string NotComparable = "not-comparable";

    /// <summary>A row does not record what it was measured with; the change is reported unchecked.</summary>
    public const string Unverified = "unverified";
}

/// <summary>How the recorded numbers moved over the Applies since a point.</summary>
/// <param name="Applies">Apply events read.</param>
/// <param name="Undos">Undo events in the same span; the last Apply's figures may describe a grammar since undone.</param>
/// <param name="Numbers">One row per recorded number.</param>
public sealed record GrammarProgressDelta(int Applies, int Undos, IReadOnlyList<GrammarProgressChange> Numbers);

/// <summary>
/// One number over the Apply rows that hold it. <see cref="First"/> is the value after that Apply, so its own effect is
/// not in <see cref="Change"/>. A value that is not there is null, never 0.
/// </summary>
/// <param name="Name">The field of the event the number is read from.</param>
/// <param name="Applies">Apply rows that hold it.</param>
public sealed record GrammarProgressChange(string Name, int Applies)
{
    /// <summary>The value on the first Apply row that holds it.</summary>
    public double? First { get; init; }

    /// <summary>The value on the last Apply row that holds it.</summary>
    public double? Last { get; init; }

    /// <summary>Last less first; null with fewer than two rows or when they do not compare.</summary>
    public double? Change { get; init; }

    /// <summary>One of <see cref="ProgressComparability"/>; null when the rows compare.</summary>
    public string? Comparability { get; init; }

    /// <summary>What differs or is unrecorded, when <see cref="Comparability"/> is set.</summary>
    public string? Reason { get; init; }

    /// <summary>How many Apply rows lack it, under each <see cref="ProgressUnavailable"/> reason.</summary>
    public IReadOnlyDictionary<string, int>? Missing { get; init; }
}
