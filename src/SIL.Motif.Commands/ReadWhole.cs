using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>The read-budget step a read of one whole answer shares: it fits, goes to the file <c>out</c> names, or is refused naming the flags that read it.</summary>
internal static class ReadWhole
{
    /// <summary>
    /// <paramref name="read"/> when its answer fits the read budget; with <paramref name="outPath"/> the answer written whole to that file and
    /// <paramref name="header"/> (the answer without its rows, with the receipt) returned; otherwise a refusal with
    /// <paramref name="code"/> that carries the size and <paramref name="hint"/>.
    /// </summary>
    internal static CommandOutcome<T> Within<T>(CommandOutcome<T> read, string? outPath, bool force, string? project, Actor actor, Func<T, int> count, Func<T, OutReceipt, T> header,
        string code, string noun, string hint,
        Func<T, (OutReceipt? Receipt, Refusal? Refusal)>? write = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!read.Succeeded) return read;
        var whole = read.Value!;
        var rows = count(whole);
        if (outPath is not null)
        {
            var written = write is null ? OutFileGuard.WriteJson(outPath, force, whole, rows, project, actor) : write(whole);
            return written.Refusal is not null ? CommandOutcome<T>.Refused(written.Refusal)
                : CommandOutcome<T>.Success(header(whole, written.Receipt!));
        }
        var bytes = ReadBudget.EmittedBytes(whole);
        if (bytes <= ReadBudget.Bytes) return read;
        return CommandOutcome<T>.Refused(new Refusal(code, FailureReason.Refused,
            $"The {noun} has {rows} rows and takes {bytes} bytes, over the {ReadBudget.Bytes}-byte read budget. {hint}",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["bytes"] = bytes.ToString(CultureInfo.InvariantCulture),
                ["budgetBytes"] = ReadBudget.Bytes.ToString(CultureInfo.InvariantCulture),
                ["rows"] = rows.ToString(CultureInfo.InvariantCulture),
            }));
    }
}
