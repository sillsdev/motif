using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Application;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Query.Subjects;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>One FieldWorks custom field of entries or senses, read as the column <c>custom:&lt;name&gt;</c>.</summary>
/// <param name="Column">The column name: <c>custom:</c> and the field's name in column spelling.</param>
/// <param name="Name">The field's name in FieldWorks.</param>
/// <param name="Flid">The field id in this cache.</param>
/// <param name="Type">The field's property type.</param>
/// <param name="Ws">The field's writing-system selector, from <c>GetFieldWs</c>.</param>
internal sealed record CustomColumn(string Column, string Name, int Flid, CellarPropertyType Type, int Ws = 0)
{
    /// <summary>How the column holds its value.</summary>
    public SubjectColumnKind Kind => Type switch
    {
        CellarPropertyType.Integer => SubjectColumnKind.Number,
        CellarPropertyType.ReferenceCollection or CellarPropertyType.ReferenceSequence => SubjectColumnKind.Multi,
        _ => SubjectColumnKind.Text,
    };
}

/// <summary>
/// The custom fields of a project as query columns. FieldWorks keeps them in the metadata cache: <c>GetFieldIds</c>, <c>IsCustom</c>,
/// <c>GetOwnClsName</c> and <c>GetFieldType</c> of <c>IFwMetaDataCacheManaged</c>, the same calls record export reads them with.
/// </summary>
internal static partial class CustomFieldColumns
{
    /// <summary>The prefix that keeps a custom column from colliding with a built-in one.</summary>
    public const string Prefix = "custom:";

    private static readonly Dictionary<string, string> OwnerClass = new(StringComparer.Ordinal) { ["entries"] = "LexEntry", ["senses"] = "LexSense" };

    [GeneratedRegex("(?<![\\p{L}\\p{N}._:@-])custom:[\\p{L}\\p{N}._:@-]+", RegexOptions.CultureInvariant)]
    private static partial Regex Named();

    [GeneratedRegex("\"(?:[^\"\\\\]|\\\\.)*\"", RegexOptions.CultureInvariant)]
    private static partial Regex Literal();

    [GeneratedRegex("[^\\p{L}\\p{N}._]+", RegexOptions.CultureInvariant)]
    private static partial Regex Unspellable();

    /// <summary>Whether <paramref name="subject"/> can have custom columns.</summary>
    public static bool Reads(string subject) => OwnerClass.ContainsKey(subject);

    /// <summary>A field's name in column spelling: lower case, each run of characters a column name cannot hold (a space, a slash) one hyphen.</summary>
    public static string Spell(string name) => Prefix + Unspellable().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');

    /// <summary>The custom columns the request names outside string literals, as typed.</summary>
    public static IReadOnlyList<string> Named(SubjectQuery query) =>
        [.. new[] { query.Where, query.Select, query.Sort, query.Having }.Concat(query.Group ?? [])
            .Where(text => !string.IsNullOrEmpty(text)).SelectMany(text => Named().Matches(Literal().Replace(text!, "\"\"")).Select(match => match.Value))
            .Distinct(StringComparer.Ordinal)];

    /// <summary><paramref name="text"/> with each custom column name outside a string literal replaced by <paramref name="respell"/> of it.</summary>
    public static string? Rewrite(string? text, Func<string, string> respell)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = new System.Text.StringBuilder();
        var from = 0;
        foreach (var literal in Literal().Matches(text).Cast<Match>().Append(null))
        {
            var end = literal?.Index ?? text.Length;
            result.Append(Named().Replace(text[from..end], match => respell(match.Value)));
            if (literal is null) break;
            result.Append(literal.Value);
            from = literal.Index + literal.Length;
        }
        return result.ToString();
    }

    /// <summary>The custom fields of the subject's class, supported ones as columns and the rest with the reason they are not.</summary>
    public static (IReadOnlyList<CustomColumn> Columns, IReadOnlyList<(string Name, string Reason)> Unsupported) Fields(LcmCache cache, string subject)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var columns = new List<CustomColumn>();
        var unsupported = new List<(string Name, string Reason)>();
        foreach (var flid in metadata.GetFieldIds().Where(flid => metadata.IsCustom(flid) && metadata.GetOwnClsName(flid) == OwnerClass[subject]).Order())
        {
            var name = metadata.GetFieldName(flid);
            var type = (CellarPropertyType)metadata.GetFieldType(flid);
            if (Spell(name) == Prefix) unsupported.Add((name, "its name has no letter or digit to spell a column from"));
            else if (Reason(type) is { } reason) unsupported.Add((name, reason));
            else columns.Add(new CustomColumn(Spell(name), name, flid, type, metadata.GetFieldWs(flid)));
        }
        foreach (var clash in columns.GroupBy(column => column.Column, StringComparer.Ordinal).Where(group => group.Count() > 1).ToList())
        {
            foreach (var column in clash) unsupported.Add((column.Name, $"its name spells the same column ({clash.Key}) as another custom field"));
            columns.RemoveAll(column => column.Column == clash.Key);
        }
        return (columns, unsupported);
    }

    private static string? Reason(CellarPropertyType type) => type switch
    {
        CellarPropertyType.String or CellarPropertyType.Unicode or CellarPropertyType.MultiString or CellarPropertyType.MultiUnicode
            or CellarPropertyType.Integer or CellarPropertyType.Boolean or CellarPropertyType.GenDate or CellarPropertyType.Time
            or CellarPropertyType.ReferenceAtomic or CellarPropertyType.ReferenceCollection or CellarPropertyType.ReferenceSequence => null,
        CellarPropertyType.OwningAtomic or CellarPropertyType.OwningCollection or CellarPropertyType.OwningSequence => "it owns objects, which a column cannot show",
        _ => $"its type {type} has no column reading",
    };

    /// <summary><paramref name="subject"/> with the custom columns <paramref name="columns"/> added after its own.</summary>
    public static SubjectDescriptor With(SubjectDescriptor subject, IEnumerable<CustomColumn> columns) => subject with
    {
        Columns = [.. subject.Columns, .. columns.Select(column => new SubjectColumn(column.Column, column.Kind,
            $"The custom field {column.Name} ({column.Type}); a reference reads as the item's name."))],
    };

    /// <summary>The value of the field on the object <paramref name="hvo"/>, null when it is empty.</summary>
    public static JsonNode? Read(LcmCache cache, int hvo, CustomColumn column)
    {
        var data = (ISilDataAccessManaged)cache.DomainDataByFlid;
        var flid = column.Flid;
        switch (column.Type)
        {
            case CellarPropertyType.Boolean: return data.get_BooleanProp(hvo, flid);
            case CellarPropertyType.Integer: return data.get_IntProp(hvo, flid);
            case CellarPropertyType.Unicode: return NonEmpty(data.get_UnicodeProp(hvo, flid));
            case CellarPropertyType.String: return NonEmpty(data.get_StringProp(hvo, flid)?.Text);
            case CellarPropertyType.MultiString:
            case CellarPropertyType.MultiUnicode:
                var multi = data.get_MultiStringProp(hvo, flid);
                return Selected(cache, column.Ws).Select(ws => NonEmpty(multi.get_String(ws)?.Text)).FirstOrDefault(text => text is not null);
            case CellarPropertyType.GenDate:
                return data.get_GenDateProp(hvo, flid) is { Year: not 0 } date ? date.ToLongString() : null;
            case CellarPropertyType.Time:
                var time = data.get_DateTime(hvo, flid);
                return time.Ticks == 0 ? null : DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            case CellarPropertyType.ReferenceAtomic:
                return data.get_ObjectProp(hvo, flid) is var held and not 0 ? ItemName(cache, held) : null;
            default:
                return new JsonArray([.. data.VecProp(hvo, flid).Select(target => ItemName(cache, target)).OfType<string>().Select(name => (JsonNode)name)]);
        }
    }

    private static string? NonEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>The writing systems a selector names, in the order FieldWorks tries them.</summary>
    private static IEnumerable<int> Selected(LcmCache cache, int selector)
    {
        var analysis = cache.LangProject.CurrentAnalysisWritingSystems.Select(system => system.Handle);
        var vernacular = cache.LangProject.CurrentVernacularWritingSystems.Select(system => system.Handle);
        return selector switch
        {
            > 0 => [selector],
            WritingSystemServices.kwsVern => [cache.DefaultVernWs],
            WritingSystemServices.kwsAnals => analysis,
            WritingSystemServices.kwsVerns => vernacular,
            WritingSystemServices.kwsAnalVerns => analysis.Concat(vernacular),
            WritingSystemServices.kwsVernAnals => vernacular.Concat(analysis),
            _ => [cache.DefaultAnalWs],
        };
    }

    private static string? ItemName(LcmCache cache, int hvo)
    {
        var item = cache.ServiceLocator.ObjectRepository.GetObject(hvo);
        return item is ICmPossibility possibility
            ? SIL.Motif.Projection.WritingSystemTextReader.BestAnalysis(cache, possibility.Name).Text is { Length: > 0 } name ? name : possibility.Name.AnalysisDefaultWritingSystem?.Text
            : item.ShortName;
    }
}

/// <summary>A query with the custom columns it reads.</summary>
/// <param name="Subject">The subject with those columns added.</param>
/// <param name="Query">The query with each column spelled as the subject names it.</param>
/// <param name="Columns">The columns to read.</param>
internal sealed record CustomRequest(SubjectDescriptor Subject, SubjectQuery Query, IReadOnlyList<CustomColumn> Columns);

/// <summary>Adds the custom columns a query reads to its subject; a name the project lacks fails with the custom fields it has.</summary>
internal static class CustomFieldRequests
{
    /// <summary>The subject with the custom columns <paramref name="query"/> names, the query spelled with their column names, and the columns to read.</summary>
    public static SIL.Motif.Contract.Commands.CommandOutcome<CustomRequest> Resolve(
        LcmCache cache, SubjectDescriptor subject, SubjectQuery query)
    {
        var named = CustomFieldColumns.Reads(subject.Name) ? CustomFieldColumns.Named(query) : [];
        if (named.Count == 0)
            return SIL.Motif.Contract.Commands.CommandOutcome<CustomRequest>.Success(new CustomRequest(subject, query, []));
        var (fields, unsupported) = CustomFieldColumns.Fields(cache, subject.Name);
        var used = new List<CustomColumn>();
        foreach (var typed in named)
        {
            var spelled = CustomFieldColumns.Spell(typed[CustomFieldColumns.Prefix.Length..]);
            var column = fields.FirstOrDefault(field => field.Column == spelled);
            if (column is not null)
            {
                if (!used.Contains(column)) used.Add(column);
                if (typed != column.Column) query = Respell(query, typed, column.Column);
                continue;
            }
            var refused = unsupported.FirstOrDefault(item => CustomFieldColumns.Spell(item.Name) == spelled);
            var listing = fields.Count == 0 && unsupported.Count == 0 ? $"the project has no custom field on {subject.Name}"
                : $"{subject.Name} custom columns: {string.Join(", ", fields.Select(field => field.Column))}"
                  + (unsupported.Count > 0 ? $"; not readable: {string.Join(", ", unsupported.Select(item => $"{item.Name} ({item.Reason})"))}" : "");
            return SubjectEngine.Refuse<CustomRequest>(subject, refused.Name is not null
                    ? $"{typed} cannot be read: the custom field {refused.Name} is not a column because {refused.Reason}."
                    : $"{typed} is not a custom field of {subject.Name}; {listing}.", "select",
                [.. fields.Select(field => field.Column)], $"{subject.Example} --select id,{fields.FirstOrDefault()?.Column ?? "custom:<name>"}");
        }
        return SIL.Motif.Contract.Commands.CommandOutcome<CustomRequest>.Success(
            new CustomRequest(CustomFieldColumns.With(subject, used), query, used));
    }

    private static SubjectQuery Respell(SubjectQuery query, string typed, string column)
    {
        string? Fix(string? text) => CustomFieldColumns.Rewrite(text, name => name == typed ? column : name);
        return query with { Where = Fix(query.Where), Select = Fix(query.Select), Sort = Fix(query.Sort), Having = Fix(query.Having),
            Group = query.Group?.Select(name => name == typed ? column : name).ToList() };
    }
}
