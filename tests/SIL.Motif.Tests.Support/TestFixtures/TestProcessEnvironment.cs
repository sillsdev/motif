using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Sets one environment variable for the whole process until disposed, for a test of what a child process or the process
/// environment itself carries. It refuses a Motif setting, which a test sets for its own flow with
/// <see cref="MotifSettings.Push"/>, so a test that uses this one cannot leak a Motif setting into a parallel test.
/// Pick a name no other test or product code reads (a unique suffix is enough).
/// </summary>
public static class TestProcessEnvironment
{
    public static IDisposable Set(string name, string? value)
    {
        if (MotifSettings.All.Any(setting => string.Equals(setting.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"{name} is a Motif setting: set it with MotifSettings.Push, which is scoped to the test's own flow.", nameof(name));
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        return new Restore(name, previous);
    }

    private sealed class Restore(string name, string? previous) : IDisposable
    {
        public void Dispose() => Environment.SetEnvironmentVariable(name, previous);
    }
}
