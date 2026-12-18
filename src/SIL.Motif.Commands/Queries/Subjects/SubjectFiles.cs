using System.Security.Cryptography;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Requests;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>Writes the file a subject read's <c>--out</c> names and describes it in the answer.</summary>
internal static class SubjectFiles
{
    /// <summary>Writes <paramref name="bytes"/> through the one write path, so a failed write never leaves half a file; false with the reason when it cannot.</summary>
    public static bool TryWrite(string path, bool force, string? project, Actor actor, byte[] bytes, out string error) =>
        TryWriteTemp(path, force, project, actor, temp => File.WriteAllBytes(temp, bytes), out error);

    /// <summary>The refusal that stops this caller writing <paramref name="path"/> (outside an agent's roots, a directory, or a file Motif did not write), or null.</summary>
    public static SIL.Motif.Contract.Commands.Refusal? Guard(string path, bool force, string? project, Actor actor) =>
        OutFileGuard.Prepare(path, force, project, actor).Refusal;

    /// <summary>
    /// Streams what <paramref name="write"/> writes to a file beside the target and moves it into place through the one write path, so a failed write
    /// never leaves half a file and no copy of the whole file is ever in memory; false with the reason when it cannot. The digest is of the bytes as written.
    /// </summary>
    public static bool TryWriteStream(string path, bool force, string? project, Actor actor, Action<TextWriter> write, out string sha256, out string error) =>
        TryWriteStream(path, force, project, actor, stream =>
        {
            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), 1 << 16, leaveOpen: true);
            write(writer);
        }, out sha256, out error);

    /// <summary>Streams raw UTF-8 bytes directly to the target file via <see cref="OutFileGuard"/> and returns the SHA-256 digest.</summary>
    public static bool TryWriteStream(string path, bool force, string? project, Actor actor, Action<Stream> write, out string sha256, out string error)
    {
        var digest = "";
        var written = TryWriteTemp(path, force, project, actor, temp =>
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                write(file);
            using var read = File.OpenRead(temp);
            digest = "sha256:" + Convert.ToHexString(SHA256.HashData(read)).ToLowerInvariant();
        }, out error);
        sha256 = written ? digest : "";
        return written;
    }

    private static bool TryWriteTemp(string path, bool force, string? project, Actor actor, Action<string> fill, out string error)
    {
        ArgumentNullException.ThrowIfNull(actor);
        error = "";
        var (full, temp, refusal) = OutFileGuard.Begin(path, force, project, actor);
        if (refusal is not null) { error = refusal.Message; return false; }
        try
        {
            fill(temp);
            if (OutFileGuard.Commit(full, temp, force, project, actor) is { } refused) { error = refused.Message; return false; }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            OutFileGuard.Abandon(temp);
            error = $"{path} cannot be written: {exception.Message}";
            return false;
        }
        catch
        {
            OutFileGuard.Abandon(temp);
            throw;
        }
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
