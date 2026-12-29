using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Decisions;

/// <summary>A sentence of a registered Source, and where a reader finds it.</summary>
internal sealed record SourceSentence(string Source, string Place, string Text);

/// <summary>The sentences of the Sources that have running text, in the Source list's order.</summary>
internal static class SourceSentences
{
    /// <summary>
    /// The sentences of every Source that is listed, not Removed and has running text, read as they are asked for.
    /// A Source that cannot be read is named in <paramref name="unread"/>.
    /// </summary>
    public static IEnumerable<SourceSentence> Read(ProjectLocator project, IReadOnlyList<SourceListEntry> sources,
        List<string> unread)
    {
        foreach (var source in sources.Where(entry => entry is { Status: SourceStatus.Active, IsValid: true } &&
                     entry.Id.Length > 0 && entry.Kind is SourceKind.Paratext or SourceKind.Corpus))
        {
            IReadOnlyList<SourceSentence> sentences;
            try
            {
                sentences = source.Kind == SourceKind.Paratext ? Scripture(project, source) : Corpus(project, source);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or InvalidDataException or ArgumentException or JsonException)
            {
                unread.Add(source.Id);
                continue;
            }
            foreach (var sentence in sentences) yield return sentence;
        }
    }

    private static IReadOnlyList<SourceSentence> Scripture(ProjectLocator project, SourceListEntry source)
    {
        if (!ScriptureLocalStore.ForInstallation().Read(ProjectWorkspaceKey.Compute(project)).SourcePaths
                .TryGetValue(source.Id, out var folder))
            throw new InvalidDataException("The Source has no folder on this computer.");
        return ParatextPassages.Read(folder).Where(passage => InContext(source, passage.Locator))
            .SelectMany(passage => passage.Verses)
            .SelectMany(verse => Split(verse.Text)
                .Select(text => new SourceSentence(source.Id, verse.AnchorReference, text)))
            .ToArray();
    }

    // A Passage is located as its book and chapter, such as "MAT 5".
    private static bool InContext(SourceListEntry source, string locator)
    {
        var at = locator.LastIndexOf(' ');
        return at > 0 && int.TryParse(locator.AsSpan(at + 1), out var chapter) &&
            source.Context!.Contains(locator[..at], chapter);
    }

    private static IReadOnlyList<SourceSentence> Corpus(ProjectLocator project, SourceListEntry source)
    {
        if (source.Path.Length == 0) throw new InvalidDataException("The Source has no path.");
        var root = ProjectSources.Absolute(project, source.Path);
        var files = File.Exists(root) ? [root] : Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file) is ".txt" or ".jsonl")
            .Order(StringComparer.Ordinal).ToArray();
        var sentences = new List<SourceSentence>();
        foreach (var file in files)
        {
            var name = File.Exists(root)
                ? Path.GetFileName(file)
                : Path.GetRelativePath(root, file).Replace('\\', '/');
            var number = 0;
            foreach (var line in File.ReadLines(file))
            {
                number++;
                var text = Path.GetExtension(file) == ".jsonl" ? TextOf(line) : line;
                sentences.AddRange(Split(text).Select(one => new SourceSentence(source.Id, $"{name}:{number}", one)));
            }
        }
        return sentences;
    }

    private static string TextOf(string line)
    {
        if (line.Trim().Length == 0) return "";
        using var row = JsonDocument.Parse(line);
        return row.RootElement.ValueKind == JsonValueKind.Object &&
            row.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
            ? text.GetString()! : "";
    }

    private static IEnumerable<string> Split(string text) =>
        Regex.Split(text, @"(?<=[.!?])\s+").Select(part => part.Trim()).Where(part => part.Length > 0);
}
