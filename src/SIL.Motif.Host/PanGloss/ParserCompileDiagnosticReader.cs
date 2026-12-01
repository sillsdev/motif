using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Commands;

namespace SIL.Motif.Host.PanGloss;

/// <summary>Reads fatal conversion issues from structured parser output or the PanGloss 0.6 Debug format.</summary>
public static partial class ParserCompileDiagnosticReader
{
    public const int SchemaVersion = PanGlossInterfaceVersions.CompileErrorSchemaVersion;

    /// <summary>The issue kind PanGloss reports when the phoneme table cannot segment a boundary marker.</summary>
    public const string UnsegmentableBoundaryKind = "unsegmentable_boundary";

    /// <summary>
    /// What a person can do about <see cref="UnsegmentableBoundaryKind"/>. It replaces PanGloss's own advice, which
    /// suggests reporting an unsupported construct, because the usual cause is a project with no phonology yet.
    /// </summary>
    public const string NoBoundaryMarkersAdvice =
        "This project's phonemes do not include the morpheme boundary marker '+', which the parser needs. " +
        "A project with no phonemes yet gets it, with the word boundary '#', from its first phoneme Proposal; " +
        "otherwise add the marker in FieldWorks: Grammar › Phonemes.";

    public static ParserCompileDiagnostic? Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var issues = ReadJson(text) ?? ReadDebug(text);
        if (issues is null) return null;
        var distinct = issues.Distinct().ToArray();
        var remedy = distinct.Length == 1 ? "Fix it in FieldWorks, then Refresh." : "Fix them in FieldWorks, then Refresh.";
        var allEnvironments = distinct.Length > 0 && distinct.All(issue => (issue.ObjectKind ?? issue.Kind) == "PhEnvironment");
        var count = distinct.Length;
        var summary = count == 0 ? "PanGloss can't use this grammar. Fix it in FieldWorks, then Refresh."
            : allEnvironments
                ? $"PanGloss can't use this grammar: {count} environment{(count == 1 ? "" : "s")} it can't read. {remedy}"
                : $"PanGloss can't use this grammar: {count} fatal issue{(count == 1 ? "" : "s")}. {remedy}";
        return new(summary, distinct, text);
    }

    private static List<ParserCompileIssue>? ReadDebug(string text)
    {
        if (!text.Contains("ConversionError", StringComparison.Ordinal))
            return text.Contains("pangloss ", StringComparison.Ordinal) && text.Contains(": compile ", StringComparison.Ordinal)
                ? [] : null;
        var issues = new List<ParserCompileIssue>();
        foreach (Match match in DebugIssue().Matches(text))
        {
            if (match.Groups["fatal"].Value != "true") continue;
            var source = DebugSource().Match(match.Groups["source"].Value);
            var kind = source.Success ? source.Groups["kind"].Value : "Grammar";
            issues.Add(new(match.Groups["code"].Value, kind,
                source.Success ? Decode(source.Groups["id"].Value) : null, null,
                Decode(match.Groups["message"].Value), AdviceFor(kind)));
        }
        return issues.DistinctBy(issue => (issue.Code, issue.Kind, issue.ObjectGuid ?? issue.Text)).ToList();
    }

    private static List<ParserCompileIssue>? ReadJson(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (!line.Contains("compile_error", StringComparison.Ordinal)) continue;
            if (ReadJsonObject(line) is { } issues) return issues;
        }
        return ReadJsonObject(text);
    }

    private static List<ParserCompileIssue>? ReadJsonObject(string text)
    {
        // stderr can carry progress before the JSON diagnostic.
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end < start) return null;
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            // Under --json PanGloss wraps the compile error as the pangloss.error document's detail.
            if (String(root, "schema") == PanGlossInterfaceVersions.ErrorSchemaId &&
                root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object)
                root = detail;
            if (String(root, "status") != "compile_error") return null;
            if (String(root, "schema") != PanGlossInterfaceVersions.CompileErrorSchemaId ||
                !root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != SchemaVersion) return [];
            if (!root.TryGetProperty("issues", out var rows) || rows.ValueKind != JsonValueKind.Array) return [];
            var issues = new List<ParserCompileIssue>();
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("fatal", out var fatal) || fatal.ValueKind != JsonValueKind.True) continue;
                var kind = String(row, "kind") ?? "Grammar";
                var objectKind = String(row, "object_kind");
                var id = String(row, "object_guid");
                var message = String(row, "text");
                var code = String(row, "code");
                if (message is null || code is null) continue;
                var advice = kind == UnsegmentableBoundaryKind
                    ? NoBoundaryMarkersAdvice
                    : String(row, "advice") ?? AdviceFor(objectKind ?? kind);
                issues.Add(new(code, kind, id, String(row, "field"), message, advice, objectKind));
            }
            return issues;
        }
        catch (JsonException) { return null; }
    }

    private static string? String(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Decode(string quoted)
    {
        try { return JsonSerializer.Deserialize<string>(quoted) ?? quoted; }
        catch (JsonException) { return quoted.Trim('"'); }
    }

    private static string AdviceFor(string kind) => kind switch
    {
        "PhEnvironment" => "Fix in FieldWorks: Grammar › Environments, or Lexicon Edit › Allomorph › Environments.",
        "MoForm" or "LexEntry" => "Fix in FieldWorks: Lexicon Edit › Allomorph.",
        _ => "Fix this item in FieldWorks, then Refresh.",
    };

    [GeneratedRegex("ConversionIssue \\{\\s*code: (?<code>\\w+),\\s*class: \\w+,\\s*source: (?<source>None|Some\\(SourceRef \\{[^}]*\\}\\)),\\s*fatal: (?<fatal>true|false),\\s*message: (?<message>\"(?:\\\\.|[^\"\\\\])*\")\\s*\\}", RegexOptions.CultureInvariant)]
    private static partial Regex DebugIssue();

    [GeneratedRegex("kind: (?<kind>\\w+),\\s*id: (?<id>\"(?:\\\\.|[^\"\\\\])*\")", RegexOptions.CultureInvariant)]
    private static partial Regex DebugSource();
}
