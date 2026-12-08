using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>Writes the file a subject read's <c>--out</c> names and describes it in the answer.</summary>
internal static class SubjectFiles
{
    /// <summary>Writes <paramref name="bytes"/> beside the target and moves them into place, so a failed write never leaves half a file; false with the reason when it cannot.</summary>
    public static bool TryWrite(string path, byte[] bytes, out string error) => TryWriteTemp(path, temp => File.WriteAllBytes(temp, bytes), out error);

    /// <summary>
    /// Streams what <paramref name="write"/> writes to a file beside the target and moves it into place, so a failed write never leaves half a file
    /// and no copy of the whole file is ever in memory; false with the reason when it cannot. The digest is of the bytes as written.
    /// </summary>
    public static bool TryWriteStream(string path, Action<TextWriter> write, out string sha256, out string error)
    {
        var digest = "";
        var written = TryWriteTemp(path, temp =>
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false), 1 << 16))
                write(writer);
            using var read = File.OpenRead(temp);
            digest = "sha256:" + Convert.ToHexString(SHA256.HashData(read)).ToLowerInvariant();
        }, out error);
        sha256 = written ? digest : "";
        return written;
    }

    private static bool TryWriteTemp(string path, Action<string> fill, out string error)
    {
        error = "";
        var full = Path.GetFullPath(path);
        var temp = full + ".tmp-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            fill(temp);
            File.Move(temp, full, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = $"{path} cannot be written: {exception.Message}";
            return false;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /// <summary>The <c>out</c> block of a streamed file: its digest is already known.</summary>
    public static JsonObject Receipt(string path, string format, int rows, string sha256) => new()
    {
        ["path"] = path, ["format"] = format, ["rows"] = rows, ["sha256"] = sha256,
    };

    /// <summary>The <c>out</c> block of an answer: the file, its format, the rows in it and the digest of its bytes.</summary>
    public static JsonObject Receipt(string path, string format, int rows, byte[] bytes) => new()
    {
        ["path"] = path, ["format"] = format, ["rows"] = rows,
        ["sha256"] = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
    };
}
