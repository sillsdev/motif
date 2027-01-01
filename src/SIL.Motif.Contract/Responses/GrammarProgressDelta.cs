namespace SIL.Motif.Contract.Responses;

/// <summary>Why the change of a <see cref="GrammarProgressChange"/> is missing or cannot be checked.</summary>
public static class ProgressComparability
{
    /// <summary>The first and last rows were measured differently, so there is no change to report.</summary>
    public const string NotComparable = "not-comparable";

    /// <summary>A row does not record what it was measured with, so there is no change to report.</summary>
    public const string Unverified = "unverified";
}

/// <summary>How the recorded numbers moved over the Applies since a point.</summary>
/// <param name="Applies">Applies in the span that still stand; an undone one is left out.</param>
/// <param name="Undos">Undo events in the same span.</param>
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

    /// <summary>The value on the newest Apply row; null when that row does not record it.</summary>
    public double? Last { get; init; }

    /// <summary>Last less first; null with fewer than two rows, with no last value, or unless the rows compare.</summary>
    public double? Change { get; init; }

    /// <summary>One of <see cref="ProgressComparability"/>; null when the rows compare.</summary>
    public string? Comparability { get; init; }

    /// <summary>Why there is no change: what differs or is unrecorded, or that the newest Apply lacks the number.</summary>
    public string? Reason { get; init; }

    /// <summary>How many Apply rows lack it, under each <see cref="ProgressUnavailable"/> reason.</summary>
    public IReadOnlyDictionary<string, int>? Missing { get; init; }

    /// <summary>Stopped words on the first Apply row, when greater than 0.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? FirstStoppedAtLimit { get; init; }

    /// <summary>Stopped words on the newest Apply row, when greater than 0.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? LastStoppedAtLimit { get; init; }

    /// <summary>True when an Apply row compared here predates recording stopped words inside the share's total.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyShareExcludesStopped { get; init; }
}
