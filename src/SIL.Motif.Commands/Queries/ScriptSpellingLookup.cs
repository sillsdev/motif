using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>Resolves named words and word-filter values to default spellings, and finds script spellings, from a Baseline.</summary>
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
    /// Whether the stored Baseline summary records more than one vernacular writing system, current or not. A missing or unreadable summary
    /// answers false so the lookup never fails the answer.
    /// </summary>
    internal static bool HasOtherVernacular(MotifDatabase database, ProjectLocator project)
    {
        try
        {
            var evidence = new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
            return evidence is not null && (evidence.Summary.ScriptWordsScanned ||
                evidence.Summary.WritingSystems.Count(ws => ws.Kind == WritingSystemKind.Vernacular) > 1);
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

    /// <summary>
    /// Reads the Baseline's <see cref="ScriptWordIndex"/>. Single-vernacular projects and Baselines that already stored
    /// the index open no project copy.
    /// </summary>
    internal static ScriptWordIndex ReadIndex(MotifDatabase database, ProjectLocator project)
    {
        try
        {
            var repository = new BaselineRepository(database);
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var evidence = repository.GetCurrentEvidence(workspaceKey);
            if (evidence is null) return ScriptWordIndex.Empty;
            if (evidence.Summary.ScriptWords is { } stored) return stored;
            if (evidence.Summary.ScriptWordsScanned) return ScriptWordIndex.Empty;
            if (evidence.Summary.WritingSystems.Count(ws => ws.Kind == WritingSystemKind.Vernacular) <= 1)
                return ScriptWordIndex.Empty;
            var baseline = repository.GetCurrent(workspaceKey);
            if (baseline is null || !File.Exists(baseline.FwDataPath)) return ScriptWordIndex.Empty;
            using var copy = OpenCopy(baseline.FwDataPath);
            return ScriptWordIndex.Read(copy.Cache);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ScriptWordIndex.Empty;
        }
    }

    /// <summary>Reads the Baseline's <see cref="ScriptWordIndex"/> for a project path, or empty when none is recorded.</summary>
    internal static ScriptWordIndex ReadIndex(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return ScriptWordIndex.Empty;
        return ProjectStoreCommand.ReadExisting(
            projectPath,
            CommandOutcome<ScriptWordIndex>.Success(ScriptWordIndex.Empty),
            (database, project) => CommandOutcome<ScriptWordIndex>.Success(ReadIndex(database, project))).Value
            ?? ScriptWordIndex.Empty;
    }

    /// <summary>Moves the word to its default spelling through the same rule pasted words follow, and reads its other-vernacular spelling.</summary>
    internal static Lookup Resolve(BaselineReadCache? reader, string word)
    {
        if (reader is null) return new(word, null, null);
        try
        {
            var normalized = word.Normalize(NormalizationForm.FormD);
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

    /// <summary>Resolves one word through the Baseline's <see cref="ScriptWordIndex"/>; returns it unchanged for single-vernacular projects.</summary>
    internal static CommandOutcome<string> ResolveWord(MotifDatabase database, ProjectLocator project, string word) =>
        ResolveWord(ReadIndex(database, project), word);

    /// <summary>Resolves one word through <paramref name="index"/>; returns it unchanged when the index is empty or the word is already default.</summary>
    internal static CommandOutcome<string> ResolveWord(ScriptWordIndex index, string word)
    {
        if (string.IsNullOrWhiteSpace(word) || index.IsEmpty) return CommandOutcome<string>.Success(word);
        var normalized = word.Trim().Normalize(NormalizationForm.FormD);
        var resolution = index.Apply([normalized]);
        if (ScriptWordRefusal.For(resolution) is { } refusal) return CommandOutcome<string>.Refused(refusal);
        var target = resolution.Words[0];
        return CommandOutcome<string>.Success(target == normalized ? word : target);
    }

    /// <summary>
    /// Resolves the word column of plain or tab-delimited lines (<c>word</c>, <c>word\treason</c>, <c>word\tanalysisId</c>,
    /// <c>word\tcount</c>) to NFD default spellings, preserving the rest of each line verbatim. Blank lines pass through unchanged.
    /// </summary>
    // A cause is no word, so only the word lines are resolved; a resolved line keeps its place among them.
    internal static CommandOutcome<IReadOnlyList<string>?> ResolveLostReadingLines(ScriptWordIndex index,
        IReadOnlyList<string>? lines)
    {
        if (lines is null) return CommandOutcome<IReadOnlyList<string>?>.Success(null);
        var words = lines.Where(line => !SIL.Motif.Contract.Review.LostReadingCauses.IsCause(line.Trim())).ToArray();
        var resolved = ResolveWordLines(index, words);
        if (!resolved.Succeeded) return resolved;
        return CommandOutcome<IReadOnlyList<string>?>.Success(
            [.. lines.Where(line => SIL.Motif.Contract.Review.LostReadingCauses.IsCause(line.Trim())), .. resolved.Value ?? []]);
    }

    internal static CommandOutcome<IReadOnlyList<string>?> ResolveWordLines(ScriptWordIndex index, IReadOnlyList<string>? lines)
    {
        if (lines is null || lines.Count == 0 || index.IsEmpty) return CommandOutcome<IReadOnlyList<string>?>.Success(lines);
        var parsed = new (bool Blank, string Raw, string Normalized, bool HasTab, string Tail)[lines.Count];
        var words = new List<string>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                parsed[i] = (true, raw, "", false, "");
                continue;
            }
            var parts = raw.Split('\t', 2);
            var trimmed = parts[0].Trim();
            if (trimmed.Length == 0)
            {
                parsed[i] = (true, raw, "", false, "");
                continue;
            }
            var normalized = trimmed.Normalize(NormalizationForm.FormD);
            parsed[i] = (false, raw, normalized, parts.Length > 1, parts.Length > 1 ? parts[1] : "");
            words.Add(normalized);
        }
        if (words.Count == 0) return CommandOutcome<IReadOnlyList<string>?>.Success(lines);
        var resolution = index.Apply(words);
        if (ScriptWordRefusal.For(resolution) is { } refusal)
            return CommandOutcome<IReadOnlyList<string>?>.Refused(refusal);
        var changed = false;
        var result = new string[lines.Count];
        var resolvedAt = 0;
        for (var i = 0; i < parsed.Length; i++)
        {
            var item = parsed[i];
            if (item.Blank) { result[i] = item.Raw; continue; }
            var target = resolution.Words[resolvedAt++];
            if (target == item.Normalized) result[i] = item.Raw;
            else
            {
                changed = true;
                result[i] = item.HasTab ? target + "\t" + item.Tail : target;
            }
        }
        return CommandOutcome<IReadOnlyList<string>?>.Success(changed ? result : lines);
    }

    /// <summary>
    /// Resolves the <c>word</c> property of JSONL manifest rows (<c>--expect-retired</c>, <c>--expect-added</c>) to NFC
    /// (matching <see cref="ReadingManifestFormat.TryParseRow"/>), leaving signature, count, mechanism, and malformed lines untouched.
    /// </summary>
    internal static CommandOutcome<IReadOnlyList<string>?> ResolveManifestLines(ScriptWordIndex index, IReadOnlyList<string>? lines)
    {
        if (lines is null || lines.Count == 0 || index.IsEmpty) return CommandOutcome<IReadOnlyList<string>?>.Success(lines);
        var parsed = new (bool HasWord, string Raw, string Normalized)[lines.Count];
        var words = new List<string>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            if (string.IsNullOrWhiteSpace(raw) || !ReadingManifestFormat.TryParseRow(raw, out var word, out _, out _))
            {
                parsed[i] = (false, raw, "");
                continue;
            }
            var normalized = word.Normalize(NormalizationForm.FormD);
            parsed[i] = (true, raw, normalized);
            words.Add(normalized);
        }
        if (words.Count == 0) return CommandOutcome<IReadOnlyList<string>?>.Success(lines);
        var resolution = index.Apply(words);
        if (ScriptWordRefusal.For(resolution) is { } refusal)
            return CommandOutcome<IReadOnlyList<string>?>.Refused(refusal);
        var changed = false;
        var result = new string[lines.Count];
        var resolvedAt = 0;
        for (var i = 0; i < parsed.Length; i++)
        {
            var item = parsed[i];
            if (!item.HasWord) { result[i] = item.Raw; continue; }
            var target = resolution.Words[resolvedAt++];
            if (target == item.Normalized) result[i] = item.Raw;
            else
            {
                changed = true;
                var obj = JsonNode.Parse(item.Raw)!.AsObject();
                obj["word"] = target.Normalize(NormalizationForm.FormC);
                result[i] = obj.ToJsonString();
            }
        }
        return CommandOutcome<IReadOnlyList<string>?>.Success(changed ? result : lines);
    }

    /// <summary>
    /// Resolves exact literal word predicates (<c>eq</c>, <c>ne</c>, <c>in</c>, <c>nin</c>, <c>has</c>) on <paramref name="wordColumn"/>
    /// inside a query <c>--where</c> expression. Unparseable expressions pass through unchanged so the caller emits its own error.
    /// With <paramref name="keepNamed"/> a predicate matches the named spelling as well as the default one, for rows read from
    /// a word list that may be written in either.
    /// </summary>
    internal static CommandOutcome<string?> ResolveWhereWords(ScriptWordIndex index, string? where, string wordColumn,
        bool keepNamed = false)
    {
        if (string.IsNullOrWhiteSpace(where) || index.IsEmpty) return CommandOutcome<string?>.Success(where);
        if (!QueryExprText.TryParse(where, out var expr, out _)) return CommandOutcome<string?>.Success(where);
        var words = new List<string>();
        CollectWhereWords(expr, wordColumn, words);
        if (words.Count == 0) return CommandOutcome<string?>.Success(where);
        var resolution = index.Apply(words);
        if (ScriptWordRefusal.For(resolution) is { } refusal) return CommandOutcome<string?>.Refused(refusal);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var changed = false;
        for (var i = 0; i < words.Count; i++)
        {
            var target = resolution.Words[i];
            if (target != words[i])
            {
                map[words[i]] = target;
                changed = true;
            }
        }
        if (!changed) return CommandOutcome<string?>.Success(where);
        return CommandOutcome<string?>.Success(QueryExprText.Print(RewriteWhereWords(expr, wordColumn, map, keepNamed)));
    }

    private static void CollectWhereWords(QueryExpr expr, string wordColumn, List<string> words)
    {
        switch (expr)
        {
            case QueryAnd and:
                foreach (var item in and.Items) CollectWhereWords(item, wordColumn, words);
                break;
            case QueryOr or:
                foreach (var item in or.Items) CollectWhereWords(item, wordColumn, words);
                break;
            case QueryNot not:
                CollectWhereWords(not.Item, wordColumn, words);
                break;
            case QueryVs vs:
                CollectWhereWords(vs.Item, wordColumn, words);
                break;
            case QueryField field when field.Field == wordColumn:
                if (field.Op is QueryOps.Eq or QueryOps.Ne && field.Value is string text && !string.IsNullOrWhiteSpace(text))
                    words.Add(text.Trim().Normalize(NormalizationForm.FormD));
                else if (field.Op is QueryOps.In or QueryOps.Nin or QueryOps.Has && field.Value is string[] list)
                    foreach (var item in list)
                        if (!string.IsNullOrWhiteSpace(item)) words.Add(item.Trim().Normalize(NormalizationForm.FormD));
                break;
        }
    }

    private static QueryExpr RewriteWhereWords(QueryExpr expr, string wordColumn, IReadOnlyDictionary<string, string> map,
        bool keepNamed)
    {
        QueryExpr Rewrite(QueryExpr item) => RewriteWhereWords(item, wordColumn, map, keepNamed);
        string[] Spellings(string named) =>
            !map.TryGetValue(named.Trim().Normalize(NormalizationForm.FormD), out var target) ? [named]
            : keepNamed ? [named, target] : [target];
        return expr switch
        {
            QueryAnd and => new QueryAnd([.. and.Items.Select(Rewrite)]),
            QueryOr or => new QueryOr([.. or.Items.Select(Rewrite)]),
            QueryNot not => new QueryNot(Rewrite(not.Item)),
            QueryVs vs => new QueryVs(Rewrite(vs.Item)),
            QueryField field when field.Field == wordColumn => field.Op switch
            {
                QueryOps.Eq or QueryOps.Ne when field.Value is string text => Spellings(text) switch
                {
                    [var only] => only == text ? field : field with { Value = only },
                    var both => field with { Op = field.Op == QueryOps.Eq ? QueryOps.In : QueryOps.Nin, Value = both },
                },
                QueryOps.In or QueryOps.Nin or QueryOps.Has when field.Value is string[] list =>
                    field with { Value = list.SelectMany(Spellings).ToArray() },
                _ => field,
            },
            _ => expr,
        };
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
