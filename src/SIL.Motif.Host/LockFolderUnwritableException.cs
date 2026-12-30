using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host;

/// <summary>A lock could not be taken because its folder cannot be written.</summary>
/// <remarks>
/// Deliberately not an <see cref="IOException"/>: callers that tolerate a failed file operation must not go on
/// without the lock, and no other folder would do, as two processes would then not see each other's locks.
/// </remarks>
public sealed class LockFolderUnwritableException : Exception
{
    // Unix errno: not permitted, denied, read-only. .NET gives it as an IOException's HResult.
    private const int NotPermitted = 1;
    private const int Denied = 13;
    private const int ReadOnlyFileSystem = 30;

    internal LockFolderUnwritableException(string folder, Exception? cause = null)
        : base($"Motif cannot write to the lock folder '{folder}'. It needs that folder for the locks that keep two " +
            "Motif processes apart, so it did not go on. Next: Tell whoever runs this computer or environment that " +
            "Motif must be able to write to that folder.", cause) =>
        Refusal = new Refusal(HostRefusalCodes.CliLockFolderUnwritable, FailureReason.Refused, Message,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["folder"] = folder });

    /// <summary>The refusal every front end answers with.</summary>
    public Refusal Refusal { get; }

    /// <summary>Whether <paramref name="exception"/> says that writing was not allowed, rather than that it failed.</summary>
    internal static bool Means(Exception exception) =>
        exception is UnauthorizedAccessException || exception is IOException { HResult: ReadOnlyFileSystem };

    /// <summary>Whether a failed <c>open</c> for writing was not allowed, by its errno.</summary>
    internal static bool Means(int errno) => errno is NotPermitted or Denied or ReadOnlyFileSystem;
}
