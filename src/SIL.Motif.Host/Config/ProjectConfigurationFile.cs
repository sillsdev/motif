using System.Text;
using System.Globalization;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Host.Config;

/// <summary>A project's <c>.motif.toml</c> is present and cannot be resolved into a configuration.</summary>
/// <remarks>
/// This is a file a human edits by hand, so the message is most of its usability: every throw site below
/// names the source path and the one-based line at fault, and never invents a value for what it could not
/// read. Raised for a syntax error, an unrecognised table, and a key the schema does not declare — a
/// silently-ignored key would let a misspelled policy pass as if it had taken effect.
/// </remarks>
public sealed class ProjectConfigurationException : Exception
{
    public ProjectConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Parses and renders the small TOML subset <c>&lt;project&gt;.motif.toml</c> needs: fixed tables
/// (<c>[regression]</c>, <c>[agents]</c>) and an array (<c>[[scope]]</c>), each with a closed set
/// of keys. No nested tables, dotted keys, or multiline strings — the file this project writes never needs
/// them, and a hand-rolled reader can refuse an unknown key exactly, which is the one requirement a general
/// TOML library's forgiving-by-design parsing would fight rather than help with.
/// </summary>
public static class ProjectConfigurationFile
{
    private const string RegressionTable = "regression";
    private const string GateTable = "gate";
    private const string GainGateTable = "gain-gate";
    private const string ParsimonyTable = "parsimony";
    private const string ScopeTable = "scope";
    private const string ReviewTable = "review-word-set";
    private const string ParserTable = "parser";
    private const string CorpusTable = "corpus";
    private const string AlertsTable = "alerts";
    private const string AgentsTable = "agents";
    private const string TrialTable = "trial";
    private const string RetentionTable = "retention";

    private static readonly HashSet<string> RegressionKeys = new(StringComparer.Ordinal) { "gate" };
    private static readonly HashSet<string> GainGateKeys = new(StringComparer.Ordinal) { "mode", "min-attested-per-object" };
    private static readonly HashSet<string> ParsimonyKeys = new(StringComparer.Ordinal) { "block-on", "fold" };
    private static readonly HashSet<string> ParserKeys = new(StringComparer.Ordinal) { "work-limit", "second-pass-work-limit", "affected-budget-ms", "max-words", "refuse-listed-stem-guesses" };
    private static readonly HashSet<string> AgentsKeys = new(StringComparer.Ordinal) { "may-remove-unknown-author" };
    private static readonly HashSet<string> AlertsKeys = new(StringComparer.Ordinal) { "doubled-slop" };

    private static readonly HashSet<string> ScopeKeys = new(StringComparer.Ordinal)
        { "name", "query", "assessor", "collect", "per-word-limit-ms", "per-word-parser-work-limit", "per-word-step-limit" };

    /// <summary>
    /// Resolves TOML text into a fully-defaulted configuration. Malformed input, an unrecognised table, or
    /// an undeclared key raises <see cref="ProjectConfigurationException"/> naming the one-based line.
    /// </summary>
    public static ProjectConfiguration Parse(string text, string path)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(path);

        bool? gate = null;
        GainGateMode? gateMode = null;
        double? gateMinimum = null;
        List<string>? blockOn = null;
        List<string>? fold = null;
        List<string>? gateSets = null;
        ParserWorkLimit? projectWorkLimit = null;
        ParserWorkLimit? secondPassWorkLimit = null;
        int? affectedBudgetMs = null;
        MaxWordsLimit? maxWords = null;
        double? doubledSlop = null;
        bool? mayRemoveUnknownAuthor = null;
        bool? refuseListedStemGuesses = null;
        int? trialCanary = null;
        int? retentionBackups = null;
        var declaredGate = false;
        var scopes = new List<AssessmentScopeConfiguration>();
        var reviewSets = new List<ReviewWordSetConfiguration>();
        var review = new Dictionary<string, string>(StringComparer.Ordinal);
        var reviewLine = 0;
        var reviewRoleLine = 0;
        string? section = null;
        var inScope = false;
        ScopeBuilder current = new();

        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var lineNumber = index + 1;
            var trimmed = StripComment(lines[index]).Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed.StartsWith("[[", StringComparison.Ordinal))
            {
                FlushScope(scopes, ref current, ref inScope, path, lineNumber);
                FlushReview(reviewSets, review, ref reviewLine, reviewRoleLine, path);
                var name = HeaderName(trimmed, "[[", "]]", path, lineNumber);
                if (name != ScopeTable && name != ReviewTable)
                    throw Malformed(path, lineNumber, $"unknown table '[[{name}]]'");
                inScope = name == ScopeTable;
                if (name == ReviewTable) reviewLine = lineNumber;
                section = name;
                continue;
            }

            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                FlushScope(scopes, ref current, ref inScope, path, lineNumber);
                FlushReview(reviewSets, review, ref reviewLine, reviewRoleLine, path);
                var name = HeaderName(trimmed, "[", "]", path, lineNumber);
                if (name == ScopeTable)
                    throw Malformed(path, lineNumber, "'scope' must be declared as '[[scope]]', not '[scope]'");
                if (name == CorpusTable)
                    throw Malformed(path, lineNumber, "the [corpus] table is gone; register each corpus as a Source with: motif source add <id> --kind corpus --path <folder> (or --kind word-list|non-word)");
                if (name != ParserTable && name != AlertsTable && name != TrialTable && name != RetentionTable && name != RegressionTable && name != GainGateTable && name != ParsimonyTable && name != GateTable && name != AgentsTable)
                    throw Malformed(path, lineNumber, $"unknown table '[{name}]'");
                if (name == GateTable)
                {
                    if (declaredGate) throw Malformed(path, lineNumber, "duplicate [gate] table");
                    declaredGate = true;
                }
                section = name;
                continue;
            }

            var equals = trimmed.IndexOf('=');
            if (equals <= 0)
                throw Malformed(path, lineNumber, "expected 'key = value'");
            var key = trimmed[..equals].Trim();
            var rawValue = trimmed[(equals + 1)..].Trim();
            if (key.Length == 0 || rawValue.Length == 0)
                throw Malformed(path, lineNumber, "expected 'key = value'");

            switch (section)
            {
                case null:
                    throw Malformed(path, lineNumber, $"key '{key}' is not inside any table");
                case RegressionTable:
                    if (!RegressionKeys.Contains(key)) throw UnknownKey(path, lineNumber, key, "[regression]");
                    gate = ParseBool(path, lineNumber, key, rawValue);
                    break;
                case ParserTable:
                    if (!ParserKeys.Contains(key)) throw UnknownKey(path, lineNumber, key, "[parser]");
                    if (key == "refuse-listed-stem-guesses")
                    {
                        if (refuseListedStemGuesses is not null) throw Malformed(path, lineNumber, $"duplicate key '{key}'");
                        refuseListedStemGuesses = ParseBool(path, lineNumber, key, rawValue);
                        break;
                    }
                    if ((key switch { "work-limit" => projectWorkLimit is not null, "affected-budget-ms" => affectedBudgetMs is not null, "max-words" => maxWords is not null, _ => secondPassWorkLimit is not null }))
                        throw Malformed(path, lineNumber, $"duplicate key '{key}'");
                    if (key == "affected-budget-ms")
                    {
                        affectedBudgetMs = ParsePositiveInteger(path, lineNumber, key, rawValue);
                        if (affectedBudgetMs > ProjectConfiguration.AffectedBudgetMaximumMs)
                            throw Malformed(path, lineNumber, $"'{key}' must be at most {ProjectConfiguration.AffectedBudgetMaximumMs} (24 hours), found '{rawValue}'");
                    }
                    else if (key == "max-words") maxWords = ParseMaxWords(path, lineNumber, key, rawValue);
                    else if (key == "work-limit") projectWorkLimit = ParseParserWorkLimit(path, lineNumber, key, rawValue);
                    else secondPassWorkLimit = ParseParserWorkLimit(path, lineNumber, key, rawValue);
                    break;
                case AgentsTable:
                    if (!AgentsKeys.Contains(key)) throw UnknownKey(path, lineNumber, key, "[agents]");
                    if (mayRemoveUnknownAuthor is not null) throw Malformed(path, lineNumber, $"duplicate key '{key}'");
                    mayRemoveUnknownAuthor = ParseBool(path, lineNumber, key, rawValue);
                    break;
                case AlertsTable:
                    if (!AlertsKeys.Contains(key)) throw UnknownKey(path, lineNumber, key, "[alerts]");
                    doubledSlop = ParseShare(path, lineNumber, key, rawValue);
                    break;
                case TrialTable:
                    if (key != "canary") throw UnknownKey(path, lineNumber, key, "[trial]");
                    if (trialCanary is not null) throw Malformed(path, lineNumber, $"duplicate key '{key}'");
                    trialCanary = ParseNonNegativeInteger(path, lineNumber, key, rawValue);
                    break;
                case RetentionTable:
                    if (key != "backups") throw UnknownKey(path, lineNumber, key, "[retention]");
                    if (retentionBackups is not null) throw Malformed(path, lineNumber, $"duplicate key '{key}'");
                    retentionBackups = ParseNonNegativeInteger(path, lineNumber, key, rawValue);
                    if (retentionBackups < 1) throw Malformed(path, lineNumber, "'backups' must be 1 or more");
                    break;
                case GateTable:
                    if (key != "word-sets") throw UnknownKey(path, lineNumber, key, "[gate]");
                    if (gateSets is not null) throw Malformed(path, lineNumber, "duplicate word-sets key");
                    gateSets = ParseStringArray(path, lineNumber, key, rawValue);
                    break;
                case GainGateTable:
                    if (!GainGateKeys.Contains(key)) throw UnknownKey(path, lineNumber, key, "[gain-gate]");
                    if (key == "mode") gateMode = ParseGateMode(path, lineNumber, key, rawValue);
                    else gateMinimum = ParsePositiveNumber(path, lineNumber, key, rawValue);
                    break;
                case ParsimonyTable:
                    if (!ParsimonyKeys.Contains(key)) throw UnknownKey(path, lineNumber, key, "[parsimony]");
                    if (key == "fold")
                    {
                        fold = ParseStringArray(path, lineNumber, key, rawValue);
                        foreach (var rule in fold.Where(rule => !FoldRule.TryParse(rule, out _)))
                            throw Malformed(path, lineNumber, $"'{rule}' is not a fold rule; write it as from>to, such as iy>y");
                        break;
                    }
                    blockOn = ParseStringArray(path, lineNumber, key, rawValue);
                    foreach (var id in blockOn.Where(id => !BlockingPolicy.BlockCapable.Contains(id)))
                        throw Malformed(path, lineNumber,
                            $"'{id}' cannot block; remove it from block-on under [parsimony]. " +
                            $"block-on accepts {string.Join(", ", BlockingPolicy.BlockCapable)}");
                    break;
                case ReviewTable:
                    if (key is not ("id" or "name" or "role" or "selection" or "manifest"))
                        throw UnknownKey(path, lineNumber, key, "[[review-word-set]]");
                    if (!review.TryAdd(key, ParseString(path, lineNumber, key, rawValue)))
                        throw Malformed(path, lineNumber, $"duplicate key '{key}'");
                    if (key == "role") reviewRoleLine = lineNumber;
                    break;
                case ScopeTable:
                    if (key == "engine")
                        throw Malformed(path, lineNumber,
                            "obsolete key 'engine'; remove it from this configuration or delete the file to recreate defaults");
                    if (!ScopeKeys.Contains(key)) throw UnknownKey(path, lineNumber, key, "[[scope]]");
                    current.Set(key, rawValue, path, lineNumber);
                    break;
            }
        }
        FlushScope(scopes, ref current, ref inScope, path, lines.Length + 1);
        FlushReview(reviewSets, review, ref reviewLine, reviewRoleLine, path);

        if (scopes.Count == 0) scopes.Add(AssessmentScopeConfiguration.Default());
        // A scope that names no limit of its own takes the project's, so a single setting reaches every scope.
        if (projectWorkLimit is not null)
            for (var i = 0; i < scopes.Count; i++)
                if (!scopes[i].DeclaresParserWorkLimit) scopes[i] = scopes[i].WithParserWorkLimit(projectWorkLimit);
        var duplicate = scopes.GroupBy(s => s.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new ProjectConfigurationException(
                $"{Path.GetFileName(path)}: scope name '{duplicate.Key}' is declared more than once.");

        if (declaredGate && (gateSets is null || gateSets.Count == 0 ||
            gateSets.Distinct(StringComparer.Ordinal).Count() != gateSets.Count ||
            gateSets.Except(reviewSets.Select(set => set.Id), StringComparer.Ordinal).Any()))
            throw Malformed(path, lines.Length, "[gate] word-sets requires distinct declared review word set IDs");
        return new ProjectConfiguration(scopes, gate ?? true, reviewSets,
            new GainGatePolicy(gateMode ?? GainGatePolicy.Default.Mode,
                gateMinimum ?? GainGatePolicy.Default.MinAttestedPerObject),
            blockOn, fold, gateSets) { ParserWorkLimit = projectWorkLimit, SecondPassWorkLimit = secondPassWorkLimit, AffectedBudgetMs = affectedBudgetMs,
            MaxWords = maxWords, RefuseListedStemGuesses = refuseListedStemGuesses ?? false,
            DoubledSlop = doubledSlop ?? ProjectConfiguration.DefaultDoubledSlop,
            MayRemoveUnknownAuthor = mayRemoveUnknownAuthor ?? false, TrialCanary = trialCanary ?? ProjectConfiguration.DefaultTrialCanary,
            RetentionBackups = retentionBackups ?? ProjectConfiguration.DefaultRetentionBackups };
    }

    /// <summary>Renders a resolved configuration back to the same TOML shape <see cref="Parse"/> reads.</summary>
    public static string Render(ProjectConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var sb = new StringBuilder();
        sb.AppendLine($"[{RegressionTable}]");
        sb.AppendLine($"gate = {Bool(configuration.GateOnRegression)}");
        sb.AppendLine();

        if (configuration.ParserWorkLimit is not null || configuration.SecondPassWorkLimit is not null || configuration.AffectedBudgetMs is not null || configuration.MaxWords is not null ||
            configuration.RefuseListedStemGuesses)
        {
            sb.AppendLine();
            sb.AppendLine($"[{ParserTable}]");
            if (configuration.ParserWorkLimit is { } projectLimit) sb.AppendLine($"work-limit = {projectLimit.ToArgument()}");
            if (configuration.SecondPassWorkLimit is { } secondPassLimit)
                sb.AppendLine($"second-pass-work-limit = {secondPassLimit.ToArgument()}");
            if (configuration.AffectedBudgetMs is { } affectedBudget)
                sb.AppendLine($"affected-budget-ms = {affectedBudget.ToString(CultureInfo.InvariantCulture)}");
            if (configuration.MaxWords is { } configuredMaxWords)
                sb.AppendLine($"max-words = {configuredMaxWords.ToArgument()}");
            if (configuration.RefuseListedStemGuesses) sb.AppendLine($"refuse-listed-stem-guesses = {Bool(true)}");
        }

        if (configuration.DoubledSlop != ProjectConfiguration.DefaultDoubledSlop)
        {
            sb.AppendLine();
            sb.AppendLine($"[{AlertsTable}]");
            sb.AppendLine($"doubled-slop = {configuration.DoubledSlop.ToString("R", CultureInfo.InvariantCulture)}");
        }

        if (configuration.MayRemoveUnknownAuthor)
        {
            sb.AppendLine();
            sb.AppendLine($"[{AgentsTable}]");
            sb.AppendLine("may-remove-unknown-author = true");
        }

        if (configuration.TrialCanary != ProjectConfiguration.DefaultTrialCanary)
        {
            sb.AppendLine();
            sb.AppendLine($"[{TrialTable}]");
            sb.AppendLine($"canary = {configuration.TrialCanary.ToString(CultureInfo.InvariantCulture)}");
        }

        if (configuration.RetentionBackups != ProjectConfiguration.DefaultRetentionBackups)
        {
            sb.AppendLine();
            sb.AppendLine($"[{RetentionTable}]");
            sb.AppendLine($"backups = {configuration.RetentionBackups.ToString(CultureInfo.InvariantCulture)}");
        }

        if (configuration.GateWordSets is { } gateSets)
        {
            sb.AppendLine();
            sb.AppendLine($"[{GateTable}]");
            sb.AppendLine($"word-sets = [{string.Join(", ", gateSets.Select(Quote))}]");
        }

        if (configuration.GainGate != GainGatePolicy.Default)
        {
            sb.AppendLine();
            sb.AppendLine($"[{GainGateTable}]");
            sb.AppendLine($"mode = {Quote(configuration.GainGate.Mode.ToString().ToLowerInvariant())}");
            sb.AppendLine("min-attested-per-object = " +
                configuration.GainGate.MinAttestedPerObject.ToString("R", CultureInfo.InvariantCulture));
        }

        if (configuration.ParsimonyBlockOn.Count > 0 || configuration.ParsimonyFold.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"[{ParsimonyTable}]");
            if (configuration.ParsimonyBlockOn.Count > 0)
                sb.AppendLine($"block-on = [{string.Join(", ", configuration.ParsimonyBlockOn.Select(Quote))}]");
            if (configuration.ParsimonyFold.Count > 0)
                sb.AppendLine($"fold = [{string.Join(", ", configuration.ParsimonyFold.Select(Quote))}]");
        }

        foreach (var scope in configuration.Scopes)
        {
            sb.AppendLine();
            sb.AppendLine($"[[{ScopeTable}]]");
            sb.AppendLine($"name = {Quote(scope.Name)}");
            sb.AppendLine($"query = {Quote(scope.Query)}");
            sb.AppendLine($"assessor = {Quote(scope.Assessor)}");
            sb.AppendLine($"collect = [{string.Join(", ", scope.Collect.Select(Quote))}]");
            sb.AppendLine($"per-word-limit-ms = {(long)scope.PerWordLimit.TotalMilliseconds}");
            sb.AppendLine($"per-word-parser-work-limit = {scope.PerWordParserWorkLimit.ToArgument()}");
        }
        foreach (var set in configuration.ReviewWordSets)
        {
            sb.AppendLine();
            sb.AppendLine($"[[{ReviewTable}]]");
            sb.AppendLine($"id = {Quote(set.Id)}");
            sb.AppendLine($"name = {Quote(set.Name)}");
            sb.AppendLine($"role = {Quote(set.Role)}");
            sb.AppendLine(set.Selection is not null
                ? $"selection = {Quote(set.Selection)}" : $"manifest = {Quote(set.Manifest!)}");
        }
        return sb.ToString();
    }

    private static void FlushReview(List<ReviewWordSetConfiguration> sets,
        Dictionary<string, string> values, ref int line, int roleLine, string path)
    {
        if (line == 0) return;
        try
        {
            string Required(string key) => values.TryGetValue(key, out var value) ? value :
                throw new ArgumentException($"missing '{key}'");
            values.TryGetValue("selection", out var selection);
            values.TryGetValue("manifest", out var manifest);
            var set = new ReviewWordSetConfiguration(Required("id"), Required("name"), Required("role"), selection, manifest);
            if (sets.Any(s => s.Id == set.Id)) throw new ArgumentException($"duplicate id '{set.Id}'");
            sets.Add(set);
        }
        catch (ArgumentException e) { throw Malformed(path, e.ParamName == "role" ? roleLine : line, e.Message); }
        values.Clear();
        line = 0;
    }

    private static void FlushScope(
        List<AssessmentScopeConfiguration> scopes, ref ScopeBuilder current, ref bool inScope,
        string path, int lineNumber)
    {
        if (!inScope) return;
        scopes.Add(current.Build(path, lineNumber));
        current = new ScopeBuilder();
        inScope = false;
    }

    private static string HeaderName(string trimmed, string open, string close, string path, int lineNumber)
    {
        if (!trimmed.EndsWith(close, StringComparison.Ordinal) || trimmed.Length < open.Length + close.Length)
            throw Malformed(path, lineNumber, $"expected a table header closed with '{close}'");
        return trimmed[open.Length..^close.Length].Trim();
    }

    /// One line at a time, quote-aware so a query string may contain '#' without truncating the value.
    private static string StripComment(string line)
    {
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\')) inQuotes = !inQuotes;
            else if (c == '#' && !inQuotes) return line[..i];
        }
        return line;
    }

    private static bool ParseBool(string path, int lineNumber, string key, string rawValue) => rawValue switch
    {
        "true" => true,
        "false" => false,
        _ => throw Malformed(path, lineNumber, $"'{key}' must be 'true' or 'false', found '{rawValue}'"),
    };

    private static string ParseString(string path, int lineNumber, string key, string rawValue)
    {
        if (rawValue.Length < 2 || rawValue[0] != '"' || rawValue[^1] != '"')
            throw Malformed(path, lineNumber, $"'{key}' must be a quoted string, found '{rawValue}'");
        return Unquote(rawValue);
    }

    private static List<string> ParseStringArray(string path, int lineNumber, string key, string rawValue)
    {
        if (rawValue.Length < 2 || rawValue[0] != '[' || rawValue[^1] != ']')
            throw Malformed(path, lineNumber, $"'{key}' must be an array of strings, found '{rawValue}'");
        var inner = rawValue[1..^1].Trim();
        if (inner.Length == 0) return new List<string>();

        var items = new List<string>();
        foreach (var rawItem in SplitTopLevel(inner))
        {
            var item = rawItem.Trim();
            if (item.Length == 0) continue;
            if (item.Length < 2 || item[0] != '"' || item[^1] != '"')
                throw Malformed(path, lineNumber, $"'{key}' entries must be quoted strings, found '{item}'");
            items.Add(Unquote(item));
        }
        return items;
    }

    private static IEnumerable<string> SplitTopLevel(string inner)
    {
        var start = 0;
        var inQuotes = false;
        for (var i = 0; i < inner.Length; i++)
        {
            var c = inner[i];
            if (c == '"' && (i == 0 || inner[i - 1] != '\\')) inQuotes = !inQuotes;
            else if (c == ',' && !inQuotes)
            {
                yield return inner[start..i];
                start = i + 1;
            }
        }
        yield return inner[start..];
    }

    private static string Unquote(string quoted) =>
        quoted[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");

    private static int ParsePositiveInteger(string path, int lineNumber, string key, string rawValue)
    {
        if (!int.TryParse(rawValue, out var value) || value <= 0)
            throw Malformed(path, lineNumber, $"'{key}' must be a positive whole number, found '{rawValue}'");
        return value;
    }

    private static GainGateMode ParseGateMode(string path, int lineNumber, string key, string rawValue) =>
        ParseString(path, lineNumber, key, rawValue) switch
        {
            "off" => GainGateMode.Off,
            "advisory" => GainGateMode.Advisory,
            "hold" => GainGateMode.Hold,
            var other => throw Malformed(path, lineNumber, $"'{key}' must be \"off\", \"advisory\" or \"hold\", found '{other}'"),
        };

    private static double ParsePositiveNumber(string path, int lineNumber, string key, string rawValue)
    {
        if (!double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !(value > 0) || double.IsInfinity(value))
            throw Malformed(path, lineNumber, $"'{key}' must be a positive number, found '{rawValue}'");
        return value;
    }

    private static int ParseNonNegativeInteger(string path, int lineNumber, string key, string rawValue)
    {
        if (!int.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw Malformed(path, lineNumber, $"'{key}' must be a whole number, 0 or more, found '{rawValue}'");
        return value;
    }

    private static double ParseShare(string path, int lineNumber, string key, string rawValue)
    {
        if (!double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !(value >= 0 && value <= 1))
            throw Malformed(path, lineNumber, $"'{key}' must be a share from 0 to 1, found '{rawValue}'");
        return value;
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static MaxWordsLimit ParseMaxWords(string path, int lineNumber, string key, string rawValue)
    {
        var candidate = rawValue.Length >= 2 && rawValue[0] == '"' && rawValue[^1] == '"' ? rawValue[1..^1] : rawValue;
        if (StringComparer.OrdinalIgnoreCase.Equals(candidate, "all")) return MaxWordsLimit.All;
        if (rawValue.Length >= 2 && rawValue[0] == '"')
            throw Malformed(path, lineNumber, $"'{key}' must be a positive whole number or \"all\", found '{rawValue}'");
        try { return MaxWordsLimit.Parse(candidate); }
        catch (FormatException)
        {
            throw Malformed(path, lineNumber, $"'{key}' must be a positive whole number or 'all', found '{rawValue}'");
        }
    }

    private static ParserWorkLimit ParseParserWorkLimit(string path, int lineNumber, string key, string rawValue)
    {
        try { return ParserWorkLimit.Parse(rawValue); }
        catch (FormatException)
        {
            throw Malformed(path, lineNumber, $"'{key}' must be a positive whole number or 'unbounded', found '{rawValue}'");
        }
    }

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static ProjectConfigurationException Malformed(string path, int lineNumber, string reason) =>
        new($"{Path.GetFileName(path)}, line {lineNumber}: {reason}.");

    private static ProjectConfigurationException UnknownKey(string path, int lineNumber, string key, string table) =>
        new($"{Path.GetFileName(path)}, line {lineNumber}: unknown key '{key}' in {table}.");

    /// Accumulates one <c>[[scope]]</c> table's raw keys until the next header flushes it into a value.
    private sealed class ScopeBuilder
    {
        private string? _name;
        private string? _query;
        private string? _assessor;
        private List<string>? _collect;
        private int? _perWordLimitMs;
        private ParserWorkLimit? _perWordParserWorkLimit;

        public void Set(string key, string rawValue, string path, int lineNumber)
        {
            switch (key)
            {
                case "name": _name = ParseString(path, lineNumber, key, rawValue); break;
                case "query": _query = ParseString(path, lineNumber, key, rawValue); break;
                case "assessor": _assessor = ParseString(path, lineNumber, key, rawValue); break;
                case "collect": _collect = ParseStringArray(path, lineNumber, key, rawValue); break;
                case "per-word-limit-ms": _perWordLimitMs = ParsePositiveInteger(path, lineNumber, key, rawValue); break;
                case "per-word-parser-work-limit":
                    _perWordParserWorkLimit = ParseParserWorkLimit(path, lineNumber, key, rawValue);
                    break;
                // The key written before the limit counted parser work; its value counts analysis attempts.
                case "per-word-step-limit":
                    _perWordParserWorkLimit = ParseParserWorkLimit(path, lineNumber, key, rawValue) is { Work: { } attempts }
                        ? ParserWorkLimit.FromAttempts(attempts)
                          ?? throw Malformed(path, lineNumber, $"'{key}' is too large, found '{rawValue}'")
                        : ParserWorkLimit.Unbounded;
                    break;
            }
        }

        public AssessmentScopeConfiguration Build(string path, int lineNumber)
        {
            if (_name is null)
                throw new ProjectConfigurationException($"{Path.GetFileName(path)}: a '[[scope]]' table must declare 'name'.");
            return new AssessmentScopeConfiguration(
                _name,
                _query ?? AssessmentScopeConfiguration.DefaultQueryText,
                _assessor ?? AssessmentScopeConfiguration.DefaultAssessorName,
                (IReadOnlyList<string>?)_collect ?? Array.Empty<string>(),
                _perWordLimitMs is { } ms
                    ? TimeSpan.FromMilliseconds(ms)
                    : AssessmentScopeConfiguration.DefaultPerWordLimit,
                _perWordParserWorkLimit);
        }
    }
}
