using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>Writes the answer of a read to the file <c>--out</c> names: the page <c>--cursor</c> and <c>--limit</c> name when either was given, otherwise every row, beside the budget that cuts the stdout page.</summary>
public static class ReadFile
{
    /// <summary>Writes <paramref name="whole"/> to <paramref name="path"/> and receipts it; a refusal when the path is unusable or exists without <paramref name="force"/>.</summary>
    public static (OutReceipt? Receipt, Refusal? Refusal) WriteWhole<T>(string path, bool force, T whole, int rows) =>
        WriteBytes(path, force, "json", rows, () => ProjectionJson.Serialize(whole) + "\n");

    /// <summary>Writes <paramref name="text"/> as it is (UTF-8, no byte-order mark) to <paramref name="path"/> and receipts it as <paramref name="format"/>.</summary>
    public static (OutReceipt? Receipt, Refusal? Refusal) WriteText(string path, bool force, string format, string text, int rows) =>
        WriteBytes(path, force, format, rows, () => text);

    private static (OutReceipt? Receipt, Refusal? Refusal) WriteBytes(string path, bool force, string format, int rows, Func<string> text)
    {
        if (path is "true" or "") return (null, Invalid("--out needs a file path."));
        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full) && !force) return (null, Invalid($"--out '{full}' exists. Pass --force to replace it."));
            var bytes = Encoding.UTF8.GetBytes(text());
            if (Path.GetDirectoryName(full) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
            File.WriteAllBytes(full, bytes);
            return (new OutReceipt(full, format, rows, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes))), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, Invalid($"--out '{path}' could not be written: {exception.Message}"));
        }
    }

    /// <summary>How many of <paramref name="total"/> rows a file holds when it starts at <paramref name="offset"/> and keeps <paramref name="limit"/> rows, or every row from there when no limit was given.</summary>
    public static int RowsWritten(int total, int offset, int? limit) => Math.Max(0, Math.Min(limit ?? int.MaxValue, total - offset));

    private static Refusal Invalid(string message) => new(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, message);
}
