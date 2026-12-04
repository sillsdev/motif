using System.Globalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Query.Corpus;

namespace SIL.Motif.Cli;

/// <summary>
/// The CLI side of <c>motif query --corpus &lt;words&gt; pairs</c>, which needs no project. It is a separate dispatch so the
/// project-based <c>query</c> verb and this one share only the verb name.
/// </summary>
internal static class CorpusQueryCli
{
    private static readonly string[] Flags = ["corpus", "project", "differ", "x", "having", "segments", "fold-case", "split-hyphens", "max-x", "limit", "examples", "json"];

    /// <summary>
    /// True for <c>query --corpus ...</c>, <c>query pairs</c> and <c>query corpus forms</c>, which read no Trial. Without --corpus the corpus is
    /// the project's corpus Sources.
    /// </summary>
    public static bool Handles(IReadOnlyDictionary<string, string> flags, IReadOnlyList<string> positionals) =>
        flags.ContainsKey("corpus") || positionals.FirstOrDefault() == "pairs" || positionals is ["corpus", "forms", ..];

    private static readonly Dictionary<string, string> MovedFlags = new(StringComparer.Ordinal)
    {
        ["grammar"] = "is now --at file:<fwdata>, or --at baseline, --at <proposalId> or --at trial:<jobId>.",
        ["baseline-grammar"] = "is now --vs file:<fwdata>, or --vs baseline, --vs <proposalId> or --vs trial:<jobId>.",
        ["what-if-draft"] = "is now --at draft:<name>.",
        ["what-if-retire"] = "is now --at retire:<id,id,...>.",
    };

    /// <summary>A refusal naming where a removed flag went, or null when none of the flags is a removed one.</summary>
    public static Refusal? MovedFlag(IReadOnlyDictionary<string, string> flags)
    {
        foreach (var (name, moved) in MovedFlags)
            if (flags.ContainsKey(name))
                return new Refusal(RefusalCodes.QueryStateInvalid, FailureReason.InvalidArgument, $"--{name} {moved}",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["flag"] = name, ["next"] = "motif query corpus forms --at <state> --vs <state>" });
        return null;
    }

    private static readonly string[] FormsFlags = ["corpus", "where", "query-json", "at", "vs", "segments", "fold-case", "split-hyphens", "limit", "cursor", "project", "thorough", "segment-test", "group-by", "sum", "sample", "seed", "write-words", "with-counts", "force", "count-by", "adjacent", "by-morph", "twin", "approved", "no-wait", "out", "format", "json"];

    /// <summary>True for <c>query --corpus &lt;words&gt; forms ...</c>.</summary>
    public static bool IsForms(IReadOnlyList<string> positionals) => positionals.FirstOrDefault() == "forms" || positionals is ["corpus", "forms", ..];

    /// <summary>
    /// Builds a corpus forms request from <c>forms where &lt;expression&gt;</c> or <c>forms --where &lt;expression&gt;</c> or
    /// <c>forms --query-json &lt;file|-&gt;</c>; <paramref name="queryJson"/> is read by the caller from the named source.
    /// </summary>
    public static bool TryBuildFormsRequest(IReadOnlyDictionary<string, string> flags, IReadOnlyList<string> positionals,
        Func<string, string?> readJson, out CorpusFormsRequest request)
    {
        request = null!;
        if (positionals is ["corpus", "forms", ..]) positionals = positionals.Skip(1).ToList();
        if (positionals is ["forms", "forms", ..]) positionals = positionals.Skip(1).ToList();
        if (flags.Keys.Any(key => !FormsFlags.Contains(key)) ||
            flags.Any(pair => pair.Value == "true" && pair.Key is not ("json" or "fold-case" or "split-hyphens" or "thorough" or "with-counts" or "force" or "adjacent" or "by-morph" or "no-wait"))) return false;
        string? where = flags.GetValueOrDefault("where");
        if (positionals is ["forms", "where", var text]) where = where is null ? text : null;
        else if (positionals is not ["forms"]) return false;
        var groupBy = flags.GetValueOrDefault("group-by");
        string? document = null;
        if (flags.TryGetValue("query-json", out var source))
        {
            document = readJson(source);
            if (document is null) return false;
        }
        var readingsOnly = groupBy is not null || flags.ContainsKey("at") || flags.ContainsKey("vs") || flags.ContainsKey("sum") || flags.ContainsKey("count-by") || flags.ContainsKey("sample") || flags.ContainsKey("write-words") || flags.ContainsKey("approved");
        var corpus = flags.GetValueOrDefault("corpus");
        if (corpus == "true" || ((where is null) == (document is null) && !(readingsOnly && where is null && document is null))) return false;
        int? limit = null;
        if (flags.TryGetValue("limit", out var raw))
        {
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return false;
            limit = parsed;
        }
        int? sample = null;
        if (flags.TryGetValue("sample", out var rawSample))
        {
            if (!int.TryParse(rawSample, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedSample)) return false;
            sample = parsedSample;
        }
        long? seed = null;
        if (flags.TryGetValue("seed", out var rawSeed))
        {
            if (!long.TryParse(rawSeed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedSeed)) return false;
            seed = parsedSeed;
        }
        request = new CorpusFormsRequest(corpus, where, document, null, flags.GetValueOrDefault("segments"),
            flags.ContainsKey("fold-case"), flags.ContainsKey("split-hyphens"), limit, flags.GetValueOrDefault("segment-test"), flags.GetValueOrDefault("project"), groupBy, null, flags.ContainsKey("thorough"),
            flags.GetValueOrDefault("sum"), sample, seed, flags.GetValueOrDefault("write-words"), flags.ContainsKey("with-counts"), flags.TryGetValue("force", out var force) && force != "false",
            flags.GetValueOrDefault("count-by"), flags.TryGetValue("adjacent", out var adjacent) && adjacent != "false", flags.TryGetValue("by-morph", out var byMorph) && byMorph != "false",
            flags.TryGetValue("twin", out var twin) ? twin.Split('\n', StringSplitOptions.RemoveEmptyEntries) : null,
            null, flags.GetValueOrDefault("approved"), flags.ContainsKey("no-wait"),
            null, flags.GetValueOrDefault("out"), flags.GetValueOrDefault("at"), flags.GetValueOrDefault("vs"), flags.GetValueOrDefault("cursor"), flags.GetValueOrDefault("format"));
        return true;
    }

    /// <summary>Builds the request from the parsed flags, or false when the invocation is not well formed.</summary>
    public static bool TryBuildRequest(IReadOnlyDictionary<string, string> flags, IReadOnlyList<string> positionals, out PairsQueryRequest request)
    {
        request = null!;
        if (positionals.Count != 1 || positionals[0] != "pairs" || flags.Keys.Any(key => !Flags.Contains(key)) ||
            flags.Any(pair => pair.Value == "true" && pair.Key is not ("json" or "fold-case" or "split-hyphens"))) return false;
        var corpus = flags.GetValueOrDefault("corpus");
        if (corpus == "true" || !flags.TryGetValue("differ", out var differ)) return false;
        if (!TryInt("max-x", out var maxX) || !TryInt("limit", out var limit) || !TryInt("examples", out var examples)) return false;
        var having = flags.TryGetValue("having", out var list)
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
        request = new PairsQueryRequest(corpus, differ, flags.GetValueOrDefault("x"), having, flags.GetValueOrDefault("segments"),
            flags.ContainsKey("fold-case"), flags.ContainsKey("split-hyphens"), maxX, limit, examples, flags.GetValueOrDefault("project"));
        return true;

        bool TryInt(string name, out int? value)
        {
            value = null;
            if (!flags.TryGetValue(name, out var raw)) return true;
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return false;
            value = parsed;
            return true;
        }
    }
}
