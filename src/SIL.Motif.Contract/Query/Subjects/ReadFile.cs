
namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>Counts the rows of a read written to the file <c>--out</c> names: the page <c>--cursor</c> and <c>--limit</c> name when either was given, otherwise every row, beside the budget that cuts the stdout page.</summary>
public static class ReadFile
{
    /// <summary>How many of <paramref name="total"/> rows a file holds when it starts at <paramref name="offset"/> and keeps <paramref name="limit"/> rows, or every row from there when no limit was given.</summary>
    public static int RowsWritten(int total, int offset, int? limit) => Math.Max(0, Math.Min(limit ?? int.MaxValue, total - offset));
}
