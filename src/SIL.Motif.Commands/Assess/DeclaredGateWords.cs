using System.Text.Json;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Config;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Assess;

/// <summary>Reads the words declared in <c>[gate] word-sets</c> (via named Selections or JSONL manifests).</summary>
internal static class DeclaredGateWords
{
    internal static HashSet<string> Collect(
        ProjectConfiguration configuration,
        ProjectLocator project,
        NamedSelectionRepository? namedSelections)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        if (configuration.GateWordSets is not { Count: > 0 } gateIds) return words;
        var gateSet = gateIds.ToHashSet(StringComparer.Ordinal);
        var configDir = Path.GetDirectoryName(ProjectConfigurationReader.PathFor(project)) ?? string.Empty;
        foreach (var reviewSet in configuration.ReviewWordSets)
        {
            if (!gateSet.Contains(reviewSet.Id)) continue;
            if (reviewSet.Selection is { } selectionName && namedSelections?.Get(selectionName) is { } saved)
            {
                foreach (var word in saved.AddedWords) words.Add(word);
            }
            else if (reviewSet.Manifest is { } manifest)
            {
                var manifestPath = Path.IsPathRooted(manifest) ? manifest : Path.Combine(configDir, manifest);
                if (!File.Exists(manifestPath)) continue;
                try
                {
                    foreach (var line in File.ReadLines(manifestPath))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("word", out var w) && w.GetString() is { Length: > 0 } form)
                            words.Add(form);
                        else if (doc.RootElement.TryGetProperty("type", out var t) && t.GetString() is { Length: > 0 } typeForm)
                            words.Add(typeForm);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }
        return words;
    }
}
