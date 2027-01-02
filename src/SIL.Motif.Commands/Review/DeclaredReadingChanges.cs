using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The words an author declares will lose, change or gain a second reading, read from the files of <c>--expect-loss</c>, <c>--expect-changed</c>
/// and <c>--expect-gold-doubled</c>, and the judgement of a whole-corpus read against them. <c>motif trial</c> and <c>query words --vs</c> both read the files here.
/// </summary>
public sealed class DeclaredReadingChanges
{
    /// <summary>How many undeclared words and unchanged declared words the block lists.</summary>
    public const int Listed = 20;

    private readonly HashSet<string> _lost;
    private readonly HashSet<string> _changed;
    private readonly HashSet<string> _doubled;

    // The words the loss file names only with analysis ids, each with those ids.
    private readonly Dictionary<string, HashSet<string>> _lostIds;

    // Non-default vernacular spelling (NFD) to default spelling (NFD), so script-written rows match declarations.
    private readonly IReadOnlyDictionary<string, string>? _scriptToDefault;

    private DeclaredReadingChanges(IEnumerable<string> lost, IEnumerable<string> changed, IEnumerable<string> doubled,
        Dictionary<string, HashSet<string>> lostIds, IReadOnlyDictionary<string, string>? scriptToDefault = null)
    {
        _lostIds = lostIds;
        _scriptToDefault = scriptToDefault;
        _lost = [.. lost.Select(Key)];
        _changed = [.. changed.Select(Key)];
        _doubled = [.. doubled.Select(Key)];
    }

    /// <summary>Whether a lost word is named by analysis ids, so judging it needs the readings it lost.</summary>
    internal bool NamesIds => _lostIds.Count > 0;

    /// <summary>Every word declared across loss, changed, and doubled expectations (NFD keys).</summary>
    internal IReadOnlySet<string> AllDeclaredKeys()
    {
        var all = new HashSet<string>(_lost, StringComparer.Ordinal);
        all.UnionWith(_changed);
        all.UnionWith(_doubled);
        return all;
    }

    /// <summary>Resolves all declared words through the Baseline's script word index, refusing unresolved or ambiguous ones.</summary>
    internal CommandOutcome<DeclaredReadingChanges> ResolveWith(SIL.Motif.Host.Texts.ScriptWordIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (index.IsEmpty || (_lost.Count == 0 && _changed.Count == 0 && _doubled.Count == 0))
            return CommandOutcome<DeclaredReadingChanges>.Success(this);
        var keys = AllDeclaredKeys().ToArray();
        var resolution = index.Apply(keys);
        if (SIL.Motif.Commands.Queries.ScriptWordRefusal.For(resolution) is { } refusal)
            return CommandOutcome<DeclaredReadingChanges>.Refused(refusal);
        var mapped = new Dictionary<string, string>(keys.Length, StringComparer.Ordinal);
        for (var i = 0; i < keys.Length; i++) mapped[keys[i]] = resolution.Words[i];
        IReadOnlyList<string> Map(HashSet<string> set) =>
            set.Count == 0 ? [] : set.Select(key => mapped[key]).ToArray();
        var scriptToDefault = index.Resolved.Count == 0
            ? null
            : index.Resolved.ToDictionary(pair => Key(pair.Key), pair => Key(pair.Value), StringComparer.Ordinal);
        return CommandOutcome<DeclaredReadingChanges>.Success(
            new DeclaredReadingChanges(Map(_lost), Map(_changed), Map(_doubled),
                // Spellings of one word join their ids, and a bare line under any of them expects the whole word.
                _lost.GroupBy(key => Key(mapped[key]), StringComparer.Ordinal)
                    .Where(word => word.All(_lostIds.ContainsKey))
                    .ToDictionary(word => word.Key,
                        word => word.SelectMany(key => _lostIds[key]).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal),
                scriptToDefault));
    }

    /// <summary>The key a word is matched by: its NFD form, so a precomposed and a decomposed spelling are one word.</summary>
    public static string Key(string word) => word.Normalize(NormalizationForm.FormD);

    /// <summary>The cause and reason lines of an <c>--expect-lost-reading</c> file, or why it cannot be read.</summary>
    public static (IReadOnlyList<string>? Lines, string? Problem) ReadLostReadings(string path)
    {
        if (!File.Exists(path)) return (null, "--expect-lost-reading names a file that exists.");
        // The whole file is judged, so an error names the line as an editor numbers it.
        var written = File.ReadAllLines(path);
        var parsed = LostReadingCauses.Parse(written);
        if (parsed.Error is { } error) return (null, error);
        return (parsed.Lines.Select(item => item.What + "\t" + item.Reason).ToArray(), null);
    }

    /// <summary>The words of a word-list file (<c>--expect-loss</c>, <c>--expect-changed</c>, <c>--expect-capped</c>, <c>--expect-gain</c>); an empty file declares nothing.</summary>
    public static CommandOutcome<IReadOnlyList<string>> ReadWordList(string? file) => WordListFile.ResolveExpectation(file);

    /// <summary>The lines of an <c>--expect-gold-doubled</c> file (<c>word</c> TAB <c>reason</c>), or the message of what is wrong with it.</summary>
    public static (IReadOnlyList<string>? Lines, string? Problem) ReadGoldDoubled(string? file) =>
        ReadReasoned(file, "--expect-gold-doubled");

    /// <summary>The lines of an <c>--expect-open</c> file, in the same form, or the message of what is wrong with it.</summary>
    public static (IReadOnlyList<string>? Lines, string? Problem) ReadOpen(string? file) => ReadReasoned(file, "--expect-open");

    private static (IReadOnlyList<string>? Lines, string? Problem) ReadReasoned(string? file, string flag)
    {
        if (file is null or "true" or "" || !File.Exists(file))
            return (null, flag + " names a file of word<TAB>reason lines that exists.");
        var lines = File.ReadAllLines(file);
        var parsed = CompetingParse.ParseWaivers(lines, flag);
        return parsed.Error is { } problem ? (null, problem)
            : (parsed.Waivers.Select(item => item.Word + "\t" + item.Reason).ToArray(), null);
    }

    /// <summary>Reads the three files; each is optional. The refusal message names the flag whose file is wrong.</summary>
    public static (DeclaredReadingChanges? Declared, string? Problem, Refusal? Refusal) Read(
        string? lossFile, string? changedFile, string? goldDoubledFile, string? projectPath = null)
    {
        IReadOnlyList<string> losses = [], changed = [], doubled = [];
        var lostIds = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (lossFile is not null)
        {
            var lines = WordListFile.ResolveLossDeclarations(lossFile, projectPath);
            if (!lines.Succeeded) return (null, null, lines.Refusal);
            losses = lines.Value!.Select(line => line.Word).ToArray();
            // A bare line expects the whole word, whatever ids other lines name for it.
            foreach (var word in lines.Value!.GroupBy(line => Key(line.Word), StringComparer.Ordinal))
                if (word.All(line => line.AnalysisId is not null))
                    lostIds[word.Key] = word.Select(line => line.AnalysisId!).ToHashSet(StringComparer.Ordinal);
        }
        if (changedFile is not null)
        {
            var read = ReadWordList(changedFile);
            if (!read.Succeeded) return (null, null, read.Refusal);
            changed = read.Value!;
        }
        if (goldDoubledFile is not null)
        {
            var (lines, problem) = ReadGoldDoubled(goldDoubledFile);
            if (lines is null) return (null, problem, null);
            doubled = [.. CompetingParse.ParseWaivers(lines).Waivers.Select(waiver => waiver.Word)];
        }
        return (new DeclaredReadingChanges(losses, changed, doubled, lostIds), null, null);
    }

    /// <summary>Whether a kind changes a parsed word's readings short of losing or doubling it.</summary>
    private static bool IsChanged(string kind) => kind is BaselineSet.ReadingsChanged or BaselineSet.MoreReadings or BaselineSet.FewerReadings
        or BaselineSet.MsaRetarget or BaselineSet.FeaturesChanged;

    /// <summary>
    /// The <c>expectations</c> block for the rows of a whole read: per class that needs declaring (<c>lost</c>, <c>changed</c> meaning any other change to a word that parsed before, <c>doubled</c>) how many words changed, how many are declared,
    /// the declared words that did not change, and the first <see cref="Listed"/> undeclared words with their tokens. <c>met</c> is true when none is undeclared.
    /// </summary>
    /// <param name="rows">Each word's spelling, its tokens and its <see cref="BaselineSet"/> change kind.</param>
    /// <param name="lostReadings">A lost word's <see cref="BaselineCell.LostIdentities"/>, by its spelling.</param>
    public JsonObject Judge(IEnumerable<(string Form, long Tokens, string Kind)> rows,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? lostReadings = null)
    {
        // A row from a script-written word list matches declarations keyed by its default spelling.
        string Canonical(string word)
        {
            var key = Key(word);
            return _scriptToDefault is not null && _scriptToDefault.TryGetValue(key, out var target) ? target : key;
        }
        // A word named only by analysis ids is expected when they name every reading it lost.
        bool Expected(string name, HashSet<string> declared, string form) => declared.Contains(Canonical(form)) &&
            (name != "lost" || !_lostIds.TryGetValue(Canonical(form), out var named) ||
             lostReadings?.TryGetValue(form, out var lost) == true && lost!.All(named.Contains));
        var classes = new (string Name, Func<string, bool> Is, HashSet<string> Declared)[]
        {
            ("lost", kind => kind == BaselineSet.Lost, _lost),
            ("changed", IsChanged, _changed),
            ("doubled", kind => kind == BaselineSet.Doubled, _doubled),
        };
        var seen = new Dictionary<string, List<(string Form, long Tokens, string Kind)>>(StringComparer.Ordinal);
        foreach (var name in classes.Select(item => item.Name)) seen[name] = [];
        long unjudged = 0, gained = 0, notParsed = 0;
        foreach (var row in rows)
        {
            var matched = false;
            foreach (var (name, isClass, _) in classes)
                if (isClass(row.Kind)) { seen[name].Add(row); matched = true; }
            if (matched) continue;
            if (row.Kind == BaselineSet.NotParsed) { unjudged++; notParsed++; }
            else if (row.Kind is BaselineSet.Unknown or BaselineSet.Unpaired) unjudged++;
            else if (row.Kind == BaselineSet.Gained) gained++;
        }
        var block = new JsonObject();
        var undeclared = new List<(string Form, long Tokens, string Kind)>();
        long undeclaredCount = 0;
        foreach (var (name, _, declared) in classes)
        {
            var changedWords = seen[name];
            var changedKeys = changedWords.Select(row => Canonical(row.Form)).ToHashSet(StringComparer.Ordinal);
            var loose = changedWords.Where(row => !Expected(name, declared, row.Form)).ToList();
            var unchanged = declared.Where(key => !changedKeys.Contains(key)).Order(StringComparer.Ordinal).ToList();
            undeclaredCount += loose.Count;
            undeclared.AddRange(loose.Select(row => (row.Form, row.Tokens, row.Kind)));
            block[name] = new JsonObject
            {
                ["words"] = changedWords.Count,
                ["declared"] = changedWords.Count - loose.Count,
                ["undeclared"] = loose.Count,
                ["declaredUnchanged"] = unchanged.Count,
                ["declaredUnchangedWords"] = new JsonArray([.. unchanged.Take(Listed).Select(word => (JsonNode)word)]),
            };
        }
        block["undeclaredWords"] = new JsonArray([.. undeclared.OrderByDescending(row => row.Tokens).ThenBy(row => row.Form, StringComparer.Ordinal).Take(Listed)
            .Select(row => (JsonNode)new JsonObject { ["form"] = row.Form, ["tokens"] = row.Tokens, ["changeKind"] = row.Kind })]);
        block["undeclared"] = undeclaredCount;
        block["unjudged"] = unjudged;
        if (notParsed > 0)
        {
            block["notParsed"] = notParsed;
            block["partial"] = "counts cover parsed words only";
        }
        block["gained"] = gained;
        block["met"] = undeclaredCount == 0 && notParsed == 0;
        return block;
    }
}
