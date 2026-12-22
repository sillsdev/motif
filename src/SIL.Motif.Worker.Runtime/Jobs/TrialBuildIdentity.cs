using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Reads the build of this process as a Trial records it, the same way in the command line and the runner.</summary>
internal static class TrialBuildIdentity
{
    private static readonly Lazy<string> Assemblies = new(() => Identify(AppContext.BaseDirectory));

    /// <summary>This process's Motif build, with the version of the parser at <paramref name="parserPath"/>.</summary>
    internal static TrialBuild Running(string? parserPath) => Describe(MotifProductVersion.BuildSourceSha, ParserVersion(parserPath));

    /// <summary>A build of this Motif version with <paramref name="sourceSha"/>, which a test may set to none.</summary>
    internal static TrialBuild Describe(string? sourceSha, string? panglossVersion) =>
        new(sourceSha, MotifProductVersion.CurrentText, panglossVersion)
        {
            UnstampedBuildId = sourceSha is null ? Assemblies.Value : null,
        };

    /// <summary>The build a completed Trial's result records for the process that made it, or null when it records none.</summary>
    internal static TrialBuild? MadeBy(string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("build", out var build)
                    ? build.Deserialize<TrialBuild>(MotifJson.CreateOptions()) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// An id of every Motif assembly a Trial's result comes from, read from the files in
    /// <paramref name="directory"/> so the command line and the runner beside it compute the same one.
    /// </summary>
    internal static string Identify(string directory)
    {
        var found = new SortedDictionary<string, Guid>(StringComparer.Ordinal);
        // Commands is a root by name: the runner does not load it, yet it composes a Trial's inputs and report.
        var pending = new Stack<string>([typeof(TrialBuildIdentity).Assembly.GetName().Name!, "SIL.Motif.Commands"]);
        while (pending.TryPop(out var name))
        {
            if (found.ContainsKey(name)) continue;
            using var file = new PEReader(File.OpenRead(Path.Combine(directory, name + ".dll")));
            var metadata = file.GetMetadataReader();
            found.Add(name, metadata.GetGuid(metadata.GetModuleDefinition().Mvid));
            foreach (var handle in metadata.AssemblyReferences)
            {
                var reference = metadata.GetString(metadata.GetAssemblyReference(handle).Name);
                if (reference.StartsWith("SIL.Motif.", StringComparison.Ordinal)) pending.Push(reference);
            }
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
