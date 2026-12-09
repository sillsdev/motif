using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.RegularExpressions;
using SIL.Motif.Host.Assess;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Reads a configured parser's file name and its own version, without exposing its local path.</summary>
public static partial class ParserExecutableIdentity
{
    private static readonly ConcurrentDictionary<(string Path, long Stamp, long Length), string> Versions = new();

    public static string Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            var version = file.Exists ? ReadVersion(path) : "unavailable";
            return Path.GetFileName(path) + " " + version;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Path.GetFileName(path) + " unavailable";
        }
    }

    /// <summary>The version the executable at <paramref name="path"/> reports for <c>--version</c>, or "unavailable".</summary>
    /// <remarks>Cached by path, modified time and length, so a rebuilt executable at the same path is read again.</remarks>
    /// <exception cref="AssessorUnavailableException">The probe was killed or exhausted memory.</exception>
    public static string ReadVersion(string path) => ReadReportedVersion(path, fresh: false, ProbeCap).Version;

    /// <summary>
    /// How long the <c>--version</c> probe may run before the version reads as "unavailable". It is generous because the
    /// answer is cached per binary, so a slow first start (cold disk, antivirus scan, a loaded machine) is paid once.
    /// </summary>
    internal static readonly TimeSpan ProbeCap = TimeSpan.FromSeconds(30);

    /// <summary>Reads and caches the version with a caller-chosen probe cap, for a caller whose parser may start slowly.</summary>
    internal static string ReadVersion(string path, TimeSpan probeCap) => ReadReportedVersion(path, fresh: false, probeCap).Version;

    /// <summary>Reads the executable's reported version without using the cached observation.</summary>
    /// <exception cref="AssessorUnavailableException">The probe was killed or exhausted memory.</exception>
    public static string ReadFreshVersion(string path) => ReadReportedVersion(path, fresh: true, ProbeCap).Version;

    /// <summary>Like <see cref="ReadFreshVersion"/>, and also says why the version is "unavailable" (for example a probe timeout).</summary>
    /// <exception cref="AssessorUnavailableException">The probe was killed or exhausted memory.</exception>
    internal static ParserVersionCheck CheckFreshVersion(string path, TimeSpan? probeCap = null) =>
        ReadReportedVersion(path, fresh: true, probeCap ?? ProbeCap);

    /// <summary>The version already read for the executable at <paramref name="path"/>, or null; it runs nothing.</summary>
    public static string? CachedVersion(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && Versions.TryGetValue((file.FullName, file.LastWriteTimeUtc.Ticks, file.Length), out var known)
                ? known : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static async Task<ParserVersionCheck> ReadVersionAsync(string path,
        PanGlossContainmentJob containment, CancellationToken cancellationToken, bool fresh = false, TimeSpan? probeCap = null)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return new("unavailable");
            var key = (file.FullName, file.LastWriteTimeUtc.Ticks, file.Length);
            if (!fresh && Versions.TryGetValue(key, out var known)) return new(known);
            var outcome = await PanGlossProbe.RunAsync(file.FullName, "--version", containment,
                probeCap ?? ProbeCap, cancellationToken).ConfigureAwait(false);
            if (PanGlossProbe.FatalFailure(outcome) is { } failure) return new("unavailable", failure);
            if (outcome is PanGlossOutcome.TimedOut timedOut)
                return new("unavailable", null, ProbeTimeoutReason(file.Name, timedOut.Cap));
            if (outcome is not PanGlossOutcome.Completed completed) return new("unavailable");
            var match = VersionText().Match(completed.Output + " " + completed.StandardError);
            if (!match.Success) return new("unavailable");
            if (!fresh) Versions[key] = match.Value;
            return new(match.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new("unavailable");
        }
    }

    /// <summary>Why a timed-out probe leaves the version unknown; it is never cached as a version. The caller adds its own consequence.</summary>
    internal static string ProbeTimeoutReason(string fileName, TimeSpan cap) =>
        $"the --version probe of {fileName} did not finish within {cap.TotalSeconds:0.###} s, so its version is unknown";

    /// <summary>What a caller appends to a probe reason so the person knows the effect and the fix.</summary>
    internal static string ReuseOff(string reason, string what) =>
        $"{reason}; {what} reuse is off for this run (start the parser once by hand to warm the machine, then retry)";

    private static ParserVersionCheck ReadReportedVersion(string path, bool fresh, TimeSpan probeCap)
    {
        try
        {
            if (!File.Exists(path)) return new("unavailable");
            if (!fresh && CachedVersion(path) is { } cached) return new(cached);
            using var containment = PanGlossContainment.CreateJob();
            var check = ReadVersionAsync(path, containment, CancellationToken.None, fresh, probeCap).GetAwaiter().GetResult();
            return check.Failure switch
            {
                PanGlossOutcome.Refused refused => throw new AssessorUnavailableException(PanGlossAssessor.AssessorName,
                    refused.Message) { ParserRefusal = refused },
                PanGlossOutcome.MemoryLimit memory => throw new AssessorUnavailableException(PanGlossAssessor.AssessorName,
                    memory.Message) { MemoryKill = memory.Kill },
                _ => check,
            };
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException or
            UnauthorizedAccessException or ArgumentException or PanGlossMemoryLimitSettingException)
        {
            return new("unavailable");
        }
    }

    [GeneratedRegex(@"\b\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?\b", RegexOptions.CultureInvariant)]
    private static partial Regex VersionText();
}

internal sealed record ParserVersionCheck(string Version, PanGlossOutcome? Failure = null, string? Reason = null);
