using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>Reads a Guide block's <c>motif query words</c> run line into the request the read-only evaluator runs.</summary>
public static class CorpusRunLine
{
    /// <summary>The word that starts a corpus line after <c>motif query</c>.</summary>
    public const string Words = "words";

    private static readonly HashSet<string> Switches = new(StringComparer.Ordinal) { "fold-case", "json" };

    private static readonly string[] ValueFlags =
        ["corpus", "where", "at", "vs", "limit", "group-by", "sum", "sample", "seed", "twin", "project"];

    private static readonly string[] WriteFlags = ["write-words", "with-counts", "force", "out", "format"];

    private static readonly string[] NotShownFlags = ["query-json", "approved"];

    /// <summary>Whether the tokens after <c>motif query</c> start a <c>words</c> line.</summary>
    public static bool IsCorpusLine(IReadOnlyList<string> arguments) => arguments is ["words", ..];

    /// <summary>Whether the tokens after <c>motif query</c> are the retired <c>corpus forms</c> verb.</summary>
    public static bool IsRetiredLine(IReadOnlyList<string> arguments) => arguments is ["corpus", "forms", ..];

    /// <summary>The refusal text for the retired verb, shared by the command line and the Guide.</summary>
    public const string RetiredMessage =
        "motif query corpus forms is gone as of this release. Write motif query words --in corpus:<paths> " +
        "[--where '<expression>'] [--group <columns>] [--at <state>]; --group-by cause is " +
        "--where 'readings > 1' --group cause,cause.detail, --count-by morph-seq is --where 'readings > 0' --group morph-seq, and " +
        "--by-morph is --where 'realizes(<morpheme>, attested)' --group realizes " +
        "(docs/corpus-forms-to-words.md has the flag table, and " +
        "dotnet run tools/CorpusFormsRewrite/rewrite-corpus-forms-calls.cs rewrites a script).";

    /// <summary>The command that replaces the retired verb.</summary>
    public const string RetiredNext = "motif query words --in corpus:<paths> --where '<expression>'";

    /// <summary>The structured refusal for a line that still says <c>query corpus forms</c>.</summary>
    public static Refusal Retired() => new(RefusalCodes.GuideQueryRunInvalid, FailureReason.InvalidArgument, RetiredMessage,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["verb"] = "query corpus forms", ["next"] = RetiredNext });

    private static readonly HashSet<string> WordsSwitches = new(StringComparer.Ordinal) { "fold-case" };

    private static readonly string[] WordsValueFlags = ["in", "where", "group", "at", "vs", "sample", "limit", "twin", "project"];

    /// <summary>Parses the tokens after <c>motif query words</c>; a flag that writes or that a block cannot show is refused.</summary>
    public static bool TryParseWords(IReadOnlyList<string> arguments, [NotNullWhen(true)] out CorpusFormsRequest? request, [NotNullWhen(false)] out Refusal? refusal)
    {
        request = null;
        var mapped = new List<string>();
        var sawIn = false;
        for (var i = 0; i < arguments.Count; i++)
        {
            var token = arguments[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                refusal = Invalid("A corpus run line is: motif query words --in corpus:<paths> [--where '<expression>'] [more flags].", "positionals");
                return false;
            }
            var name = token[2..];
            if (WriteFlags.Contains(name) || name is "select")
            {
                refusal = new Refusal(RefusalCodes.GuideQueryRunNotReadOnly, FailureReason.Refused,
                    $"A Guide block only reads; --{name} writes a file or shapes a file, so a block cannot use it. Run it from the command line instead.", Facts(name));
                return false;
            }
            if (WordsSwitches.Contains(name)) { mapped.Add("--fold-case"); continue; }
            if (!WordsValueFlags.Contains(name))
            {
                refusal = Invalid($"A corpus run line does not take --{name}.", name);
                return false;
            }
            if (i + 1 >= arguments.Count || arguments[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                refusal = Invalid($"--{name} needs a value.", name);
                return false;
            }
            var value = arguments[++i];
            switch (name)
            {
                case "in":
                    if (!value.StartsWith("corpus:", StringComparison.Ordinal))
                    {
                        refusal = Invalid($"A Guide block reads a corpus: --in corpus:<paths>, not --in {value}.", "in");
                        return false;
                    }
                    if (sawIn)
                    {
                        refusal = Invalid("A Guide block gives --in once; separate the paths with commas: --in corpus:a,b.", "in");
                        return false;
                    }
                    sawIn = true;
                    mapped.AddRange(["--corpus", value["corpus:".Length..]]);
                    break;
                case "where":
                    mapped.AddRange(["--where", Subjects.WordsAnswer.EngineWhere(value)]);
                    break;
                case "group" when value.Split(',').Any(column => column.Trim().StartsWith("suffix:", StringComparison.Ordinal)):
                    refusal = Invalid("--group suffix:<pattern> is not a column of words; group by a column query words lists.", "group");
                    return false;
                case "group":
                    mapped.AddRange(["--group-by", string.Join(",", value.Split(',').Select(column => Subjects.WordsAnswer.EngineColumn(column.Trim())))]);
                    break;
                case "sample":
                    var parts = value.Split(':', 2);
                    mapped.AddRange(["--sample", parts[0]]);
                    if (parts.Length == 2) mapped.AddRange(["--seed", parts[1]]);
                    break;
                case "vs" when value.StartsWith("approved:", StringComparison.Ordinal):
                    refusal = Invalid("A Guide block does not show a comparison with approved readings; use --vs <state>.", "vs");
                    return false;
                default:
                    mapped.AddRange([token, value]);
                    break;
            }
        }
        if (!sawIn)
        {
            refusal = Invalid("A corpus run line names its words with --in corpus:<paths>.", "in");
            return false;
        }
        mapped.Add("forms");
        return TryParse(mapped, out request, out refusal);
    }

    /// <summary>Parses the flags once <see cref="TryParseWords"/> has spelled them as the engine does.</summary>
    private static bool TryParse(IReadOnlyList<string> arguments, [NotNullWhen(true)] out CorpusFormsRequest? request, [NotNullWhen(false)] out Refusal? refusal)
    {
        request = null;
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        var twins = new List<string>();
        var corpora = new List<string>();
        var positionals = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            var token = arguments[i];
            if (!token.StartsWith("--", StringComparison.Ordinal)) { positionals.Add(token); continue; }
            var name = token[2..];
            if (WriteFlags.Contains(name))
            {
                refusal = new Refusal(RefusalCodes.GuideQueryRunNotReadOnly, FailureReason.Refused,
                    $"A Guide block only reads; --{name} writes a file, so a block cannot use it. Run it from the command line instead.", Facts(name));
                return false;
            }
            if (NotShownFlags.Contains(name))
            {
                refusal = new Refusal(RefusalCodes.GuideQueryRunInvalid, FailureReason.InvalidArgument,
                    $"A Guide block does not show the answer of --{name} yet; use a where, --group-by, --twin or --vs.", Facts(name));
                return false;
            }
            if (Switches.Contains(name)) { flags[name] = "true"; continue; }
            if (!ValueFlags.Contains(name))
            {
                refusal = Invalid($"A corpus run line does not take --{name}.", name);
                return false;
            }
            if (i + 1 >= arguments.Count || arguments[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                refusal = Invalid($"--{name} needs a value.", name);
                return false;
            }
            var value = arguments[++i];
            if (name == "twin") twins.Add(value);
            else if (name == "corpus") corpora.Add(value);
            else flags[name] = value;
        }
        string? where = flags.GetValueOrDefault("where");
        if (positionals is ["forms", "where", var text]) where = where is null ? text : null;
        else if (positionals is not ["forms"])
        {
            refusal = Invalid("A corpus run line is: motif query words --in corpus:<paths> [--where '<expression>'] [more flags].", "positionals");
            return false;
        }
        if (corpora.Count == 0)
        {
            refusal = Invalid("A corpus run line names its words with --in corpus:<paths>.", "in");
            return false;
        }
        if (positionals is ["forms", "where", _] && flags.ContainsKey("where"))
        {
            refusal = Invalid("Give the where once: after forms, or as --where.", "where");
            return false;
        }
        foreach (var stateFlag in new[] { "at", "vs" })
            if (flags.TryGetValue(stateFlag, out var stateText) && (stateText.StartsWith("draft:", StringComparison.Ordinal) || stateText.StartsWith("retire:", StringComparison.Ordinal)))
            {
                refusal = Invalid($"A Guide block reads a shared state; --{stateFlag} {stateText} reads a Draft or a retirement that only the project holds.", stateFlag);
                return false;
            }
        if (!TryNumber(flags, "limit", out var limit, out refusal) || !TryNumber(flags, "sample", out var sample, out refusal)) return false;
        long? seed = null;
        if (flags.TryGetValue("seed", out var rawSeed))
        {
            if (!long.TryParse(rawSeed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedSeed))
            {
                refusal = Invalid("--seed is a whole number.", "seed");
                return false;
            }
            seed = parsedSeed;
        }
        request = new CorpusFormsRequest(string.Join("\n", corpora), where, FoldCase: flags.ContainsKey("fold-case"), Limit: limit,
            ProjectPath: flags.GetValueOrDefault("project"), GroupBy: flags.GetValueOrDefault("group-by"), Sum: flags.GetValueOrDefault("sum"), Sample: sample, Seed: seed,
            Twin: twins.Count == 0 ? null : twins, At: flags.GetValueOrDefault("at"), Vs: flags.GetValueOrDefault("vs"));
        refusal = null;
        return true;
    }

    /// <summary>The request with every relative path resolved against <paramref name="baseDirectory"/>; absolute paths are kept.</summary>
    public static CorpusFormsRequest Resolve(CorpusFormsRequest request, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? One(string? path) => string.IsNullOrWhiteSpace(path) ? path : Path.GetFullPath(path, baseDirectory);
        var sources = request.CorpusPath!.Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(path => One(path)!);
        return request with
        {
            CorpusPath = string.Join("\n", sources), GrammarPath = One(request.GrammarPath),
            ProjectPath = One(request.ProjectPath), BaselineGrammarPath = One(request.BaselineGrammarPath), Approved = One(request.Approved),
            At = QueryState.MapFile(request.At, path => One(path)!), Vs = QueryState.MapFile(request.Vs, path => One(path)!),
        };
    }

    /// <summary>
    /// <see cref="Resolve"/> for a Guide, which is shared text: a path that is absolute or resolves outside <paramref name="baseDirectory"/>
    /// is refused, so a block can only read files inside the project's folder.
    /// </summary>
    /// <remarks><paramref name="splitAs"/> is the project the Guide is about, whose writing system splits a folder's words; null without one.</remarks>
    public static bool TryResolve(CorpusFormsRequest request, string baseDirectory, string? splitAs, [NotNullWhen(true)] out CorpusFormsRequest? resolved,
        [NotNullWhen(false)] out Refusal? refusal)
    {
        ArgumentNullException.ThrowIfNull(request);
        resolved = null;
        var root = Canonical(Path.GetFullPath(baseDirectory));
        if (root is null) { refusal = Invalid("The project folder could not be resolved.", "project"); return false; }
        var named = new List<(string Flag, string? Path)>();
        named.AddRange(request.CorpusPath!.Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(path => ("in", (string?)path)));
        named.Add(("grammar", request.GrammarPath));
        named.Add(("project", request.ProjectPath));
        named.Add(("at", QueryState.FilePathOf(request.At)));
        named.Add(("vs", QueryState.FilePathOf(request.Vs)));
        foreach (var (flag, path) in named)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (IsInsideFolder(path, root)) continue;
            refusal = new Refusal(RefusalCodes.GuideQueryRunPathOutsideProject, FailureReason.Refused,
                $"--{flag} {path} is outside the project's folder. A Guide query reads only files inside the project folder, by a relative path.", Facts(flag));
            return false;
        }
        resolved = Resolve(request, baseDirectory) with { SplitAs = splitAs };
        refusal = null;
        return true;
    }

    /// <summary>Whether the path stays in the folder after links resolve; a later link swap is not caught.</summary>
    private static bool IsInsideFolder(string path, string canonicalRoot)
    {
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') return false;
        if (path[0] is '/' or '\\' || Path.IsPathRooted(path)) return false;
        var full = Canonical(Path.Combine(canonicalRoot, path.Replace('\\', '/')));
        if (full is null) return false;
        var relative = Path.GetRelativePath(canonicalRoot, full);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private const int MaxLinkHops = 40;

    /// <summary>The path as realpath resolves it; null past <see cref="MaxLinkHops"/> links.</summary>
    private static string? Canonical(string absolutePath)
    {
        var current = Path.GetPathRoot(absolutePath) ?? "";
        var pending = new Stack<string>(Split(absolutePath[current.Length..]).Reverse());
        var hops = 0;
        while (pending.Count > 0)
        {
            var part = pending.Pop();
            if (part == ".") continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }
            var next = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            var target = info.LinkTarget;
            if (target is null) { current = next; continue; }
            if (++hops > MaxLinkHops) return null;
            if (Path.IsPathRooted(target))
            {
                current = Path.GetPathRoot(target) ?? "";
                target = target[current.Length..];
            }
            foreach (var step in Split(target).Reverse()) pending.Push(step);
        }
        return current;
    }

    private static string[] Split(string path) =>
        path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    private static bool TryNumber(Dictionary<string, string> flags, string name, out int? value, [NotNullWhen(false)] out Refusal? refusal)
    {
        value = null;
        refusal = null;
        if (!flags.TryGetValue(name, out var raw)) return true;
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) { value = parsed; return true; }
        refusal = Invalid($"--{name} is a whole number.", name);
        return false;
    }

    private static Refusal Invalid(string message, string flag) => new(RefusalCodes.GuideQueryRunInvalid, FailureReason.InvalidArgument, message, Facts(flag));

    private static Dictionary<string, string> Facts(string flag) => new(StringComparer.Ordinal) { ["flag"] = flag };
}
