using System.Globalization;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host.PanGloss;

/// <summary>A <c>MOTIF_PARSER_MEMORY_LIMIT</c> value that is neither a byte count, a binary-suffixed count nor none.</summary>
public sealed class PanGlossMemoryLimitSettingException(string message) : Exception(message);

/// <summary>
/// The memory ceiling for one parser run: the point at which Motif stops PanGloss so the rest of the machine,
/// which other programs and agents share, keeps its memory (ADR 0019).
/// </summary>
/// <remarks>
/// The setting is the environment variable named by <see cref="Variable"/>. Unset, the ceiling is
/// <see cref="DefaultFraction"/> of the memory the runtime reports as available to this process, which is
/// physical memory unless a container or cgroup limits the process, in which case it is that limit.
/// The value is a byte count, a count with a binary suffix (<c>KiB</c>, <c>MiB</c>, <c>GiB</c>, <c>TiB</c>), or
/// <c>none</c>, which removes the ceiling entirely.
/// </remarks>
public static class PanGlossMemoryLimit
{

    /// <summary>The share of physical memory used as the ceiling for a batch job when the variable is unset.</summary>
    public const double DefaultFraction = 0.70;

    /// <summary>
    /// The share of physical memory used as the ceiling for a small-lane job when the variable is unset, so batch,
    /// small, and diagnostic runs together stay within 90% of available memory.
    /// </summary>
    public const double SmallFraction = 0.10;

    /// <summary>
    /// The share of physical memory used as the ceiling for a single-word diagnostic job when the variable is unset,
    /// leaving batch, small, and diagnostic runs together within 90% of available memory.
    /// </summary>
    public const double DiagnosticFraction = 0.10;

    /// <summary>
    /// How many whole-corpus runs the machine lets hold the parser at once: 1, or 2 when the operator says so. Throws
    /// when the value is anything else.
    /// </summary>
    internal static int ParallelBatches() => MotifSettings.Text(MotifSettings.ParserBatches)?.Trim() switch
    {
        null or "" or "1" => 1,
        "2" => 2,
        var other => throw new PanGlossMemoryLimitSettingException(
            $"{MotifSettings.ParserBatches} is '{other}'. Use 1, one whole-corpus parser run at a time, or 2."),
    };

    private const ulong BytesPerGibibyte = 1024UL * 1024 * 1024;

    private static readonly (string Suffix, ulong Scale)[] Suffixes =
    [
        ("KiB", 1UL << 10), ("MiB", 1UL << 20), ("GiB", 1UL << 30), ("TiB", 1UL << 40),
    ];

    /// <summary>The ceiling the environment asks for; null means none. Throws when the value is invalid.</summary>
    public static ulong? FromEnvironment() => FromEnvironment(PanGlossJobClass.Batch);

    /// <summary>The ceiling the environment asks for on <paramref name="jobClass"/>; null means none. Throws when the value is invalid.</summary>
    public static ulong? FromEnvironment(PanGlossJobClass jobClass)
    {
        // Read for all lanes, so a wrong value stops any parser run. Two batches split one share.
        var batches = ParallelBatches();
        var fraction = jobClass switch
        {
            PanGlossJobClass.Small => SmallFraction,
            PanGlossJobClass.Diagnostic => DiagnosticFraction,
            _ => DefaultFraction / batches,
        };
        return Resolve(MotifSettings.Text(MotifSettings.ParserMemoryLimit), PhysicalMemoryBytes(), fraction);
    }

    /// <summary>The memory the runtime reports as available to this process before Motif sets its own GC heap limit; total physical memory when unconfined.</summary>
    public static ulong PhysicalMemoryBytes() =>
        (ulong)Math.Max(1, MemoryBudget.HostAvailableMemoryBytes ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    /// <summary>Turns a setting into a ceiling in bytes, or null for none; an unset setting takes the default.</summary>
    public static ulong? Resolve(string? setting, ulong physicalMemoryBytes) =>
        Resolve(setting, physicalMemoryBytes, DefaultFraction);

    /// <summary>Turns a setting into a ceiling in bytes, or null for none; an unset setting takes <paramref name="defaultFraction"/>.</summary>
    public static ulong? Resolve(string? setting, ulong physicalMemoryBytes, double defaultFraction)
    {
        if (string.IsNullOrWhiteSpace(setting)) return (ulong)(physicalMemoryBytes * defaultFraction);
        var text = setting.Trim();
        if (string.Equals(text, "none", StringComparison.OrdinalIgnoreCase)) return null;
        var digits = text;
        var scale = 1UL;
        foreach (var (suffix, suffixScale) in Suffixes)
        {
            if (!text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            digits = text[..^suffix.Length];
            scale = suffixScale;
            break;
        }
        if (ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0 &&
            count <= ulong.MaxValue / scale)
            return count * scale;
        throw new PanGlossMemoryLimitSettingException(
            $"{MotifSettings.ParserMemoryLimit} is '{setting}', which is not a memory limit. Use a number of bytes such as 12884901888, " +
            "a number with a binary suffix such as 12GiB or 512MiB (KiB, MiB, GiB and TiB), or none to remove the " +
            "limit. Unset, the limit is 70% of the memory available to Motif for a batch job (35% with two batches at once; 10% for a small-lane job; 10% for a diagnostic job).");
    }

    /// <summary>A byte count in gibibytes, for a message a person reads.</summary>
    public static string Format(ulong bytes) =>
        (bytes / (double)BytesPerGibibyte).ToString("0.##", CultureInfo.InvariantCulture) + " GiB";
}

/// <summary>A parser run Motif stopped for memory: the ceiling applied and the peak measured, when known.</summary>
/// <param name="LimitBytes">The ceiling the run was held to.</param>
/// <param name="PeakBytes">The largest memory the run was seen to hold, or null when the platform cannot say.</param>
/// <param name="Inferred">
/// True when the stop is inferred from a failed run's peak rather than reported by the platform, so the message says
/// the run was likely stopped by the limit.
/// </param>
public sealed record PanGlossMemoryKill(ulong LimitBytes, ulong? PeakBytes, bool Inferred = false)
{
    // An allocation past the limit fails rather than succeeding, so the peak settles just under it.
    private const double JobPeakShare = 0.95;

    /// <summary>
    /// A heuristic for Windows: a job-object run that failed with its peak within 5% of the limit is read as likely
    /// stopped for memory. The job's own limit-violation record (JOBOBJECT_LIMIT_VIOLATION_INFORMATION) would say so
    /// exactly and is the intended replacement.
    /// </summary>
    public static PanGlossMemoryKill? FromJobPeak(ulong limitBytes, ulong peakBytes, int exitCode) =>
        exitCode != 0 && peakBytes >= limitBytes * JobPeakShare
            ? new PanGlossMemoryKill(limitBytes, peakBytes, Inferred: true) : null;

    /// <summary>One plain statement of what happened and what to do about it, for a refusal's message.</summary>
    public string Describe() =>
        (Inferred
            ? "The parser failed after using nearly all the memory Motif allows, so it was likely stopped by the memory " +
              $"limit. The limit was {PanGlossMemoryLimit.Format(LimitBytes)}"
            : $"The parser used more memory than Motif allows and was stopped. The limit was {PanGlossMemoryLimit.Format(LimitBytes)}") +
        (PeakBytes is { } peak ? $" and the parser had reached {PanGlossMemoryLimit.Format(peak)}. " : ". ") +
        "Run the parser with fewer threads or a per-word parser work limit. The limit protects the rest of this computer; " +
        $"to raise it or remove it, set {MotifSettings.ParserMemoryLimit} to a number of bytes or to none.";
}
