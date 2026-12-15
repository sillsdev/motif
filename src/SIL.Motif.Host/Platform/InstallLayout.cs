namespace SIL.Motif.Host.Platform;

/// <summary>
/// Where Motif's executables, install registration, per-user config and data live on each operating system.
/// </summary>
/// <remarks>Every file-name suffix, app-bundle and AppImage rule and config-folder rule is here so no caller branches on the OS.</remarks>
public static class InstallLayout
{
    /// <summary>The environment variable an AppImage sets to its own path.</summary>
    public const string AppImageVariable = "APPIMAGE";

    /// <summary>The file name of a program called <paramref name="stem"/> on this operating system.</summary>
    public static string ExecutableName(string stem) => ExecutableName(stem, OperatingSystem.IsWindows());

    /// <summary>The file name of a program called <paramref name="stem"/>, with the Windows suffix when <paramref name="windows"/>.</summary>
    internal static string ExecutableName(string stem, bool windows) => windows ? stem + ".exe" : stem;

    /// <summary>The suffixes a command on <c>PATH</c> may carry on this operating system.</summary>
    public static IReadOnlyList<string> PathExtensions =>
        OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat"] : [string.Empty];

    /// <summary>The path of the running AppImage, or null off Linux or outside an AppImage.</summary>
    public static string? AppImagePath() =>
        AppImagePath(Environment.GetEnvironmentVariable(AppImageVariable), OperatingSystem.IsLinux());

    internal static string? AppImagePath(string? variable, bool linux) =>
        linux && !string.IsNullOrWhiteSpace(variable) ? variable : null;

    /// <summary>The user-level folder a command shim goes in off Windows.</summary>
    public static string UserShimPath(string home) => Path.Combine(home, ".local", "bin", "motif");

    /// <summary>The CLI beside the application files in <paramref name="applicationDirectory"/>.</summary>
    public static string CliPath(string applicationDirectory) =>
        Path.Combine(applicationDirectory, ExecutableName("motif"));

    /// <summary>The CLI inside the macOS app bundle at <paramref name="bundlePath"/>.</summary>
    public static string MacBundleCliPath(string bundlePath) => Path.Combine(bundlePath, "Contents", "MacOS", "motif");

    /// <summary>The <c>.app</c> folder at or above <paramref name="applicationDirectory"/>, or null when it is not in a bundle.</summary>
    public static string? MacAppBundle(string applicationDirectory)
    {
        var directory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationDirectory)));
        for (var i = 0; i < 8 && directory is not null; i++, directory = directory.Parent)
            if (directory.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                return directory.FullName;
        return null;
    }

    /// <summary>Whether the running process lives inside a macOS app bundle.</summary>
    public static bool RunsFromMacAppBundle() => MacAppBundle(AppContext.BaseDirectory) is not null;

    /// <summary>
    /// The folder an application keeps per-user config in: <c>%APPDATA%</c> on Windows, <c>Library/Application Support</c> on
    /// macOS, an absolute <c>XDG_CONFIG_HOME</c> or <c>~/.config</c> elsewhere (a relative value is ignored, as XDG says).
    /// </summary>
    /// <param name="environment">Reads a variable; empty and white-space values count as unset.</param>
    /// <param name="home">The user's home folder.</param>
    /// <param name="application">The application folder under the config root; more segments nest further.</param>
    public static string ConfigFolder(Func<string, string?> environment, string home, params string[] application) =>
        ConfigFolder(environment, home, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), application);

    /// <summary><see cref="ConfigFolder(Func{string, string?}, string, string[])"/> read from the process environment.</summary>
    public static string ConfigFolder(string home, params string[] application) =>
        ConfigFolder(name => Environment.GetEnvironmentVariable(name), home, application);

    internal static string ConfigFolder(
        Func<string, string?> environment, string home, bool windows, bool macOs, params string[] application)
    {
        string? Get(string name) => environment(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
        string root;
        if (windows)
            root = Get("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        else if (macOs)
            root = Path.Combine(home, "Library", "Application Support");
        else
            root = Get("XDG_CONFIG_HOME") is { } xdg && Path.IsPathRooted(xdg) ? Path.GetFullPath(xdg) : Path.Combine(home, ".config");
        return Path.Combine([root, .. application]);
    }

    /// <summary>The folder the installed assistant package and its client record live in; it ignores <c>XDG_DATA_HOME</c>.</summary>
    // Installed clients are recorded here, so moving it would lose them on upgrade.
    public static string AgentPackageFolder() => AgentPackageFolder(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsWindows());

    internal static string AgentPackageFolder(string home, bool windows) => windows
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SIL", "Motif")
        : Path.Combine(home, ".local", "share", "SIL", "Motif");
}
