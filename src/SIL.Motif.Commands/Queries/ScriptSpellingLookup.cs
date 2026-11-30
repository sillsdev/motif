using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>Resolves the one word a single-word answer names, and finds its other-vernacular spelling, from a project copy.</summary>
internal static class ScriptSpellingLookup
{
    /// <summary>How many project copies this thread's lookups have opened; tests read it to prove single-vernacular projects open none.</summary>
    [ThreadStatic]
    internal static int CopiesOpened;

    /// <summary>The word to ask the parser about, its other-vernacular spelling, or the refusal naming why it cannot be asked.</summary>
    internal readonly record struct Lookup(string Word, string? ScriptSpelling, Refusal? Refusal);

    /// <summary>Opens a copy for the lookup, counting it.</summary>
    internal static BaselineReadCache OpenCopy(string fwDataPath)
    {
        CopiesOpened++;
        return BaselineReadCache.Open(fwDataPath);
    }

    /// <summary>
    /// Whether the stored Baseline summary lists more than one vernacular writing system. A missing or unreadable summary
    /// answers false so the lookup never fails the answer.
    /// </summary>
    internal static bool HasOtherVernacular(MotifDatabase database, ProjectLocator project)
    {
        try
        {
            var evidence = new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
            return evidence is not null && evidence.Summary.WritingSystems.Count(ws => ws.Kind == WritingSystemKind.Vernacular) > 1;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Opens a copy when the project has another vernacular writing system, or returns null when it does not or the copy cannot be opened.</summary>
    internal static BaselineReadCache? OpenIfNeeded(MotifDatabase database, ProjectLocator project, string fwDataPath)
    {
        if (!HasOtherVernacular(database, project)) return null;
        try { return OpenCopy(fwDataPath); }
        catch (Exception exception) when (exception is not OperationCanceledException) { return null; }
    }

    /// <summary>Moves the word to its default spelling through the same rule pasted words follow, and reads its other-vernacular spelling.</summary>
    internal static Lookup Resolve(BaselineReadCache? reader, string word)
    {
        if (reader is null) return new(word, null, null);
        try
        {
            var normalized = word.Normalize(System.Text.NormalizationForm.FormD);
            var resolution = WordformSpellings.ResolveToDefault(reader.Cache, [normalized]);
            if (ScriptWordRefusal.For(resolution) is { } refusal) return new(word, null, refusal);
            var target = resolution.Words[0];
            return new(target == normalized ? word : target,
                WordformSpellings.ScriptByDefault(reader.Cache).GetValueOrDefault(target), null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(word, null, null);
        }
    }
}

/// <summary>The refusal for named words that cannot be moved to a default spelling.</summary>
internal static class ScriptWordRefusal
{
    internal static Refusal? For(SpellingResolution resolution)
    {
        if (resolution.IsComplete) return null;
        var parts = new List<string>();
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (resolution.Unresolved.Count > 0)
        {
            parts.Add($"{resolution.Unresolved.Count} named word(s) are in a non-default vernacular writing system and no " +
                      "wordform with a default spelling has them, so they cannot be parsed: " +
                      string.Join(", ", resolution.Unresolved) +
                      ". Run forms transduce into the default vernacular writing system first.");
            facts["unresolvedWords"] = string.Join(" ", resolution.Unresolved);
        }
        if (resolution.Ambiguous.Count > 0)
        {
            parts.Add("Named word(s) are ambiguous, each spelled by more than one wordform: " +
                      string.Join("; ", resolution.Ambiguous.Select(pair => $"{pair.Key} ({string.Join(", ", pair.Value)})")) +
                      ". Name the default spelling instead.");
            facts["ambiguousWords"] = string.Join(" ", resolution.Ambiguous.Keys);
        }
        return new Refusal(RefusalCodes.SelectionWordsUnresolved, FailureReason.InvalidArgument,
            string.Join(" ", parts), facts);
    }
}
