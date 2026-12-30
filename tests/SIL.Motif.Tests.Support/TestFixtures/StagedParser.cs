using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>The parser the build stages one folder above the test assemblies, as <c>test.ps1</c> names it.</summary>
/// <remarks>
/// Discovery reads the real-parser attributes before any initializer of the test assembly has run, so each attribute
/// adopts the staged parser itself; discovery and execution then agree on whether a theory is skipped.
/// </remarks>
public static class StagedParser
{
    /// <summary>What the warm-parser parity test reads; the product has no setting for it.</summary>
    public const string ServeVariable = "MOTIF_PANGLOSS_SERVE_EXE";

    /// <summary>Names the staged parser in this process when neither the caller nor the product's search found one.</summary>
    public static void Adopt() => Adopt(AppContext.BaseDirectory, PanGlossExecutable.TryLocate() is not null,
        Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable);

    /// <summary>The same rule over a given environment.</summary>
    public static void Adopt(string baseDirectory, bool located, Func<string, string?> read, Action<string, string?> write)
    {
        if (located || !string.IsNullOrWhiteSpace(read(MotifSettings.PanGlossExe.Name))) return;
        var staged = Path.GetFullPath(Path.Combine(baseDirectory, "..", PanGlossExecutable.ExecutableFileName));
        if (!File.Exists(staged)) return;
        write(MotifSettings.PanGlossExe.Name, staged);
        if (string.IsNullOrWhiteSpace(read(ServeVariable)))
            write(ServeVariable, staged);
    }
}
