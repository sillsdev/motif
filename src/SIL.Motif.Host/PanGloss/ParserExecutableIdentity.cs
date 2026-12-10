using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.RegularExpressions;
using SIL.Motif.Host.Assess;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Reads a configured parser's file name and its own version, without exposing its local path.</summary>
public static partial class ParserExecutableIdentity
{
    private static readonly ConcurrentDictionary<(string Path, long Stamp, long Length), string> Versions = new();
    private static readonly ConcurrentDictionary<(string Path, long Stamp, long Length), (long At, string Reason)> Timeouts = new();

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
    /// <remarks>
    /// Read once per binary identity (path, modified time and length), so a rebuilt executable at the same path is read
    /// again. A timeout is remembered for <see cref="TimeoutWindow"/> and never stored as a version. Callers that must say
    /// why the version is unavailable use <see cref="CheckVersion"/>.
    /// </remarks>
    /// <exception cref="AssessorUnavailableException">The probe was killed or exhausted memory.</exception>
    public static string ReadVersion(string path) => CheckVersion(path).Version;

    /// <summary>How long the <c>--version</c> probe may run before the version reads as "unavailable".</summary>
    /// <remarks>Generous because the answer is cached per binary, so a slow first start (cold disk, antivirus scan, a loaded machine) is paid once.</remarks>
    internal static readonly TimeSpan ProbeCap = TimeSpan.FromSeconds(30);

    /// <summary>How long a probe timeout is remembered for one binary identity, so repeated callers do not each wait out the full cap.</summary>
    internal static readonly TimeSpan TimeoutWindow = TimeSpan.FromSeconds(60);

    /// <summary>The short probe a caller inside <see cref="TimeoutWindow"/> makes, so a parser that has warmed up is seen promptly.</summary>
    internal static readonly TimeSpan RetryCap = TimeSpan.FromSeconds(3);

    /// <summary>Reads and caches the version with a caller-chosen probe cap, for a caller whose parser may start slowly.</summary>
    internal static string ReadVersion(string path, TimeSpan probeCap) => CheckVersion(path, probeCap).Version;

    /// <summary>The version read, which also says why the version is "unavailable" (for example a probe timeout).</summary>
    /// <param name="path">The parser executable.</param>
    /// <param name="probeCap">The probe cap, or null for <see cref="ProbeCap"/>.</param>
    /// <param name="clock">The clock the timeout memo uses; tests substitute one.</param>
    /// <param name="fresh">Reads the version without using or storing the remembered version, as a check of the binary's current identity needs; a remembered timeout still shortens the probe.</param>
    /// <exception cref="AssessorUnavailableException">The probe was killed or exhausted memory.</exception>
    internal static ParserVersionCheck CheckVersion(string path, TimeSpan? probeCap = null, TimeProvider? clock = null, bool fresh = false)
    {
        try
        {
            if (!File.Exists(path)) return new("unavailable");
            if (!fresh && CachedVersion(path) is { } cached) return new(cached);
            using var containment = PanGlossContainment.CreateJob();
            var check = ReadVersionAsync(path, containment, CancellationToken.None, fresh, probeCap, clock)
                .GetAwaiter().GetResult();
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
        PanGlossContainmentJob containment, CancellationToken cancellationToken, bool fresh = false, TimeSpan? probeCap = null, TimeProvider? clock = null)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return new("unavailable");
            var key = (file.FullName, file.LastWriteTimeUtc.Ticks, file.Length);
            if (!fresh && Versions.TryGetValue(key, out var known)) return new(known);
            clock ??= TimeProvider.System;
            if (Timeouts.TryGetValue(key, out var timedOutBefore))
            {
                if (clock.GetElapsedTime(timedOutBefore.At) < TimeoutWindow)
                    probeCap = probeCap is { } asked && asked < RetryCap ? asked : RetryCap;
                else Timeouts.TryRemove(key, out _);
            }
            var outcome = await PanGlossProbe.RunAsync(file.FullName, "--version", containment,
                probeCap ?? ProbeCap, cancellationToken).ConfigureAwait(false);
            if (PanGlossProbe.FatalFailure(outcome) is { } failure) return new("unavailable", failure);
            if (outcome is PanGlossOutcome.TimedOut timedOut)
            {
                var reason = ProbeTimeoutReason(file.Name, timedOut.Cap);
                Timeouts[key] = (clock.GetTimestamp(), reason);
                return new("unavailable", null, reason);
            }
            if (outcome is not PanGlossOutcome.Completed completed) return new("unavailable");
            var match = VersionText().Match(completed.Output + " " + completed.StandardError);
            if (!match.Success) return new("unavailable");
            if (!fresh) Versions[key] = match.Value;
            Timeouts.TryRemove(key, out _);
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

    [GeneratedRegex(@"\b\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?\b", RegexOptions.CultureInvariant)]
    private static partial Regex VersionText();
}

internal sealed record ParserVersionCheck(string Version, PanGlossOutcome? Failure = null, string? Reason = null);
