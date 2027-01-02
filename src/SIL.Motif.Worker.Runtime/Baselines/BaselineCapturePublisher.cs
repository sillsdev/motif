using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Baselines;

/// <summary>What publishing one captured project produced.</summary>
public sealed record BaselineCapturePublication(BaselineToken Token, string FwDataPath, bool ReusedExistingBytes);

/// <summary>Raised when a Baseline folder records a layout version newer than this Motif build reads.</summary>
public sealed class NewerBaselineLayoutException : Exception
{
    /// <summary>Creates the exception naming the folder's layout version and the highest version this build reads.</summary>
    public NewerBaselineLayoutException(int layoutVersion, int supportedVersion)
        : base($"This Baseline folder uses layout version {layoutVersion} and was made by a newer Motif; " +
               $"use that version or later (this build reads layout version {supportedVersion}).")
    {
        LayoutVersion = layoutVersion;
        SupportedVersion = supportedVersion;
    }

    /// <summary>The layout version recorded by the Baseline folder.</summary>
    public int LayoutVersion { get; }

    /// <summary>The highest layout version this Motif build understands.</summary>
    public int SupportedVersion { get; }
}

internal sealed record BaselinePublication(string RootDirectory, string FwDataPath, BaselineToken Token);

/// <summary>
/// Publishes a private copy of a saved project as a Baseline by renaming its folder into place, and records it.
/// </summary>
/// <remarks>
/// <para>
/// The copy is made in a folder lent by <see cref="LendStaging"/>, inside the Baseline root, so the rename stays on
/// one volume and a Baseline appears whole or not at all. A folder a dead process left is removed by a later lend.
/// </para>
/// <para>
/// Its files are flushed before the rename, and a folder found under the same name is read again before reuse, so a
/// Baseline cut short by a power loss is replaced.
/// </para>
/// <para>
/// A Baseline is named and identified by <see cref="BaselineToken.BundleDigest"/>: the SHA-256 over the relative path
/// and SHA-256 of each published file, in ordinal path order. It is computed once, from the copy, before the rename.
/// </para>
/// </remarks>
public sealed class BaselineCapturePublisher
{
    /// <summary>The metadata file recording a Baseline folder's layout version.</summary>
    public const string LayoutFileName = "baseline-layout.json";

    /// <summary>The layout version this Motif build writes and understands.</summary>
    public const int CurrentLayoutVersion = 1;

    private const string WritingSystemStore = "WritingSystemStore";
    private const string SharedSettings = "SharedSettings";
    // A ".tmp-" name is what the sweeps of the Baseline root leave alone.
    private const string StagingName = ".tmp-capture";
    private const string PublicationPhaseDataKey = "baselinePublicationPhase";
    private const int MaximumFwDataLockMarkerBytes = 4096;
    private const string LibLcmLockMarkerType = "FileLockContent:#Palaso.IO.FileLock";

    private readonly MotifDatabase _database;
    private readonly string _managedRoot;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _beforeMove;

    /// <summary>Creates a publisher over one project's paired database and one managed Baseline root.</summary>
    public BaselineCapturePublisher(MotifDatabase database, string managedRoot, TimeProvider? clock = null)
        : this(database, managedRoot, clock, null) { }

    internal BaselineCapturePublisher(MotifDatabase database, string managedRoot, TimeProvider? clock,
        Action<string>? beforeMove)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        if (string.IsNullOrWhiteSpace(managedRoot))
            throw new ArgumentException("A managed Baseline root is required.", nameof(managedRoot));
        _managedRoot = managedRoot;
        _clock = clock ?? TimeProvider.System;
        _beforeMove = beforeMove;
    }

    /// <summary>The folder inside <paramref name="baselineRoot"/> where Baselines are built before their rename.</summary>
    public static string StagingRootIn(string baselineRoot) => Path.Combine(baselineRoot, StagingName);

    /// <summary>Lends the empty private folder to copy a project into before <see cref="Publish"/>.</summary>
    /// <exception cref="InvalidDataException">The Baseline root is a file or a link.</exception>
    public static ScratchFolder LendStaging(string managedRoot)
    {
        var root = MotifDataPaths.Baselines(MachineScope.FullPath(managedRoot));
        if (File.Exists(root)) throw new InvalidDataException("The managed Baseline root is invalid.");
        Directory.CreateDirectory(root);
        if (IsLink(root)) throw new InvalidDataException("A reparse-point Baseline root is refused.");
        return ScratchCopies.LendWithin(StagingRootIn(root), "baseline-capture");
    }

    /// <summary>
    /// Publishes the saved project copied into a lent folder, whose model must be closed, and records it for
    /// <paramref name="project"/>. A Baseline with the same files is reused and the copy is left to its lender.
    /// </summary>
    public BaselineCapturePublication Publish(
        ProjectLocator project,
        string stagedFwDataPath,
        string projectIdentity,
        string semanticSnapshotDigest,
        string capturedUtc,
        DateTimeOffset sourceLastWriteUtc,
        TextWordsProjection textWordsProjection,
        CancellationToken cancellationToken,
        ProjectSummarySnapshot? projectSummary = null,
        string? progressSourceIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(textWordsProjection);
        var staged = Path.GetDirectoryName(MachineScope.FullPath(stagedFwDataPath))!;
        var baselines = new BaselineRepository(_database);
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var root = MotifDataPaths.Baselines(MachineScope.FullPath(_managedRoot));
        var phase = "sealing";
        BaselineRecord recorded;
        string? previousDigest;
        bool created;
        try
        {
            KeepOnlyBaselineFiles(staged, Path.GetFileName(stagedFwDataPath));
            _ = Validate(staged);
            var token = new BaselineToken(projectIdentity, semanticSnapshotDigest,
                BaselineSemanticDigest.ProjectionVersion, capturedUtc, Digest(staged, cancellationToken));
            WriteLayout(staged);
            var destination = Path.Combine(root, token.BundleDigest["sha256:".Length..]);

            // No release can pass this lease, so a folder found or moved here is still there when its row commits.
            using var held = AssessmentRunLock.AcquireForBaselineRoot(_managedRoot, cancellationToken);
            phase = "publication-move";
            created = MoveIntoPlace(staged, destination);
            phase = "existing-publication-validation";
            var fwDataPath = Path.Combine(destination, Path.GetFileName(stagedFwDataPath));
            if (!created)
            {
                fwDataPath = Validate(destination, allowLiveFwDataLockMarker: true);
                var lockMarker = Path.GetFileName(fwDataPath) + ".lock";
                if (Digest(destination, cancellationToken, lockMarker) != token.BundleDigest)
                {
                    using var discarded = LendStaging(_managedRoot);
                    Directory.Move(destination, Path.Combine(discarded.Path, "cut-short"));
                    created = MoveIntoPlace(staged, destination);
                }
            }
            // The row must not outlive the folder's name through a power cut.
            NativeFiles.SyncDirectory(root);
            NativeFiles.SyncDirectory(Path.GetDirectoryName(root)!);
            var publication = new BaselinePublication(destination, fwDataPath, token);

            phase = "recording";
            previousDigest = baselines.GetLatestCaptured(workspaceKey)?.Token.BundleDigest;
            BaselineSupersede.MarkReplacement(_managedRoot, workspaceKey, previousDigest, token.BundleDigest);
            EntryOwners.Record(_managedRoot, MotifDataPaths.BaselinesFolder, token.BundleDigest, _database.FullPath);
            recorded = baselines.Record(workspaceKey, publication, _clock.GetUtcNow(), sourceLastWriteUtc,
                textWordsProjection, projectSummary, progressSourceIdentity);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            exception.Data[PublicationPhaseDataKey] = phase;
            throw;
        }
        BaselineSupersede.ReleaseReplaced(_database, _managedRoot, workspaceKey, previousDigest, recorded.Token.BundleDigest);
        return new BaselineCapturePublication(recorded.Token, recorded.FwDataPath, !created);
    }

    /// <summary>
    /// The project's current Baseline when nothing a capture would record has changed: the saved files have its
    /// digest, this build made it and its folder is intact. Restamps the save time of identical bytes saved again.
    /// Null means capture in full.
    /// </summary>
    public (BaselineCapturePublication Publication, DateTimeOffset SavedUtc)? TryReuse(ProjectLocator project,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        var baselines = new BaselineRepository(_database);
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var root = MotifDataPaths.Baselines(MachineScope.FullPath(_managedRoot));
        try
        {
            using var held = AssessmentRunLock.AcquireForBaselineRoot(_managedRoot, cancellationToken);
            if (IsLink(root)) return null;
            var current = baselines.GetCurrentPublished(workspaceKey);
            if (current is null || current.Token.ProjectionVersion != BaselineSemanticDigest.ProjectionVersion ||
                !baselines.CapturedByThisBuild(workspaceKey)) return null;
            var folder = Path.Combine(root, current.Token.BundleDigest["sha256:".Length..]);
            if (!string.Equals(MachineScope.FullPath(current.RootDirectory), folder, HostPaths.Comparison)) return null;

            var source = project.FullFwDataPath;
            var stamps = ProgressSourceIdentity.Metadata(source);
            var savedUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(source), TimeSpan.Zero);
            if (!SavedProjectHas(source, current.Token.BundleDigest, cancellationToken) ||
                !stamps.SequenceEqual(ProgressSourceIdentity.Metadata(source))) return null;
            var fwDataPath = Validate(folder, allowLiveFwDataLockMarker: true);
            if (!IsIntact(fwDataPath, current.Token.BundleDigest, cancellationToken)) return null;

            if (!baselines.RestampSave(workspaceKey, current.Token.BundleDigest, savedUtc, stamps)) return null;
            return (new BaselineCapturePublication(current.Token, current.FwDataPath, true), savedUtc);
        }
        // What cannot be read is not "unchanged": the full capture rewrites it or names the fault.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
            or SqliteException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Whether the saved project's captured files, hashed afresh, are what the digest names.</summary>
    internal static bool SavedProjectHas(string fwDataPath, string bundleDigest, CancellationToken cancellationToken) =>
        Digest(SavedProjectFileCopier.CapturedFiles(fwDataPath), cancellationToken) == bundleDigest;

    /// <summary>Computes the canonical bundle digest of a saved project's captured files without publishing a Baseline.</summary>
    internal static string DigestCapturedFiles(string fwDataPath, CancellationToken cancellationToken) =>
        Digest(SavedProjectFileCopier.CapturedFiles(fwDataPath), cancellationToken);

    private bool MoveIntoPlace(string staged, string destination)
    {
        if (Directory.Exists(destination)) return false;
        // Only a copy about to be kept is flushed: a reused one is thrown away.
        Flush(staged);
        try
        {
            _beforeMove?.Invoke(destination);
            Directory.Move(staged, destination);
            return true;
        }
        // Another capture of the same files renamed its copy first.
        catch (IOException) when (Directory.Exists(destination)) { return false; }
    }

    // Loading the copy leaves lock, backup and settings files that are not part of the saved project.
    private static void KeepOnlyBaselineFiles(string folder, string fwDataName)
    {
        foreach (var path in Directory.GetFileSystemEntries(folder))
        {
            var name = Path.GetFileName(path);
            if (name != fwDataName && name != WritingSystemStore && name != SharedSettings) Remove(path);
        }
        // Both exist before publication, so opening a Baseline never creates one inside it.
        var writingSystems = Directory.CreateDirectory(Path.Combine(folder, WritingSystemStore));
        foreach (var path in Directory.GetFileSystemEntries(writingSystems.FullName))
            if (!File.Exists(path) || !path.EndsWith(".ldml", StringComparison.OrdinalIgnoreCase)) Remove(path);
        var settings = Directory.CreateDirectory(Path.Combine(folder, SharedSettings));
        foreach (var path in Directory.GetFileSystemEntries(settings.FullName))
            if (!File.Exists(path) || !WritingSystemSettingsFiles.IsAllowedName(Path.GetFileName(path))) Remove(path);
    }

    private static void Remove(string path)
    {
        if (Directory.Exists(path) && !IsLink(path)) Directory.Delete(path, recursive: true);
        else File.Delete(path);
    }

    /// <summary>Whether the folder holding <paramref name="fwDataPath"/> is still what the digest names.</summary>
    internal static bool IsIntact(string fwDataPath, string bundleDigest, CancellationToken cancellationToken) =>
        Digest(Path.GetDirectoryName(fwDataPath)!, cancellationToken, Path.GetFileName(fwDataPath) + ".lock") ==
            bundleDigest;

    // Derived and layout metadata sit beside the captured project files and stay out of the source digest.
    private static string Digest(string folder, CancellationToken cancellationToken, string? ignored = null) =>
        Digest(Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => (Path.GetRelativePath(folder, path).Replace('\\', '/'), path))
            .Where(file => file.Item1 != ignored && file.Item1 != BaselineParsimonyFile.FileName &&
                file.Item1 != LayoutFileName), cancellationToken);

    private static string Digest(IEnumerable<(string Relative, string Path)> files, CancellationToken cancellationToken)
    {
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (relative, path) in files.OrderBy(file => file.Relative, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            all.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            all.AppendData(FileDigestMemo.HashFileBytes(path, FileShare.Read | FileShare.Delete,
                128 * 1024, FileOptions.SequentialScan));
        }
        return "sha256:" + Convert.ToHexString(all.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Flush(string folder)
    {
        foreach (var path in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            stream.Flush(flushToDisk: true);
        }
        foreach (var directory in Directory.GetDirectories(folder)) NativeFiles.SyncDirectory(directory);
        NativeFiles.SyncDirectory(folder);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void WriteLayout(string folder)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, int> { ["layoutVersion"] = CurrentLayoutVersion });
        File.WriteAllText(Path.Combine(folder, LayoutFileName), json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    // Read before the allowlist so a future layout fails cleanly instead of reading as damaged.
    private static int? ReadLayoutVersion(string root)
    {
        var path = Path.Combine(root, LayoutFileName);
        if (!File.Exists(path) && !Directory.Exists(path)) return null;
        if (!File.Exists(path) || IsLink(path))
            throw Invalid("baseline-layout.json must be a regular file", LayoutFileName);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("layoutVersion", out var versionElement) ||
                versionElement.ValueKind != JsonValueKind.Number ||
                !versionElement.TryGetInt32(out var version) ||
                version < 1)
                throw Invalid("baseline-layout.json must record a positive integer layoutVersion", LayoutFileName);
            return version;
        }
        catch (JsonException)
        {
            throw Invalid("baseline-layout.json must be valid JSON", LayoutFileName);
        }
    }

    // Returns the .fwdata of a folder that holds nothing but a Baseline's files.
    private static string Validate(string root, bool allowLiveFwDataLockMarker = false)
    {
        if (IsLink(root))
            throw Invalid("publication root must not be a reparse point", Path.GetFileName(root));
        var layoutVersion = ReadLayoutVersion(root);
        if (layoutVersion is > CurrentLayoutVersion)
            throw new NewerBaselineLayoutException(layoutVersion.Value, CurrentLayoutVersion);
        var entries = Directory.GetFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly);
        var fwData = entries.Where(File.Exists)
            .Where(path => path.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase)).ToArray();
        var writingSystemRoot = Path.Combine(root, WritingSystemStore);
        var sharedSettingsRoot = Path.Combine(root, SharedSettings);
        if (fwData.Length != 1)
        {
            var names = fwData.Length == 0 ? "none" : string.Join(", ", fwData.Select(Path.GetFileName));
            throw Invalid("exactly one top-level .fwdata file is required", names);
        }
        if (IsLink(fwData[0]))
            throw Invalid("the .fwdata file must not be a reparse point", Path.GetFileName(fwData[0]));
        if (!Directory.Exists(writingSystemRoot))
            throw Invalid("WritingSystemStore is required", WritingSystemStore);
        if (IsLink(writingSystemRoot))
            throw Invalid("WritingSystemStore must not be a reparse point", WritingSystemStore);
        if (Directory.GetFiles(writingSystemRoot, "*.ldml", SearchOption.TopDirectoryOnly).Length == 0)
            throw Invalid("WritingSystemStore must contain at least one .ldml file", WritingSystemStore);

        foreach (var path in Directory.GetFileSystemEntries(writingSystemRoot, "*", SearchOption.TopDirectoryOnly))
        {
            if (!File.Exists(path))
                throw Invalid("WritingSystemStore entries must be flat files", Path.GetFileName(path));
            if (IsLink(path))
                throw Invalid("WritingSystemStore files must not be reparse points", Path.GetFileName(path));
            if (!path.EndsWith(".ldml", StringComparison.OrdinalIgnoreCase))
                throw Invalid("WritingSystemStore files must have the .ldml extension", Path.GetFileName(path));
        }

        if (Directory.Exists(sharedSettingsRoot))
        {
            if (IsLink(sharedSettingsRoot))
                throw Invalid("SharedSettings must not be a reparse point", SharedSettings);
            // No extension is trusted here, so every entry must at least be a real, non-reparse file.
            foreach (var path in Directory.GetFileSystemEntries(sharedSettingsRoot, "*", SearchOption.TopDirectoryOnly))
            {
                if (!File.Exists(path))
                    throw Invalid("SharedSettings entries must be flat files", Path.GetFileName(path));
                if (IsLink(path))
                    throw Invalid("SharedSettings files must not be reparse points", Path.GetFileName(path));
            }
        }

        var allowed = new[] { fwData[0], writingSystemRoot, sharedSettingsRoot }.ToList();
        if (layoutVersion is not null) allowed.Add(Path.Combine(root, LayoutFileName));
        var summary = Path.Combine(root, BaselineParsimonyFile.FileName);
        if (File.Exists(summary) && !IsLink(summary)) allowed.Add(summary);
        var lockPath = fwData[0] + ".lock";
        var lockEntry = entries.FirstOrDefault(path => StringComparer.OrdinalIgnoreCase.Equals(path, lockPath));
        if (lockEntry is not null)
        {
            if (!allowLiveFwDataLockMarker || !File.Exists(lockEntry) || IsLink(lockEntry) ||
                !IsLiveLibLcmLockMarker(lockEntry))
                throw Invalid("the associated .fwdata.lock must identify its live LibLCM owner",
                    Path.GetFileName(lockEntry));
            allowed.Add(lockEntry);
        }
        var unexpected = entries.FirstOrDefault(path =>
            !allowed.Any(item => StringComparer.OrdinalIgnoreCase.Equals(path, item)));
        if (unexpected is not null)
            throw Invalid("the publication root allowlist permits only the .fwdata file, WritingSystemStore, " +
                "and SharedSettings", Path.GetFileName(unexpected));
        return fwData[0];
    }
    private static bool IsLiveLibLcmLockMarker(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[MaximumFwDataLockMarkerBytes + 1];
            var length = 0;
            while (length < bytes.Length)
            {
                var read = stream.Read(bytes, length, bytes.Length - length);
                if (read == 0)
                    break;
                length += read;
            }
            if (length == 0 || length > MaximumFwDataLockMarkerBytes)
                return false;

            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            var marker = document.RootElement;
            if (marker.ValueKind != JsonValueKind.Object ||
                !marker.TryGetProperty("__type", out var type) || type.GetString() != LibLcmLockMarkerType ||
                !marker.TryGetProperty("PID", out var pid) || !pid.TryGetInt32(out var processId) || processId <= 0 ||
                !marker.TryGetProperty("ProcessName", out var processName) ||
                processName.ValueKind != JsonValueKind.String ||
                !marker.TryGetProperty("Timestamp", out var timestamp) || !timestamp.TryGetInt64(out var ticks))
                return false;

            using var process = Process.GetProcessById(processId);
            return StringComparer.OrdinalIgnoreCase.Equals(processName.GetString(), process.ProcessName) &&
                ticks >= process.StartTime.Ticks && ticks <= DateTime.Now.AddMinutes(1).Ticks &&
                !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static InvalidDataException Invalid(string rule, string entryName) =>
        new($"The existing Baseline publication violates the rule that {rule}. Entry: {entryName}.");
}
