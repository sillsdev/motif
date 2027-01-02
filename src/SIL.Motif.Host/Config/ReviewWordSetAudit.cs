using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Host.Config;

/// <summary>Unregistered and unreadable review word set files beside a project.</summary>
/// <param name="Unregistered">Relative paths of <c>SharedSettings/*.jsonl</c> files not declared in <c>.motif.toml</c>, sorted ordinally.</param>
/// <param name="Unreadable">Registered manifests or <c>SharedSettings/*.jsonl</c> files that cannot be loaded, sorted ordinally.</param>
public sealed record ReviewWordSetAuditResult(
    IReadOnlyList<string> Unregistered,
    IReadOnlyList<UnreadableWordSet> Unreadable);

/// <summary>Finds unregistered <c>SharedSettings/*.jsonl</c> files and unreadable review word set manifests.</summary>
public static class ReviewWordSetAudit
{
    /// <summary>Audits registered manifests and top-level <c>SharedSettings/*.jsonl</c> files without throwing on malformed lists.</summary>
    public static ReviewWordSetAuditResult Scan(ProjectLocator project, ProjectConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(configuration);

        var configPath = ProjectConfigurationReader.PathFor(project);
        var projectDir = Path.GetDirectoryName(project.FullFwDataPath)!;
        var registeredPaths = new HashSet<string>(StringComparer.Ordinal);
        var unreadable = new List<UnreadableWordSet>();

        foreach (var set in configuration.ReviewWordSets)
        {
            if (set.Manifest is null) continue;
            var fullPath = set.ResolveManifestPath(configPath)!;
            registeredPaths.Add(MachineScope.FullPath(fullPath));
            if (!File.Exists(fullPath))
            {
                unreadable.Add(new UnreadableWordSet(set.Id, set.Manifest, "file not found"));
                continue;
            }
            try
            {
                _ = ReviewWordSetManifestReader.Read(fullPath, set.Role);
            }
            catch (Exception ex) when (ex is ProjectConfigurationException or IOException
                or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            {
                unreadable.Add(new UnreadableWordSet(set.Id, set.Manifest, ex.Message));
            }
        }

        var unregistered = new List<string>();
        var sharedSettingsDir = Path.Combine(projectDir, "SharedSettings");
        if (Directory.Exists(sharedSettingsDir))
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(sharedSettingsDir, "*.jsonl", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                files = [];
            }

            foreach (var file in files.Order(StringComparer.Ordinal))
            {
                var fullPath = MachineScope.FullPath(file);
                if (registeredPaths.Contains(fullPath)) continue;
                var relative = Path.Combine("SharedSettings", Path.GetFileName(file)).Replace('\\', '/');
                unregistered.Add(relative);
                try
                {
                    _ = ReviewWordSetManifestReader.Read(fullPath);
                }
                catch (Exception ex) when (ex is ProjectConfigurationException or IOException
                    or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                {
                    unreadable.Add(new UnreadableWordSet(null, relative, ex.Message));
                }
            }
        }

        return new ReviewWordSetAuditResult(
            unregistered.Order(StringComparer.Ordinal).ToArray(),
            unreadable
                .OrderBy(item => item.Path, StringComparer.Ordinal)
                .ThenBy(item => item.Id ?? string.Empty, StringComparer.Ordinal)
                .ToArray());
    }
}
