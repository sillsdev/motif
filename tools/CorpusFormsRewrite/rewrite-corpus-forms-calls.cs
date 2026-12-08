using System.Text;
using System.Text.RegularExpressions;

return CorpusFormsRewrite.Run(args);

/// <summary>
/// Rewrites <c>query corpus forms</c> calls in shell and Python script text to <c>query words</c>, by the flag table of
/// the corpus-forms-to-words note. Run it as
/// <c>dotnet run tools/CorpusFormsRewrite/rewrite-corpus-forms-calls.cs -- &lt;file-or-folder&gt;... [--apply] [--diff file]</c>.
/// </summary>
/// <remarks>
/// Without <c>--apply</c> nothing is edited: the unified diff goes to stdout (or to <c>--diff</c>) and the counts and each
/// unhandled call (file:line and the reason, never the script text) go to stderr. A call is rewritten whole or left alone;
/// one flag that has no <c>query words</c> equivalent leaves the call unhandled and names that flag.
/// </remarks>
internal static class CorpusFormsRewrite
{
    private static readonly Regex Head = new(@"query\s+corpus\s+forms\b", RegexOptions.CultureInvariant);
    private static readonly Regex ArgvHead = new(@"['""]query['""]\s*,\s*['""]corpus['""]\s*,\s*['""]forms['""]", RegexOptions.CultureInvariant);
    // Python argv lists: 'query', '--corpus', ... 'forms'.
    private static readonly Regex ArgvQuery = new(@"['""]query['""]\s*,\s*['""]--corpus['""]", RegexOptions.CultureInvariant);
    // The word query, where the older spellings start.
    private static readonly Regex QueryWord = new(@"(?<![\w./$-])query(?=[ \t]+\S)", RegexOptions.CultureInvariant);
    private static readonly string[] SwitchesTheParserKnows = ["json", "fold-case", "split-hyphens", "thorough", "no-wait", "with-counts"];
    private static readonly string[] ValueFlags =
    [
        "corpus", "where", "query-json", "at", "vs", "segments", "limit", "cursor", "project", "segment-test", "group-by", "sum", "sample", "seed",
        "write-words", "count-by", "twin", "approved", "out", "format", "grammar", "baseline-grammar", "what-if-draft", "what-if-retire",
    ];
    private static readonly string[] SwitchFlags = ["fold-case", "split-hyphens", "thorough", "with-counts", "force", "adjacent", "by-morph", "no-wait", "json"];
    private static readonly Dictionary<string, string> Dropped = new(StringComparer.Ordinal)
    {
        ["query-json"] = "--query-json has no query words form; write the expression as --where",
        ["segments"] = "--segments has no query words form",
        ["split-hyphens"] = "--split-hyphens has no query words form",
        ["thorough"] = "--thorough has no query words form",
        ["segment-test"] = "--segment-test has no query words form",
        ["adjacent"] = "--adjacent has no query words form",
    };

    private sealed record Tok(int Start, int End, string Raw);

    private sealed record Edit(int Start, int End, string Text);

    private sealed class Unhandled(string reason) : Exception(reason);

    public static int Run(string[] args)
    {
        var apply = args.Contains("--apply");
        string? diffPath = null;
        var paths = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--apply") continue;
            if (args[i] == "--diff" && i + 1 < args.Length) diffPath = args[++i];
            else paths.Add(args[i]);
        }
        if (paths.Count == 0)
        {
            Console.Error.WriteLine("usage: rewrite-corpus-forms-calls.cs -- <file-or-folder>... [--apply] [--diff <file>]  (default: dry run, diff to stdout)");
            return 2;
        }
        var diff = new StringBuilder();
        var found = 0;
        var rewritten = 0;
        var rewrittenInProse = 0;
        var wrapperCallers = 0;
        var reasons = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var notes = new List<string>();
        var jsonNotes = new List<string>();
        foreach (var (file, relative) in Files(paths))
        {
            var original = File.ReadAllText(file, new UTF8Encoding(false));
            var edits = new List<Edit>();
            var current = Head.Matches(original).Concat(ArgvHead.Matches(original)).ToList();
            var starts = current.Select(item => item.Index).ToHashSet();
            current.AddRange(ArgvQuery.Matches(original).Where(item => ArgvForms(original, item.Index)));
            current.AddRange(QueryWord.Matches(original).Where(item => !starts.Contains(item.Index) && IsOlderSpelling(original, item.Index)));
            foreach (Match head in current.OrderBy(item => item.Index))
            {
                found++;
                var line = original.Take(head.Index).Count(c => c == '\n') + 1;
                try
                {
                    if (!Head.IsMatch(head.Value) && head.Value != "query") throw new Unhandled("argument list built in code (Python or other argv)");
                    var (made, callers, json) = RewriteUnit(original, head);
                    if (json) jsonNotes.Add($"{relative}:{line}: note: {JsonKeyNote}");
                    if (_droppedLimit) { jsonNotes.Add($"{relative}:{line}: note: --limit dropped: with --out the old call wrote the whole file, and query words writes only a page when --limit or --cursor is given"); _droppedLimit = false; }
                    edits.AddRange(made);
                    rewritten++;
                    wrapperCallers += callers;
                    if (Prose(original, head.Index, file)) rewrittenInProse++;
                }
                catch (Unhandled reason)
                {
                    var message = Prose(original, head.Index, file) ? "mention in a comment or Python text, not a shell call: " + reason.Message : reason.Message;
                    reasons[message] = reasons.GetValueOrDefault(message) + 1;
                    notes.Add($"{relative}:{line}: {message}");
                }
            }
            if (edits.Count == 0) continue;
            var updated = Apply(original, edits);
            diff.Append(Unified(relative, original, updated));
            if (apply) File.WriteAllText(file, updated, new UTF8Encoding(false));
        }
        if (diffPath is not null) File.WriteAllText(diffPath, diff.ToString(), new UTF8Encoding(false));
        else Console.Out.Write(diff.ToString());
        Console.Error.WriteLine($"calls found {found}, rewritten {rewritten} ({rewrittenInProse} of them in comments or Python text; {wrapperCallers} wrapper-function callers rewritten with them), unhandled {found - rewritten}{(apply ? " (files edited)" : " (dry run: nothing edited)")}");
        foreach (var (reason, count) in reasons) Console.Error.WriteLine($"  {count,3}  {reason}");
        foreach (var note in notes) Console.Error.WriteLine("unhandled " + note);
        foreach (var note in jsonNotes) Console.Error.WriteLine(note);
        return 0;
    }

    // A note, not a rewrite: the readers of a --json call's standard output see these names change.
    private const string JsonKeyNote = "stdout keys renamed: matched->total, baselineInfo->vsInfo, rowsWritten->out{path,format,rows,sha256}; totals now always present; no rows page on stdout when --out is given; capture stdout to keep the summary (> F.summary.json)";

    // The rest of the logical line from an index: up to the first newline that no backslash continues.
    private static string LogicalLine(string text, int index)
    {
        var i = index;
        while (i < text.Length && !(text[i] == '\n' && (i == 0 || text[i - 1] != '\\') && !(i > 1 && text[i - 1] == '\r' && text[i - 2] == '\\'))) i++;
        return text[index..i];
    }

    private static bool ArgvForms(string text, int index)
    {
        var close = text.IndexOf(']', index);
        var list = text[index..(close < 0 ? Math.Min(text.Length, index + 400) : close)];
        return Regex.IsMatch(list, @"['""]forms['""]");
    }

    // Whether `query` starts a corpus forms call in a spelling the old parser accepts.
    private static bool IsOlderSpelling(string text, int index)
    {
        var line = LogicalLine(text, index);
        if (!Regex.IsMatch(line, @"(?<![\w-])forms(?![\w-])") || !Regex.IsMatch(line, @"--corpus|(?<![\w-])corpus\s+(?:--\S+\s+)*forms")) return false;
        List<Tok> tokens;
        try { tokens = Tokenize(text, index + "query".Length); }
        catch (Unhandled) { return true; }
        var positional = new List<string>();
        var hasCorpus = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var raw = tokens[i].Raw;
            if (raw.Contains("$@", StringComparison.Ordinal)) continue;
            if (!raw.StartsWith("--", StringComparison.Ordinal)) { positional.Add(Value(raw)); continue; }
            var name = raw[2..];
            if (name == "corpus") hasCorpus = true;
            if (SwitchesTheParserKnows.Contains(name)) continue;
            if (name == "force") { if (i + 1 < tokens.Count && tokens[i + 1].Raw is "true" or "false") i++; continue; }
            if (i + 1 < tokens.Count && !tokens[i + 1].Raw.StartsWith("--", StringComparison.Ordinal)) i++;
        }
        return positional is ["corpus", "forms", ..] || hasCorpus && positional is ["forms", ..];
    }

    // Whether the call sits in a comment line or a Python file, where it is text about a call as often as a call.
    private static bool Prose(string text, int index, string file)
    {
        var start = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        return file.EndsWith(".py", StringComparison.Ordinal) || text[start..index].TrimStart().StartsWith('#');
    }

    private static IEnumerable<(string File, string Relative)> Files(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                    yield return (file, Path.GetRelativePath(path, file).Replace('\\', '/'));
            else yield return (path, Path.GetFileName(path));
        }
    }

    private static string Apply(string text, List<Edit> edits)
    {
        var result = new StringBuilder();
        var at = 0;
        foreach (var edit in edits.OrderBy(item => item.Start).ThenBy(item => item.End))
        {
            result.Append(text, at, edit.Start - at).Append(edit.Text);
            at = edit.End;
        }
        return result.Append(text, at, text.Length - at).ToString();
    }

    // The words of the call after the head, up to the end of the line or the first shell operator.
    private static List<Tok> Tokenize(string text, int position)
    {
        var tokens = new List<Tok>();
        var i = position;
        while (true)
        {
            while (i < text.Length)
            {
                if (text[i] is ' ' or '\t') i++;
                else if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == '\n') i += 2;
                else if (text[i] == '\\' && i + 2 < text.Length && text[i + 1] == '\r' && text[i + 2] == '\n') i += 3;
                else break;
            }
            if (i >= text.Length || text[i] is '\n' or '\r' or '|' or '>' or '<' or '&' or ';' or ')' or '#') break;
            if (char.IsDigit(text[i]) && i + 1 < text.Length && text[i + 1] == '>') break;
            var start = i;
            while (i < text.Length)
            {
                var c = text[i];
                if (c == '\\' && i + 1 < text.Length) { if (text[i + 1] is '\n' or '\r') break; i += 2; continue; }
                if (c == '\'') { i++; while (i < text.Length && text[i] != '\'') i++; i++; continue; }
                if (c == '"') { i++; while (i < text.Length && text[i] != '"') { if (text[i] == '\\') i++; i++; } i++; continue; }
                if (c == '$' && i + 1 < text.Length && text[i + 1] == '(')
                {
                    var depth = 0;
                    for (; i < text.Length; i++)
                    {
                        if (text[i] == '(') depth++;
                        else if (text[i] == ')' && --depth == 0) { i++; break; }
                    }
                    continue;
                }
                if (c is ' ' or '\t' or '\n' or '\r' or '|' or '>' or '<' or ';' or '&' or ')') break;
                i++;
            }
            i = Math.Min(i, text.Length);
            var raw = text[start..i];
            if (raw.Contains('\n')) throw new Unhandled("unbalanced quote (prose or a template, not a shell call)");
            tokens.Add(new Tok(start, i, raw));
        }
        return tokens;
    }

    private static string Value(string raw) => raw.Length >= 2 && raw[0] is '\'' or '"' && raw[^1] == raw[0] ? raw[1..^1] : raw;

    // Puts text at the start of a value, inside its opening quote when it has one.
    private static string Prefixed(string raw, string prefix) => raw.Length > 0 && raw[0] is '\'' or '"' ? raw[0] + prefix + raw[1..] : prefix + raw;

    // What a rewrite of one call leaves behind: its edits, the flags it names, and whether it passes "$@" on.
    private static bool _droppedLimit;

    private sealed record Rewritten(List<Edit> Edits, HashSet<string> Flags, bool Passes);

    // A call, or a wrapper function's call that ends in "$@", which is rewritten with each caller in the file.
    private static (List<Edit> Edits, int Callers, bool Json) RewriteUnit(string text, Match head)
    {
        var first = Rewrite(text, head.Index + head.Length, head, null);
        var json = first.Flags.Contains("json");
        if (!first.Passes) return (first.Edits, 0, json);
        var lineStart = text.LastIndexOf('\n', Math.Max(0, head.Index - 1)) + 1;
        var definition = Regex.Match(text[lineStart..head.Index], @"(\w+)\s*\(\)\s*\{");
        if (!definition.Success) throw new Unhandled("the script passes its own arguments on (\"$@\") with no wrapper function in the file");
        var name = definition.Groups[1].Value;
        var edits = first.Edits;
        var callers = 0;
        foreach (Match call in Regex.Matches(text, @"(?<![\w$./-])" + Regex.Escape(name) + @"(?=[ \t]+(?:--|forms\b|where\b))", RegexOptions.CultureInvariant))
        {
            if (call.Index >= lineStart && call.Index < Math.Max(head.Index, text.IndexOf('\n', head.Index) < 0 ? text.Length : text.IndexOf('\n', head.Index))) continue;
            var next = Rewrite(text, call.Index + call.Length, null, first.Flags);
            if (next.Passes) throw new Unhandled("a wrapper function calls another wrapper (\"$@\")");
            var clash = next.Flags.Intersect(first.Flags).Except(["json", "force"]).FirstOrDefault();
            if (clash is not null) throw new Unhandled($"wrapper function {name} and its caller both give --{clash}");
            edits.AddRange(next.Edits);
            json |= next.Flags.Contains("json");
            callers++;
        }
        if (callers == 0) throw new Unhandled($"wrapper function {name} has no caller in this file");
        return (edits, callers, json);
    }

    private static Rewritten Rewrite(string text, int position, Match? head, HashSet<string>? inherited)
    {
        var tokens = Tokenize(text, position);
        if (tokens.Any(token => token.End < text.Length && text[token.End] == '<')) throw new Unhandled("a flag value runs into a <placeholder> (prose, not a call)");
        var edits = new List<Edit>();
        if (head is not null) edits.Add(new Edit(head.Index, head.Index + head.Length, "query words"));
        var passes = false;
        var flags = new Dictionary<string, (Tok Flag, Tok? Value)>(StringComparer.Ordinal);
        bool Has(string name) => flags.ContainsKey(name) || inherited?.Contains(name) == true;
        var positional = new List<Tok>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var raw = tokens[i].Raw;
            if (raw == "\"$@\"") { passes = true; continue; }
            if (raw.Contains("$@", StringComparison.Ordinal) || raw == "$*") throw new Unhandled("arguments are passed on in a form the rewriter does not read ($@ or $*)");
            if (!raw.StartsWith("--", StringComparison.Ordinal))
            {
                if (Regex.IsMatch(raw, @"^[%$]")) throw new Unhandled("arguments held in a variable or a template placeholder");
                positional.Add(tokens[i]);
                continue;
            }
            var equals = raw.IndexOf('=');
            var name = (equals < 0 ? raw : raw[..equals])[2..];
            if (Dropped.TryGetValue(name, out var why)) throw new Unhandled(why);
            if (flags.ContainsKey(name)) throw new Unhandled($"--{name} is given twice (the old parser joins repeated --corpus with a newline and keeps the last of the others)");
            if (ValueFlags.Contains(name))
            {
                if (equals >= 0) flags[name] = (tokens[i], null);
                else if (i + 1 < tokens.Count) flags[name] = (tokens[i], tokens[++i]);
                else throw new Unhandled($"--{name} has no value");
            }
            else if (SwitchFlags.Contains(name)) flags[name] = (tokens[i], null);
            else throw new Unhandled($"--{name} is not a query corpus forms flag");
        }
        string Of(string name) => flags.TryGetValue(name, out var item) ? item.Value is null ? Value(item.Flag.Raw)[(name.Length + 3)..] : Value(item.Value.Raw) : "";
        void Remove(Tok token)
        {
            var start = token.Start;
            while (start > 0 && text[start - 1] is ' ' or '\t') start--;
            edits.Add(new Edit(start, token.End, ""));
        }
        void Rename(string name, string newName, string? prefix = null)
        {
            var (flag, value) = flags[name];
            if (value is null)
            {
                var content = flag.Raw[(name.Length + 3)..];
                edits.Add(new Edit(flag.Start, flag.End, "--" + newName + "=" + (prefix is null ? content : Prefixed(content, prefix))));
                return;
            }
            edits.Add(new Edit(flag.Start, flag.End, "--" + newName));
            if (prefix is not null) edits.Add(new Edit(value.Start, value.End, Prefixed(value.Raw, prefix)));
        }
        var extra = new StringBuilder();
        var hasWhere = Has("where") || positional.Any(token => token.Raw == "where");

        foreach (var token in positional)
        {
            if (token.Raw == "forms") { Remove(token); continue; }
            if (token.Raw == "corpus" && positional.IndexOf(token) == 0 && positional.Count > 1 && positional[1].Raw == "forms") { Remove(token); continue; }
            if (token.Raw == "where")
            {
                var next = positional.IndexOf(token) + 1;
                if (flags.ContainsKey("where") || next >= positional.Count) throw new Unhandled("where expression given twice or missing");
                edits.Add(new Edit(token.Start, token.End, "--where"));
                continue;
            }
            if (positional.IndexOf(token) > 0 && positional[positional.IndexOf(token) - 1].Raw == "where") continue;
            throw new Unhandled("a positional argument other than forms and where");
        }

        foreach (var name in flags.Keys)
        {
            switch (name)
            {
                case "corpus": Rename("corpus", "in", "corpus:"); break;
                case "grammar":
                    if (Has("at")) throw new Unhandled("--grammar together with --at");
                    Rename("grammar", "at", "file:");
                    break;
                case "baseline-grammar":
                    if (Has("vs") || Has("approved")) throw new Unhandled("--baseline-grammar together with --vs or --approved");
                    Rename("baseline-grammar", "vs", "file:");
                    break;
                case "what-if-draft":
                    if (Has("at")) throw new Unhandled("--what-if-draft together with --at");
                    Rename(name, "at", "draft:");
                    break;
                case "what-if-retire":
                    if (Has("at")) throw new Unhandled("--what-if-retire together with --at");
                    Rename(name, "at", "retire:");
                    break;
                case "approved":
                    if (Has("vs") || Has("baseline-grammar")) throw new Unhandled("--approved together with --vs");
                    Rename("approved", "vs", "approved:");
                    break;
                case "group-by":
                    {
                        var columns = Of(name).Split(',');
                        if (columns.Any(column => column.StartsWith("suffix:", StringComparison.Ordinal)))
                            throw new Unhandled("--group-by suffix:<pattern> has no query words form (docs/corpus-forms-to-words.md)");
                        var (flag, value) = flags[name];
                        if (value is null) throw new Unhandled("--group-by=value form");
                        if (columns.Contains("cause"))
                        {
                            if (columns.Length > 1) throw new Unhandled("--group-by cause with another column: query words groups cause with cause.detail, so write it by hand (docs/corpus-forms-to-words.md)");
                            if (hasWhere) throw new Unhandled("--group-by cause with a --where: add readings > 1 to the expression by hand (docs/corpus-forms-to-words.md)");
                            extra.Append(" --where 'readings > 1'");
                            columns = ["cause", "cause.detail"];
                        }
                        edits.Add(new Edit(flag.Start, flag.End, "--group"));
                        edits.Add(new Edit(value.Start, value.End, string.Join(',', columns.Select(column => column switch { "change" or "vs.change" => "change.kind", "signature" => "signatures", _ => column }))
                            .Pipe(joined => value.Raw.Length > 0 && value.Raw[0] is '\'' or '"' ? value.Raw[0] + joined + value.Raw[0] : joined)));
                        break;
                    }
                case "count-by":
                    {
                        if (Of(name) != "morph-seq") throw new Unhandled("--count-by other than morph-seq");
                        if (Has("group-by")) throw new Unhandled("--count-by together with --group-by");
                        // A morph() or seq() in the --where already implies a reading.
                        var readingTest = flags.ContainsKey("where") && Regex.IsMatch(Of("where"), @"\b(?:morph|seq)\s*\(");
                        if (hasWhere && !readingTest) throw new Unhandled("--count-by morph-seq with a --where: add readings > 0 to the expression by hand (docs/corpus-forms-to-words.md)");
                        var (flag, value) = flags[name];
                        if (value is null) throw new Unhandled("--count-by=value form");
                        edits.Add(new Edit(flag.Start, flag.End, "--group"));
                        edits.Add(new Edit(value.Start, value.End, "morph-seq"));
                        if (!hasWhere) extra.Append(" --where 'readings > 0'");
                        break;
                    }
                case "by-morph":
                    if (Has("group-by") || Has("count-by")) throw new Unhandled("--by-morph together with --group-by or --count-by");
                    if (!hasWhere || !Regex.IsMatch(text[position..(tokens.Count > 0 ? tokens[^1].End : position)], @"realizes\s*\("))
                        throw new Unhandled("--by-morph without a realizes(...) in the --where: query words needs one to name the morphemes (docs/corpus-forms-to-words.md)");
                    edits.Add(new Edit(flags[name].Flag.Start, flags[name].Flag.End, "--group realizes"));
                    break;
                case "sum":
                    if (Of(name) != "tokens") throw new Unhandled("--sum other than tokens");
                    Remove(flags[name].Flag);
                    if (flags[name].Value is { } sumValue) Remove(sumValue);
                    break;
                case "seed":
                    if (!flags.ContainsKey("sample")) throw new Unhandled("--seed without --sample");
                    Remove(flags[name].Flag);
                    if (flags[name].Value is { } seedValue) Remove(seedValue);
                    break;
                case "sample":
                    if (flags.ContainsKey("seed"))
                    {
                        var (_, value) = flags[name];
                        if (value is null) throw new Unhandled("--sample=value form");
                        edits.Add(new Edit(value.End, value.End, ":" + Of("seed")));
                    }
                    break;
                case "write-words":
                    if (Has("out")) throw new Unhandled("--write-words together with --out");
                    Rename(name, "out");
                    extra.Append(" --format words --select ").Append(flags.ContainsKey("with-counts") ? "form,tokens" : "form");
                    break;
                case "with-counts":
                    if (!flags.ContainsKey("write-words")) throw new Unhandled("--with-counts without --write-words");
                    Remove(flags[name].Flag);
                    break;
                case "out":
                    if (!Has("format")) extra.Append(" --format jsonl");
                    break;
                case "where":
                    {
                        var (flag, value) = flags[name];
                        if (value is null) break;
                        var respelled = Respell(value.Raw);
                        if (respelled != value.Raw) edits.Add(new Edit(value.Start, value.End, respelled));
                        break;
                    }
            }
        }
        var writes = Has("out") || Has("write-words");
        var grouped = Has("group-by") || Has("count-by") || Has("by-morph");
        if (grouped && writes) throw new Unhandled("--group-by together with --out or --write-words: query words does not combine --group with --out; make two calls");
        var redirected = false;
        var expression = positional.FirstOrDefault(token => positional.IndexOf(token) > 0 && positional[positional.IndexOf(token) - 1].Raw == "where");
        if (expression is not null)
        {
            var respelled = Respell(expression.Raw);
            if (respelled != expression.Raw) edits.Add(new Edit(expression.Start, expression.End, respelled));
        }
        if (flags.TryGetValue("limit", out var limit))
        {
            if (writes) { Remove(limit.Flag); if (limit.Value is { } limitValue) Remove(limitValue); _droppedLimit = true; }
            else if (!int.TryParse(Of("limit"), out var rows)) throw new Unhandled("--limit is a variable");
            else if (rows > 200)
            {
                var end = tokens.Count > 0 ? tokens[^1].End : position;
                var redirect = Regex.Match(text[end..], @"\A[ \t]*>[ \t]*([^\s|&;<>()`]+)");
                if (grouped)
                    throw new Unhandled("--limit above 200 on a grouped call: query words pages groups 25 at a time by default and at most 200; read the rest with --cursor <nextCursor> (docs/corpus-forms-to-words.md)");
                if (!redirect.Success)
                    throw new Unhandled("--limit above 200 without --out: query words pages at most 200 rows; write the rows with --out");
                Remove(limit.Flag);
                if (limit.Value is { } bigValue) Remove(bigValue);
                edits.Add(new Edit(end, end + redirect.Length, " --out " + redirect.Groups[1].Value + " --format jsonl" + (Has("force") ? "" : " --force")));
                redirected = true;
            }
        }
        else if (!writes && !passes && !grouped && !Has("limit")) extra.Append(" --limit 100");
        if (Has("format") && !writes) throw new Unhandled("--format without --out");
        if (extra.Length > 0)
        {
            var end = tokens.Count > 0 ? tokens[^1].End : position;
            edits.Add(new Edit(end, end, extra.ToString()));
        }
        var named = new HashSet<string>(flags.Keys.Select(NewName).Where(item => item.Length > 0), StringComparer.Ordinal);
        if (extra.ToString().Contains("--format")) named.Add("format");
        if (extra.ToString().Contains("--select")) named.Add("select");
        if (extra.ToString().Contains("--limit")) named.Add("limit");
        if (writes) named.Remove("limit");
        if (redirected) { named.Remove("limit"); named.Add("out"); named.Add("format"); }
        return new Rewritten(edits, named, passes);
    }

    // The query words flag an old flag becomes; empty when the flag is dropped.
    private static string NewName(string old) => old switch
    {
        "corpus" => "in", "grammar" or "what-if-draft" or "what-if-retire" => "at", "baseline-grammar" or "approved" => "vs", "group-by" or "count-by" or "by-morph" => "group",
        "write-words" => "out", "sum" or "seed" or "with-counts" => "", _ => old,
    };

    private static T2 Pipe<T1, T2>(this T1 value, Func<T1, T2> map) => map(value);

    // A where text with the removed column spellings written as query words spells them, outside string literals.
    private static string Respell(string raw)
    {
        var doubled = raw.Length > 0 && raw[0] == '"';
        var result = new StringBuilder();
        var plain = new StringBuilder();
        var inside = false;
        void Flush()
        {
            var part = plain.ToString();
            part = Regex.Replace(part, @"(?<![\w.:-])(?:vs\.)?change(?![\w.:-])", "change.kind", RegexOptions.CultureInvariant);
            part = Regex.Replace(part, @"(?<![\w-])((?:vs|twin\d*)\.)?signature(?![\w-])", "$1signatures", RegexOptions.CultureInvariant);
            part = Regex.Replace(part, @"(?<![\w-])inCorpus(?![\w-])", "in-corpus", RegexOptions.CultureInvariant);
            result.Append(part);
            plain.Clear();
        }
        for (var i = 0; i < raw.Length; i++)
        {
            var quote = doubled && raw[i] == '\\' && i + 1 < raw.Length && raw[i + 1] == '"' ? 2 : !doubled && raw[i] == '"' ? 1 : 0;
            if (quote > 0)
            {
                if (!inside) Flush();
                inside = !inside;
                result.Append(raw, i, quote);
                i += quote - 1;
            }
            else if (inside) result.Append(raw[i]);
            else plain.Append(raw[i]);
        }
        Flush();
        return result.ToString();
    }

    // A unified diff (three lines of context) of two texts with the same number of lines.
    private static string Unified(string name, string before, string after)
    {
        var finalNewline = before.EndsWith('\n');
        var a = (finalNewline ? before[..^1] : before).Split('\n');
        var b = (after.EndsWith('\n') ? after[..^1] : after).Split('\n');
        if (a.Length != b.Length) throw new InvalidOperationException("a rewrite changed the number of lines in " + name);
        var changed = Enumerable.Range(0, a.Length).Where(i => a[i] != b[i]).ToList();
        var output = new StringBuilder($"--- a/{name}\n+++ b/{name}\n");
        var index = 0;
        while (index < changed.Count)
        {
            var first = Math.Max(0, changed[index] - 3);
            var last = changed[index];
            while (index + 1 < changed.Count && changed[index + 1] - last <= 7) last = changed[++index];
            index++;
            var end = Math.Min(a.Length - 1, last + 3);
            output.Append($"@@ -{first + 1},{end - first + 1} +{first + 1},{end - first + 1} @@\n");
            void Line(char mark, string line, int number)
            {
                output.Append(mark).Append(line).Append('\n');
                if (number == a.Length - 1 && !finalNewline) output.Append("\\ No newline at end of file\n");
            }
            for (var i = first; i <= end; i++)
            {
                if (a[i] == b[i]) { Line(' ', a[i], i); continue; }
                var run = i;
                while (run + 1 <= end && a[run + 1] != b[run + 1]) run++;
                for (var line = i; line <= run; line++) Line('-', a[line], line);
                for (var line = i; line <= run; line++) Line('+', b[line], line);
                i = run;
            }
        }
        return output.ToString();
    }
}
