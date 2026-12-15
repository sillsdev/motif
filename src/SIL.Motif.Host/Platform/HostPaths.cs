using System.Runtime.InteropServices;

namespace SIL.Motif.Host.Platform;

/// <summary>
/// The one path-comparison policy: paths compare without case on Windows and macOS, whose default volumes ignore case
/// (the same rule FieldWorks applies to project paths), and exactly on Linux. Every path equality, prefix test, set,
/// dictionary key and lock name goes through here, so no call site decides case on its own. A case-sensitive APFS volume
/// is not detected, so a guard may then pass a path whose case twin names another file.
/// </summary>
public static class HostPaths
{
    private static readonly bool HostIgnoresCase = IgnoresCase(CurrentPlatform());
    private static readonly AsyncLocal<OSPlatform?> Pretended = new();

    /// <summary>Whether paths on this OS compare without case.</summary>
    public static bool IgnoreCase => Pretended.Value is { } platform ? IgnoresCase(platform) : HostIgnoresCase;

    /// <summary>The string comparison for paths on this OS.</summary>
    public static StringComparison Comparison => IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The string comparer for paths on this OS, for sets, dictionaries and sorting.</summary>
    public static StringComparer Comparer => IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Applies another platform's rule to the calling flow until disposed, so a test runs each OS's guard on any host.</summary>
    internal static IDisposable Pretend(OSPlatform platform)
    {
        var before = Pretended.Value;
        Pretended.Value = platform;
        return new Restore(() => Pretended.Value = before);
    }

    /// <summary>Whether two paths name the same place on this OS, compared as written.</summary>
    public static bool Same(string? first, string? second) => string.Equals(first, second, Comparison);

    /// <summary>Whether <paramref name="path"/> begins with <paramref name="prefix"/> on this OS.</summary>
    public static bool StartsWith(string path, string prefix) => path.StartsWith(prefix, Comparison);

    /// <summary>A path folded so two spellings the OS treats as one give one key, for lock names and hashes.</summary>
    public static string Key(string path) => IgnoreCase ? path.ToUpperInvariant() : path;

    /// <summary>
    /// A path folded on Windows only, for a name or digest already on disk: macOS keeps the case it was written with so existing
    /// recovery copies and scope keys still resolve. Use <see cref="Key"/> for anything new.
    /// </summary>
    public static string PersistedKey(string path) => PlatformOrHost() == OSPlatform.Windows ? path.ToUpperInvariant() : path;

    /// <summary>The policy for a named platform, so each OS's rule is tested on any host.</summary>
    internal static bool IgnoresCase(OSPlatform platform) => platform == OSPlatform.Windows || platform == OSPlatform.OSX;

    private static OSPlatform PlatformOrHost() => Pretended.Value ?? CurrentPlatform();

    private static OSPlatform CurrentPlatform() =>
        HostPlatform.IsWindows ? OSPlatform.Windows : HostPlatform.IsMacOS ? OSPlatform.OSX : OSPlatform.Linux;

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
