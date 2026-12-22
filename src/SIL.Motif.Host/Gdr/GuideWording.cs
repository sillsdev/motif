using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SIL.Motif.Host.Gdr;

/// <summary>One don't-use entry of the wording data file.</summary>
public sealed record GuideWordingRule(string Id, string Regex, string Reason, string Instead, string Severity = GuideWording.Refuse);

/// <summary>One place Guide text matched a don't-use rule.</summary>
public sealed record GuideWordingHit(string RuleId, string Text, int Line, string Reason, string Instead, string Severity = GuideWording.Refuse);

/// <summary>The wording check for Guide text: a list of don't-use patterns, each with a reason and a wording to use instead.</summary>
public static class GuideWording
{
    /// <summary>The severity of a rule that blocks a write.</summary>
    public const string Refuse = "refuse";

    /// <summary>The severity of a rule that is reported but never blocks a write.</summary>
    public const string Warn = "warn";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The don't-use rules the product ships, read from the embedded data file.</summary>
    public static IReadOnlyList<GuideWordingRule> Rules { get; } = LoadRules();

    // Parsed once from the embedded data file; the rules are product data, not code.
    private static readonly Lazy<IReadOnlyList<(GuideWordingRule Rule, Regex Pattern)>> Compiled = new(() => Compile(Rules));

    /// <summary>
    /// The short ids and terms the Guide itself defines, which pass the check. The Guide has no glossary structure yet,
    /// so this is empty; a glossary reader replaces its body here and every caller already passes it through.
    /// </summary>
    // undefined-short-id warns while this is empty and becomes refuse once glossary entries exist.
    public static IReadOnlyCollection<string> GlossaryAllowlist(string projectPath) => [];

    /// <summary>The hits that block a write.</summary>
    public static IReadOnlyList<GuideWordingHit> Blocking(IEnumerable<GuideWordingHit> hits) =>
        hits.Where(hit => hit.Severity == Refuse).ToArray();

    /// <summary>The hits that are reported without blocking.</summary>
    public static IReadOnlyList<GuideWordingHit> Warnings(IEnumerable<GuideWordingHit> hits) =>
        hits.Where(hit => hit.Severity != Refuse).ToArray();

    /// <summary>Every hit of the product's rules in the Markdown, in text order; a term in <paramref name="allowed"/> passes.</summary>
    public static IReadOnlyList<GuideWordingHit> Scan(string markdown, IReadOnlyCollection<string>? allowed = null) =>
        Scan(markdown, Compiled.Value, allowed);

    /// <summary>Every hit of the given rules in the Markdown, in text order; a term in <paramref name="allowed"/> passes.</summary>
    public static IReadOnlyList<GuideWordingHit> Scan(string markdown, IReadOnlyList<GuideWordingRule> rules,
        IReadOnlyCollection<string>? allowed = null) => Scan(markdown, Compile(rules), allowed);

    /// <summary>
    /// The hits in <paramref name="written"/> that <paramref name="existing"/> does not already hold, so an edit is judged on what it
    /// adds and a section's older wording does not block it.
    /// </summary>
    public static IReadOnlyList<GuideWordingHit> Added(string written, string existing, IReadOnlyCollection<string>? allowed = null)
    {
        var spent = Scan(existing, allowed).GroupBy(hit => (hit.RuleId, hit.Text)).ToDictionary(group => group.Key, group => group.Count());
        var added = new List<GuideWordingHit>();
        foreach (var hit in Scan(written, allowed))
        {
            if (spent.TryGetValue((hit.RuleId, hit.Text), out var left) && left > 0) spent[(hit.RuleId, hit.Text)] = left - 1;
            else added.Add(hit);
        }
        return added;
    }

    private static IReadOnlyList<GuideWordingHit> Scan(string markdown, IReadOnlyList<(GuideWordingRule Rule, Regex Pattern)> rules,
        IReadOnlyCollection<string>? allowed)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var prose = Prose(markdown);
        var pass = new HashSet<string>(allowed ?? [], StringComparer.OrdinalIgnoreCase);
        var found = new List<(int Index, int Length, GuideWordingHit Hit)>();
        foreach (var (rule, pattern) in rules)
            foreach (Match match in pattern.Matches(prose))
            {
                if (pass.Contains(match.Value)) continue;
                var line = 1 + prose.AsSpan(0, match.Index).Count('\n');
                found.Add((match.Index, match.Length, new GuideWordingHit(rule.Id, match.Value, line, rule.Reason, rule.Instead, rule.Severity)));
            }
        // A warning for a bare word is dropped when a blocking phrase already covers it.
        var covers = found.Where(item => item.Hit.Severity == Refuse).ToArray();
        return found.Where(item => item.Hit.Severity == Refuse ||
                !covers.Any(other => other.Index <= item.Index && item.Index + item.Length <= other.Index + other.Length))
            .OrderBy(item => item.Index).Select(item => item.Hit).ToArray();
    }

    // Blanks front matter, fences, inline code, links and their attributes in place, so line numbers still match.
    private static string Prose(string markdown)
    {
        var text = markdown.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal);
        var builder = new StringBuilder(text.Length);
        var lines = text.Split('\n');
        var fence = (char?)null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (i == 0 && line.TrimEnd() == "---")
            {
                var close = Array.FindIndex(lines, 1, other => other.TrimEnd() == "---");
                if (close > 0)
                {
                    for (; i <= close; i++) builder.Append(new string(' ', lines[i].Length)).Append('\n');
                    i--;
                    continue;
                }
            }
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                if (fence is null) fence = trimmed[0];
                else if (fence == trimmed[0]) fence = null;
                builder.Append(new string(' ', line.Length));
            }
            else builder.Append(fence is null ? line : new string(' ', line.Length));
            if (i < lines.Length - 1) builder.Append('\n');
        }
        return Blank.Replace(builder.ToString(), found => Preserve(found.Value));
    }

    // A link destination, whose parentheses may nest, as in /lexicon/palit(2).
    private const string Destination = @"\]\((?:<[^>\n]*>|(?>[^()\n]+|\((?<open>)|\)(?<-open>))*(?(open)(?!)))\)";

    // One class or key=value pair of a FieldWorks Markdown attribute block; a quoted value may hold braces.
    private const string Attribute =
        @"(?:\.[a-z][a-z0-9_-]*|[a-z][a-z0-9-]*=(?:""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])*'|[a-z0-9_.:#/-]+))";

    private static readonly Regex Blank = new(
        @"`[^`\n]*`|" + Destination + @"(?:\{\s*" + Attribute + @"(?:\s+" + Attribute + @")*\s*\})?" +
        @"|\]\([^)\n]*\)|<[a-z][a-z0-9+.-]*:[^>\s]*>|https?://[^\s)>\]]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    private static string Preserve(string text) => new(text.Select(c => c == '\n' ? '\n' : ' ').ToArray());

    private static IReadOnlyList<(GuideWordingRule Rule, Regex Pattern)> Compile(IReadOnlyList<GuideWordingRule> rules) =>
        rules.Select(rule => (rule, new Regex(rule.Regex, RegexOptions.CultureInvariant, MatchTimeout))).ToArray();

    private static IReadOnlyList<GuideWordingRule> LoadRules()
    {
        using var stream = typeof(GuideWording).Assembly.GetManifestResourceStream("GuideWordingRules.json")
            ?? throw new InvalidOperationException("The Guide wording rules are not embedded.");
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return JsonSerializer.Deserialize<GuideWordingRule[]>(stream, options)
            ?? throw new InvalidOperationException("The Guide wording rules file is empty.");
    }
}
