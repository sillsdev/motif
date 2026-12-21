using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Reads the build of this process as a Trial records it, the same way in the command line and the runner.</summary>
internal static class TrialBuildIdentity
{
    private static readonly Lazy<string> Assemblies = new(ReadAssemblies);

    /// <summary>This process's Motif build, with the version of the parser at <paramref name="parserPath"/>.</summary>
    internal static TrialBuild Running(string? parserPath) => Describe(MotifProductVersion.BuildSourceSha, ParserVersion(parserPath));

    /// <summary>A build of this Motif version with <paramref name="sourceSha"/>, which a test may set to none.</summary>
    internal static TrialBuild Describe(string? sourceSha, string? panglossVersion) =>
        new(sourceSha, MotifProductVersion.CurrentText, panglossVersion)
        {
            UnstampedBuildId = sourceSha is null ? Assemblies.Value : null,
        };

    // Every Motif assembly the engine is built from; a change to any of them gives another identity.
    private static string ReadAssemblies()
    {
        var found = new SortedDictionary<string, Guid>(StringComparer.Ordinal);
        var pending = new Stack<Assembly>([typeof(TrialBuildIdentity).Assembly]);
        while (pending.TryPop(out var assembly))
        {
            if (!found.TryAdd(assembly.GetName().Name!, assembly.ManifestModule.ModuleVersionId)) continue;
            foreach (var reference in assembly.GetReferencedAssemblies())
                if (reference.Name!.StartsWith("SIL.Motif.", StringComparison.Ordinal))
                    pending.Push(Assembly.Load(reference));
        }
        var text = string.Join('\n', found.Select(item => item.Key + " " + item.Value));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private static string? ParserVersion(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var version = ParserExecutableIdentity.ReadVersion(path);
            return string.IsNullOrWhiteSpace(version) || version == "unavailable" ? null : version;
        }
        catch (AssessorUnavailableException)
        {
            return null;
        }
    }
}
