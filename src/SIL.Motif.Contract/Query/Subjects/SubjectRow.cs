using System.Globalization;
using System.Text.Json.Nodes;

namespace SIL.Motif.Contract.Query.Subjects;

/// <summary>One row of a subject: the JSON value of each column the reader computed, and the flat texts a filter reads.</summary>
public sealed class SubjectRow
{
    private readonly Dictionary<string, IReadOnlyList<string>> _flat = new(StringComparer.Ordinal);

    /// <summary>Creates a row.</summary>
    /// <param name="id">The id of the LibLCM object, the row's tie-break.</param>
    /// <param name="values">The JSON value of each computed column, by column name.</param>
    /// <param name="flats">The texts a filter reads in a column whose JSON value is shown differently, such as a joined label; by column name.</param>
    public SubjectRow(string id, IReadOnlyDictionary<string, JsonNode?> values, IReadOnlyDictionary<string, IReadOnlyList<string>>? flats = null)
    {
        Id = id;
        Values = values;
        if (flats is not null) foreach (var (column, texts) in flats) _flat[column] = texts;
    }

    /// <summary>Creates a row whose JSON values are built each time they are read, so a result of many rows holds no JSON tree per row.</summary>
    /// <param name="id">The id of the LibLCM object, the row's tie-break.</param>
    /// <param name="values">Builds the JSON value of each computed column, by column name; the caller owns the nodes it returns.</param>
    public SubjectRow(string id, Func<IReadOnlyDictionary<string, JsonNode?>> values)
    {
        Id = id;
        _build = values;
    }

    private readonly Func<IReadOnlyDictionary<string, JsonNode?>>? _build;
    private bool _flatFilled;
    private readonly IReadOnlyDictionary<string, JsonNode?>? _values;

    /// <summary>The id of the LibLCM object.</summary>
    public string Id { get; }

    /// <summary>The JSON value of each computed column, by column name; a row made with a builder returns fresh nodes on every read.</summary>
    public IReadOnlyDictionary<string, JsonNode?> Values
    {
        get => _values ?? _build!();
        private init => _values = value;
    }

    /// <summary>Whether <see cref="Values"/> returns nodes nothing else holds, so a writer may take them without a copy.</summary>
    public bool ValuesAreFresh => _build is not null;

    /// <summary>The texts a filter, group or sort reads in <paramref name="column"/>: none for null, each item of a list, an object's id and name.</summary>
    public IReadOnlyList<string> Flat(string column)
    {
        if (_flat.TryGetValue(column, out var cached)) return cached;
        if (_build is not null && !_flatFilled)
        {
            // One build fills every column's texts, then its tree is dropped.
            _flatFilled = true;
            foreach (var (name, value) in _build())
            {
                if (_flat.ContainsKey(name)) continue;
                var texts = new List<string>();
                Collect(value, texts);
                _flat[name] = texts;
            }
            if (_flat.TryGetValue(column, out cached)) return cached;
        }
        var items = new List<string>();
        if (Values.TryGetValue(column, out var node)) Collect(node, items);
        return _flat[column] = items;
    }

    private static void Collect(JsonNode? node, List<string> items)
    {
        switch (node)
        {
            case null: return;
            case JsonArray array:
                foreach (var item in array) Collect(item, items);
                return;
            case JsonObject obj:
                foreach (var key in new[] { "id", "name" })
                    if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0) items.Add(text);
                return;
            case JsonValue scalar:
                if (scalar.TryGetValue<string>(out var s)) { if (s.Length > 0) items.Add(s); }
                else if (scalar.TryGetValue<bool>(out var b)) items.Add(b ? "true" : "false");
                else if (scalar.TryGetValue<long>(out var l)) items.Add(l.ToString(CultureInfo.InvariantCulture));
                else if (scalar.TryGetValue<int>(out var i)) items.Add(i.ToString(CultureInfo.InvariantCulture));
                else items.Add(scalar.ToJsonString());
                return;
        }
    }
}
