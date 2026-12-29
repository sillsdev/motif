using System.Globalization;
using System.Text;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>How a subject column holds its value: one text, one whole number, or several texts.</summary>
public enum SubjectColumnKind
{
    /// <summary>One text value, or none.</summary>
    Text,

    /// <summary>One whole number.</summary>
    Number,

    /// <summary>Several text values; <c>has</c> and <c>in</c> match any of them and a group explodes them.</summary>
    Multi,

    /// <summary>A UTC ISO 8601 timestamp ending in <c>Z</c>; ordered chronologically and compared with <c>before</c>, <c>after</c>, <c>&lt;</c>, <c>&gt;</c>, <c>&lt;=</c> and <c>&gt;=</c>.</summary>
    Date,
}

/// <summary>One column of a subject.</summary>
/// <param name="Name">The column's name as <c>--where</c>, <c>--group</c>, <c>--sort</c> and <c>--select</c> spell it, such as <c>morph-type</c>.</param>
/// <param name="Kind">How the column holds its value.</param>
/// <param name="Doc">What the LibLCM object has in this column.</param>
/// <param name="Preset">True for a column that is only read when <c>--select +name</c> asks for it, and that no filter, group or sort reads.</param>
/// <param name="Selectable">Whether <c>--select</c> may show this column as a plain column (ignored when <paramref name="Preset"/> is true).</param>
/// <param name="Filterable">Whether <c>--where</c> may filter on this column (ignored when <paramref name="Preset"/> is true).</param>
/// <param name="Groupable">Whether <c>--group</c> may group by this column (ignored when <paramref name="Preset"/> is true).</param>
/// <param name="Sortable">Whether <c>--sort</c> may order rows by this column (ignored when <paramref name="Preset"/> is true).</param>
/// <param name="EngineName">The spelling the underlying query engine uses when it differs from <paramref name="Name"/>; null when both match.</param>
/// <param name="Template">True for a placeholder column name (such as <c>initial:n</c>) whose concrete runtime columns are matched dynamically.</param>
/// <param name="Values">When the column takes only a fixed set of literal values, those values; null for open-ended columns.</param>
public sealed record SubjectColumn(string Name, SubjectColumnKind Kind, string Doc, bool Preset = false,
    bool Selectable = true, bool Filterable = true, bool Groupable = true, bool Sortable = true, string? EngineName = null, bool Template = false,
    IReadOnlyList<string>? Values = null)
{
    /// <summary>The JSON key of the column: its name in camelCase, as Motif JSON spells <c>morph-type</c> (<c>morphType</c>).</summary>
    public string Key => SubjectNaming.CamelCase(Name);

    /// <summary>Whether a row with no value leaves the column's key out, where other columns show it as null.</summary>
    public bool OmittedWhenEmpty { get; init; }

    /// <summary>The name the underlying query engine spells this column as; defaults to <see cref="Name"/>.</summary>
    public string EngineColumn => EngineName ?? Name;

    /// <summary>Whether the column may appear in <c>--select</c> as a plain column (never a preset).</summary>
    public bool CanSelect => !Preset && Selectable;

    /// <summary>Whether the column may appear in <c>--where</c>.</summary>
    public bool CanFilter => !Preset && Filterable;

    /// <summary>Whether the column may appear in <c>--group</c>.</summary>
    public bool CanGroup => !Preset && Groupable;

    /// <summary>Whether the column may appear in <c>--sort</c>.</summary>
    public bool CanSort => !Preset && Sortable;
}

/// <summary>One subject of <c>motif query</c>: one row per LibLCM object.</summary>
/// <param name="Name">The subject's name, the positional of <c>query</c> and <c>from</c> of <c>motif_query</c>.</param>
/// <param name="Row">The LibLCM object one row is.</param>
/// <param name="Doc">One sentence on what the subject reads.</param>
/// <param name="Columns">Every column, default and preset, in output order.</param>
/// <param name="DefaultSelect">The columns a row carries when <c>--select</c> is absent.</param>
/// <param name="DefaultSort">The column rows are ordered by when <c>--sort</c> is absent.</param>
/// <param name="Example">A worked call without the project, for a refusal's <c>next</c> and the MCP description.</param>
public sealed record SubjectDescriptor(string Name, string Row, string Doc, IReadOnlyList<SubjectColumn> Columns,
    IReadOnlyList<string> DefaultSelect, string DefaultSort, string Example)
{
    /// <summary>The column named <paramref name="name"/>, or null; on <c>entries</c>, <c>form@ws</c>, <c>forms@ws</c>, <c>lexeme-form@ws</c> and <c>citation-form@ws</c> are columns for any writing system id; on <c>words</c>, <c>initial:n</c>, <c>final:n</c>, <c>twinN.*</c> and <c>parse@ws</c> resolve dynamically.</summary>
    public SubjectColumn? Find(string name) => Columns.FirstOrDefault(column => column.Name == name) ?? WritingSystemColumn(name) ?? WordsDynamicColumn(name);

    /// <summary>The concrete column named <paramref name="name"/> (excluding placeholder templates such as <c>initial:n</c>), or null.</summary>
    public SubjectColumn? FindConcrete(string name) => Find(name) is { Template: false } found ? found : null;

    /// <summary>The concrete column whose <see cref="SubjectColumn.EngineColumn"/> equals <paramref name="engineName"/>, or null.</summary>
    public SubjectColumn? FindByEngineName(string engineName) =>
        Columns.FirstOrDefault(column => !column.Template && column.EngineColumn == engineName) ?? WordsDynamicEngineColumn(engineName);

    /// <summary>The engine spelling of a subject column name (including <c>vs.</c> and <c>twinN.</c> forms).</summary>
    public string EngineColumn(string name)
    {
        if (Find(name) is { } found) return found.EngineColumn;
        if (name.StartsWith("vs.", StringComparison.Ordinal) && Find(name[3..]) is { } vsInner)
            return "vs." + vsInner.EngineColumn;
        return name;
    }

    /// <summary>The subject spelling of an engine column name (including <c>vs.</c> and <c>twinN.</c> forms).</summary>
    public string SubjectNameForEngine(string engineName)
    {
        if (FindByEngineName(engineName) is { } found) return found.Name;
        if (engineName.StartsWith("vs.", StringComparison.Ordinal) && FindByEngineName(engineName[3..]) is { } vsInner)
            return "vs." + vsInner.Name;
        return engineName;
    }

    /// <summary>The writing system id of a <c>form@ws</c>, <c>forms@ws</c>, <c>lexeme-form@ws</c> or <c>citation-form@ws</c> column name, or null.</summary>
    public static string? WritingSystemOf(string name)
    {
        var at = name.IndexOf('@');
        return at > 0 && at < name.Length - 1 && name[..at] is "form" or "forms" or "lexeme-form" or "citation-form" or "pronunciation" ? name[(at + 1)..] : null;
    }

    private SubjectColumn? WritingSystemColumn(string name) => Name == "entries" && WritingSystemOf(name) is { } ws
        ? name.StartsWith("forms@", StringComparison.Ordinal)
            ? new SubjectColumn(name, SubjectColumnKind.Multi, $"Each lexeme, alternate and variant form with its form read in writing system {ws}.", Preset: true)
            : name.StartsWith("lexeme-form@", StringComparison.Ordinal)
                ? new SubjectColumn(name, SubjectColumnKind.Text, $"IMoForm.Form of the lexeme form in writing system {ws}; empty when it has none.")
                : name.StartsWith("pronunciation@", StringComparison.Ordinal)
                    ? new SubjectColumn(name, SubjectColumnKind.Multi, $"The Pronunciation field (LexPronunciation.Form) of each pronunciation in writing system {ws}; a pronunciation with none is left out.")
                : name.StartsWith("citation-form@", StringComparison.Ordinal)
                    ? new SubjectColumn(name, SubjectColumnKind.Text, $"ILexEntry.CitationForm in writing system {ws}; empty when it has none.")
                    : new SubjectColumn(name, SubjectColumnKind.Multi, $"The lexeme form and every alternate form read in writing system {ws}; an allomorph with none is left out.")
        : null;

    private SubjectColumn? WordsDynamicColumn(string name)
    {
        if (Name != "words") return null;
        if (QuerySources.IsEdge(name, out var initial, out _))
            return Columns.FirstOrDefault(column => column.Name == (initial ? "initial:n" : "final:n")) is { } edge
                ? edge with { Name = name, Template = false }
                : null;
        if (TryTwinColumn(name, out var digits, out var part) &&
            Columns.FirstOrDefault(column => column.Name.StartsWith("twin.", StringComparison.Ordinal) && column.Name[5..] == part) is { } twin)
            return twin with { Name = name, EngineName = twin.EngineName is null ? null : "twin" + digits + "." + twin.EngineName[5..] };
        if (name.StartsWith("parse@", StringComparison.Ordinal) && name.Length > "parse@".Length &&
            Columns.FirstOrDefault(column => column.Name == "parse" && column.Preset) is { } parse)
            return parse with { Name = name };
        return null;
    }

    private SubjectColumn? WordsDynamicEngineColumn(string engineName)
    {
        if (Name != "words") return null;
        if (QuerySources.IsEdge(engineName, out var initial, out _))
            return Columns.FirstOrDefault(column => column.Name == (initial ? "initial:n" : "final:n")) is { } edge
                ? edge with { Name = engineName, Template = false }
                : null;
        if (TryTwinColumn(engineName, out var digits, out var part) &&
            Columns.FirstOrDefault(column => column.Name.StartsWith("twin.", StringComparison.Ordinal) && column.EngineColumn[5..] == part) is { } twin)
            return twin with { Name = "twin" + digits + "." + twin.Name[5..], EngineName = engineName };
        return null;
    }

    private static bool TryTwinColumn(string column, out string digits, out string part)
    {
        digits = "";
        part = "";
        if (!column.StartsWith("twin", StringComparison.Ordinal)) return false;
        var dot = column.IndexOf('.', StringComparison.Ordinal);
        if (dot < 4) return false;
        var span = column.AsSpan(4, dot - 4);
        if (span.Length > 0 && (!int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1 || span[0] == '0'))
            return false;
        digits = column[4..dot];
        part = column[(dot + 1)..];
        return part.Length > 0;
    }

    /// <summary>The columns a filter, group or sort may read.</summary>
    public IEnumerable<SubjectColumn> Queryable => Columns.Where(column => !column.Preset);

    /// <summary>The presets, in output order.</summary>
    public IEnumerable<SubjectColumn> Presets => Columns.Where(column => column.Preset);

    /// <summary>The plain columns a row can show via <c>--select</c>, in output order.</summary>
    public IEnumerable<SubjectColumn> Selectable => Columns.Where(column => column.CanSelect);

    /// <summary>The columns <c>--where</c> may filter on, in output order.</summary>
    public IEnumerable<SubjectColumn> Filterable => Columns.Where(column => column.CanFilter);

    /// <summary>The columns <c>--group</c> may group by, in output order.</summary>
    public IEnumerable<SubjectColumn> Groupable => Columns.Where(column => column.CanGroup);

    /// <summary>The columns <c>--sort</c> may order rows by, in output order.</summary>
    public IEnumerable<SubjectColumn> Sortable => Columns.Where(column => column.CanSort);
}

/// <summary>How a column name spells as a JSON key.</summary>
public static class SubjectNaming
{
    /// <summary>The camelCase of a kebab-case column name.</summary>
    public static string CamelCase(string name)
    {
        if (name.Contains('@')) return name;
        var text = new StringBuilder(name.Length);
        var upper = false;
        foreach (var c in name)
        {
            if (c is '-' or '_' or '.') { upper = true; continue; }
            text.Append(upper ? char.ToUpper(c, CultureInfo.InvariantCulture) : c);
            upper = false;
        }
        return text.ToString();
    }

    /// <summary>The container object (such as <c>vs</c> or <c>twin</c>) and property name a words column serializes to.</summary>
    public static (string? Container, string Name) Path(string column)
    {
        if (column.StartsWith("vs.", StringComparison.Ordinal)) return ("vs", CamelCase(column[3..]));
        if (column.StartsWith("twin", StringComparison.Ordinal))
        {
            var dot = column.IndexOf('.', StringComparison.Ordinal);
            if (dot >= 4 && (dot == 4 || int.TryParse(column.AsSpan(4, dot - 4), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && column[4] != '0'))
                return (column[..dot], CamelCase(column[(dot + 1)..]));
        }
        return (null, CamelCase(column));
    }
}

/// <summary>A subject's columns as JSON, for <c>--schema</c> and the MCP <c>schema</c> argument.</summary>
public static class SubjectSchema
{
    /// <summary>The subject, its columns with their kinds, its default select and presets.</summary>
    public static System.Text.Json.Nodes.JsonObject Describe(SubjectDescriptor subject) => new()
    {
        ["subject"] = subject.Name,
        ["row"] = subject.Row,
        ["doc"] = subject.Doc,
        ["defaultSelect"] = new System.Text.Json.Nodes.JsonArray([.. subject.DefaultSelect.Select(name => (System.Text.Json.Nodes.JsonNode)name)]),
        ["defaultSort"] = subject.DefaultSort,
        ["columns"] = new System.Text.Json.Nodes.JsonArray([.. subject.Queryable.Select(column =>
        {
            var node = new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = column.Name, ["key"] = column.Key, ["kind"] = column.Kind.ToString().ToLowerInvariant(), ["doc"] = column.Doc,
            };
            if (column.Values is { Count: > 0 } values)
                node["values"] = new System.Text.Json.Nodes.JsonArray([.. values.Select(value => (System.Text.Json.Nodes.JsonNode)value)]);
            return (System.Text.Json.Nodes.JsonNode)node;
        })]),
        ["presets"] = new System.Text.Json.Nodes.JsonArray([.. subject.Presets.Select(column => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            { ["name"] = "+" + column.Name, ["key"] = column.Key, ["doc"] = column.Doc })]),
    };
}
