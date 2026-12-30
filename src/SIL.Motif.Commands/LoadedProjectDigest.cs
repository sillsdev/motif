using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using SIL.LCModel;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Worker.Baselines;

namespace SIL.Motif.Commands;

/// <summary>
/// A loaded project's semantic digest, not computed while the model is unchanged since it was read from bytes equal to
/// the current Baseline's <c>.fwdata</c>, and computed once for checks of the same unchanged model. Anything unsure
/// computes.
/// </summary>
internal static class LoadedProjectDigest
{
    private sealed class Loaded(string path, string hash, long? length, BaselineRecord? baseline)
    {
        public string Path { get; } = path;
        public string Hash { get; } = hash;
        public long? Length { get; } = length;
        public BaselineRecord? Baseline { get; } = baseline;
        public string? Digest { get; set; }
    }

    private static readonly ConditionalWeakTable<LcmCache, Loaded> Models = new();

    /// <summary>Runs <paramref name="load"/> and remembers which bytes of <paramref name="path"/> the model came from.</summary>
    public static LcmCache Load(string path, BaselineRecord? baseline, Func<LcmCache> load)
    {
        var before = ProgressSourceIdentity.Metadata(path);
        var projectLength = before.FirstOrDefault(stamp => stamp.Name == "project")?.Length;
        var hash = Hash(path);
        var cache = load();
        try
        {
            // A file written while it was read says nothing about the model.
            if (hash is not null && Stamped(path, before)) Models.AddOrUpdate(cache, new Loaded(path, hash, projectLength, baseline));
        }
        catch
        {
            cache.Dispose();
            throw;
        }
        return cache;
    }

    public static bool Matches(LcmCache live, BaselineToken token)
    {
        // A saved edit changes the file; an unsaved one shows in the cache.
        if (!Models.TryGetValue(live, out var loaded) || !FwDataProjectLoader.HasNoPendingChange(live) || Hash(loaded.Path) != loaded.Hash)
            return BaselineSemanticDigest.Compute(live) == token.SemanticSnapshotDigest;
        if (loaded.Baseline is { } baseline && baseline.Token.BundleDigest == token.BundleDigest &&
            baseline.Token.SemanticSnapshotDigest == token.SemanticSnapshotDigest &&
            SameLength(baseline.FwDataPath, loaded.Length) &&
            Hash(baseline.FwDataPath) == loaded.Hash &&
            IsIntact(baseline))
            return true;
        return (loaded.Digest ??= BaselineSemanticDigest.Compute(live)) == token.SemanticSnapshotDigest;
    }

    private static bool SameLength(string path, long? expected)
    {
        if (expected is not { } length) return true;
        try { return new FileInfo(path).Length == length; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    // The Baseline's file stands for its digest only while it is the file the digest was computed from.
    private static bool IsIntact(BaselineRecord baseline)
    {
        try
        {
            return BaselineCapturePublisher.IsIntact(baseline.FwDataPath, baseline.Token.BundleDigest,
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Stamped(string path, IReadOnlyList<ProgressFileStamp> before)
    {
        var after = ProgressSourceIdentity.Metadata(path);
        return before.SequenceEqual(after);
    }

    private static string? Hash(string path)
    {
        try
        {
            return Convert.ToHexString(FileDigestMemo.HashFileBytes(path, FileShare.ReadWrite | FileShare.Delete,
                128 * 1024, FileOptions.SequentialScan));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
