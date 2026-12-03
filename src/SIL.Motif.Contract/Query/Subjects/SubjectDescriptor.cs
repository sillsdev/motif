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
}

/// <summary>One column of a subject.</summary>
/// <param name="Name">The column's name as <c>--where</c>, <c>--group</c>, <c>--sort</c> and <c>--select</c> spell it, such as <c>morph-type</c>.</param>
/// <param name="Kind">How the column holds its value.</param>
/// <param name="Doc">What the LibLCM object has in this column.</param>
/// <param name="Preset">True for a column that is only read when <c>--select +name</c> asks for it, and that no filter, group or sort reads.</param>
public sealed record SubjectColumn(string Name, SubjectColumnKind Kind, string Doc, bool Preset = false)
{
    /// <summary>The JSON key of the column: its name in camelCase, as Motif JSON spells <c>morph-type</c> (<c>morphType</c>).</summary>
    public string Key => SubjectNaming.CamelCase(Name);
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
    /// <summary>The column named <paramref name="name"/>, or null.</summary>
    public SubjectColumn? Find(string name) => Columns.FirstOrDefault(column => column.Name == name);

    /// <summary>The columns a filter, group or sort may read.</summary>
    public IEnumerable<SubjectColumn> Queryable => Columns.Where(column => !column.Preset);

    /// <summary>The presets, in output order.</summary>
    public IEnumerable<SubjectColumn> Presets => Columns.Where(column => column.Preset);
}

/// <summary>How a column name spells as a JSON key.</summary>
public static class SubjectNaming
{
    /// <summary>The camelCase of a kebab-case column name.</summary>
    public static string CamelCase(string name)
    {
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
        ["columns"] = new System.Text.Json.Nodes.JsonArray([.. subject.Queryable.Select(column => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            { ["name"] = column.Name, ["key"] = column.Key, ["kind"] = column.Kind.ToString().ToLowerInvariant(), ["doc"] = column.Doc })]),
        ["presets"] = new System.Text.Json.Nodes.JsonArray([.. subject.Presets.Select(column => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            { ["name"] = "+" + column.Name, ["key"] = column.Key, ["doc"] = column.Doc })]),
    };
}
