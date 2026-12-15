using System.Runtime.InteropServices;

namespace SIL.Motif.Host.Platform;

/// <summary>
/// The one path-comparison policy: paths compare without case on Windows and macOS, whose default volumes ignore case
/// (the same rule FieldWorks applies to project paths), and exactly on Linux. Every path equality, prefix test, set,
/// dictionary key and lock name goes through here, so no call site decides case on its own.
/// </summary>
public static class HostPaths
{
    /// <summary>Whether paths on this OS compare without case.</summary>
    public static bool IgnoreCase { get; } = IgnoresCase(CurrentPlatform());

    /// <summary>The string comparison for paths on this OS.</summary>
    public static StringComparison Comparison { get; } = IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The string comparer for paths on this OS, for sets, dictionaries and sorting.</summary>
    public static StringComparer Comparer { get; } = IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Whether two paths name the same place on this OS, compared as written.</summary>
    public static bool Same(string? first, string? second) => string.Equals(first, second, Comparison);

    /// <summary>Whether <paramref name="path"/> begins with <paramref name="prefix"/> on this OS.</summary>
    public static bool StartsWith(string path, string prefix) => path.StartsWith(prefix, Comparison);

    /// <summary>A path folded so two spellings the OS treats as one give one key, for lock names and hashes.</summary>
    public static string Key(string path) => IgnoreCase ? path.ToUpperInvariant() : path;

    /// <summary>The policy for a named platform, so each OS's rule is tested on any host.</summary>
    internal static bool IgnoresCase(OSPlatform platform) => platform == OSPlatform.Windows || platform == OSPlatform.OSX;

    private static OSPlatform CurrentPlatform() =>
        OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
}
