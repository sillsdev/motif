using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>Writes the whole answer of a read to the file <c>--out</c> names, beside the budget that cuts the page.</summary>
public static class ReadFile
{
    /// <summary>Writes <paramref name="whole"/> to <paramref name="path"/> and receipts it; a refusal when the path is unusable or exists without <paramref name="force"/>.</summary>
    public static (OutReceipt? Receipt, Refusal? Refusal) WriteWhole<T>(string path, bool force, T whole, int rows)
    {
        if (path is "true" or "") return (null, Invalid("--out needs a file path."));
        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full) && !force) return (null, Invalid($"--out '{full}' exists. Pass --force to replace it."));
            var bytes = Encoding.UTF8.GetBytes(ProjectionJson.Serialize(whole) + "\n");
            if (Path.GetDirectoryName(full) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
            File.WriteAllBytes(full, bytes);
            return (new OutReceipt(full, "json", rows, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes))), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, Invalid($"--out '{path}' could not be written: {exception.Message}"));
        }
    }

    private static Refusal Invalid(string message) => new(RefusalCodes.PagingInvalid, FailureReason.InvalidArgument, message);
}
