using SIL.Motif.Host.Platform;
using Xunit;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// The reasons a test is skipped on a platform it does not apply to. A test that returns early on the wrong
/// platform passes without running, so the run reports it as green; a skip reports it as skipped.
/// </summary>
internal static class PlatformSkip
{
    internal static string? WhenWindows(string reason) => HostPlatform.IsWindows ? reason : null;

    internal static string? UnlessWindows(string reason) => HostPlatform.IsWindows ? null : reason;

    internal static string? UnlessLinux(string reason) => HostPlatform.IsLinux ? null : reason;

    internal static string? UnlessUnix(string reason) =>
        HostPlatform.IsLinux || HostPlatform.IsMacOS ? null : reason;
}

/// <summary>A fact that runs everywhere except Windows, whose file and process semantics it does not cover.</summary>
public sealed class RequiresNonWindowsFactAttribute : FactAttribute
{
    public RequiresNonWindowsFactAttribute() => Skip = PlatformSkip.WhenWindows("Runs only where the platform is not Windows.");
}

/// <summary>A fact that runs only on Windows.</summary>
public sealed class RequiresWindowsFactAttribute : FactAttribute
{
    public RequiresWindowsFactAttribute() => Skip = PlatformSkip.UnlessWindows("Runs only on Windows.");
}

/// <summary>A fact that runs only on Linux.</summary>
public sealed class RequiresLinuxFactAttribute : FactAttribute
{
    public RequiresLinuxFactAttribute() => Skip = PlatformSkip.UnlessLinux("Runs only on Linux.");
}

/// <summary>A fact that runs only on Linux and macOS.</summary>
public sealed class RequiresUnixFactAttribute : FactAttribute
{
    public RequiresUnixFactAttribute() => Skip = PlatformSkip.UnlessUnix("Runs only on Linux and macOS.");
}

/// <summary>A theory that runs everywhere except Windows.</summary>
public sealed class RequiresNonWindowsTheoryAttribute : TheoryAttribute
{
    public RequiresNonWindowsTheoryAttribute() => Skip = PlatformSkip.WhenWindows("Runs only where the platform is not Windows.");
}

/// <summary>A theory that runs only on Windows.</summary>
public sealed class RequiresWindowsTheoryAttribute : TheoryAttribute
{
    public RequiresWindowsTheoryAttribute() => Skip = PlatformSkip.UnlessWindows("Runs only on Windows.");
}

/// <summary>A theory that runs only on Linux.</summary>
public sealed class RequiresLinuxTheoryAttribute : TheoryAttribute
{
    public RequiresLinuxTheoryAttribute() => Skip = PlatformSkip.UnlessLinux("Runs only on Linux.");
}

/// <summary>A theory that runs only on Linux and macOS.</summary>
public sealed class RequiresUnixTheoryAttribute : TheoryAttribute
{
    public RequiresUnixTheoryAttribute() => Skip = PlatformSkip.UnlessUnix("Runs only on Linux and macOS.");
}
