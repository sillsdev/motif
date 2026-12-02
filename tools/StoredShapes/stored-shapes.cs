#!/usr/bin/env dotnet
#:package Microsoft.Data.Sqlite@10.0.11
#:property PublishAot=false
// Adds the placeholdered JSON shapes of read-only store copies to the stored-record corpus (#1003).
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

var stores = new List<string>();
string? outDir = null;
var list = false;
var maxPerColumn = 12;
var maxBytes = 262144;
var maxRows = 50000;
string? allowedValues = null;
string? allowedKeys = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--store": stores.Add(args[++i]); break;
        case "--out": outDir = args[++i]; break;
        case "--list": list = true; break;
        case "--max-per-column": maxPerColumn = int.Parse(args[++i]); break;
        case "--max-bytes": maxBytes = int.Parse(args[++i]); break;
        case "--rows": maxRows = int.Parse(args[++i]); break;
        case "--allowed-values": allowedValues = args[++i]; break;
        case "--allowed-keys": allowedKeys = args[++i]; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}
if (stores.Count == 0 || (outDir is null && !list) || allowedValues is null || allowedKeys is null)
{
    Console.Error.WriteLine("usage: stored-shapes.cs --allowed-values <file> --allowed-keys <file> --store <copy.motif.db> [--store ...] (--out <dir> | --list) [--max-per-column N] [--max-bytes N] [--rows N]");
    return 2;
}

const int SignatureCap = 3000;
var allow = new Allowlist(allowedValues, allowedKeys);

// column -> signature -> (smallest row text, tag); the tag is a Jobs row's Kind
var rowsBySignature = new SortedDictionary<string, Dictionary<string, (string Text, string Tag)>>(StringComparer.Ordinal);
var scanned = new Dictionary<string, int>();
var skippedBig = new Dictionary<string, int>();
var schemas = new SortedSet<long>();

foreach (var store in stores)
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    db.Open();
    schemas.Add(Scalar(db, "PRAGMA user_version;"));
    foreach (var (key, select) in JsonColumns(db))
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = select + $" LIMIT {maxRows};";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var text = Decode(reader.GetValue(0));
            if (text is null) continue;
            JsonNode? node;
            try { node = JsonNode.Parse(text); } catch (JsonException) { continue; }
            if (node is not JsonObject and not JsonArray) continue;
            // A row's kind names its sample only when the product defines that kind; any other kind is "other".
            var tag = reader.FieldCount > 1 && reader.GetValue(1) is string kind && allow.IsValue(kind) ? kind : reader.FieldCount > 1 ? "other" : "";
            scanned[key] = scanned.GetValueOrDefault(key) + 1;
            var atoms = new SortedSet<string>(StringComparer.Ordinal);
            Walk(node, "", atoms);
            var signature = Hash(tag + "\n" + string.Join('\n', atoms));
            if (!rowsBySignature.TryGetValue(key, out var bySignature)) rowsBySignature[key] = bySignature = new();
            if (text.Length > maxBytes) { skippedBig[key] = skippedBig.GetValueOrDefault(key) + 1; continue; }
            if (bySignature.TryGetValue(signature, out var held) ? text.Length < held.Text.Length : bySignature.Count < SignatureCap)
                bySignature[signature] = (text, tag);
        }
    }
}

Console.WriteLine($"stores={stores.Count} schemas={string.Join(',', schemas)}");
var written = 0;
foreach (var (key, bySignature) in rowsBySignature)
{
    // Greedy cover: smallest rows first, keep one only if it adds a path, kind or object key set not yet covered.
    var covered = new HashSet<string>(StringComparer.Ordinal);
    var chosen = new List<(string Signature, string Text, string Tag)>();
    foreach (var (signature, row) in bySignature.OrderBy(pair => pair.Value.Text.Length).ThenBy(pair => pair.Key, StringComparer.Ordinal))
    {
        var atoms = new SortedSet<string>(StringComparer.Ordinal);
        Walk(JsonNode.Parse(row.Text)!, "", atoms);
        if (row.Tag.Length > 0) atoms.Add("kind:" + row.Tag);
        if (chosen.Count < maxPerColumn && atoms.Any(atom => !covered.Contains(atom)))
        {
            covered.UnionWith(atoms);
            chosen.Add((signature, row.Text, row.Tag));
        }
    }
    var directory = outDir is null ? null : Path.Combine(outDir, key);
    var known = directory is not null && Directory.Exists(directory)
        ? Directory.GetFiles(directory, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)).Select(n => n[(n.LastIndexOf('.') + 1)..]).ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>(StringComparer.Ordinal);
    var fresh = chosen.Where(c => !known.Contains(c.Signature)).ToList();
    Console.WriteLine($"{key}\trows={scanned[key]}\tshapes={bySignature.Count}\tcovering={chosen.Count}\tnew={fresh.Count}" +
        (skippedBig.TryGetValue(key, out var big) ? $"\tskippedOver{maxBytes}B={big}" : ""));
    if (directory is null) continue;
    foreach (var (signature, text, tag) in fresh)
    {
        Directory.CreateDirectory(directory);
        var anonymised = new Anonymiser(allow).Run(JsonNode.Parse(text)!);
        var leaks = Anonymiser.Leaks(anonymised, allow).ToList();
        if (leaks.Count > 0)
        {
            Console.Error.WriteLine($"{key}/{signature}: the anonymiser left {leaks.Count} unplaceholdered values, first {leaks[0]}; nothing written");
            return 3;
        }
        File.WriteAllText(Path.Combine(directory, (tag.Length > 0 ? tag + "." : "") + signature + ".json"), anonymised.ToJsonString() + "\n");
        written++;
    }
}
Console.WriteLine($"written={written}");
return 0;

static long Scalar(SqliteConnection db, string sql)
{
    using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(cmd.ExecuteScalar());
}

static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();

static bool IsMap(JsonObject o) => o.Count > 64 || o.Any(p => !Regex.IsMatch(p.Key, "^[A-Za-z][A-Za-z0-9_]*$"));

// Every TEXT or BLOB column of a real table whose first rows hold JSON.
static IEnumerable<(string Key, string Select)> JsonColumns(SqliteConnection db)
{
    var tables = new List<string>();
    using (var cmd = db.CreateCommand())
    {
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) tables.Add(reader.GetString(0));
    }
    foreach (var table in tables)
    {
        var columns = new List<string>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"SELECT name FROM pragma_table_info('{table}') WHERE upper(type) IN ('TEXT', 'BLOB', '') ORDER BY cid;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(0));
        }
        foreach (var column in columns)
        {
            using var probe = db.CreateCommand();
            probe.CommandText = $"SELECT \"{column}\" FROM \"{table}\" WHERE \"{column}\" IS NOT NULL LIMIT 8;";
            using var reader = probe.ExecuteReader();
            var holdsJson = false;
            while (!holdsJson && reader.Read())
                holdsJson = Decode(reader.GetValue(0)) is { Length: > 1 } text && (text[0] is '{' or '[') && Parses(text);
            if (holdsJson && !(table == "AssessmentWordPayloads" && column == "Payload"))
                yield return ($"{table}.{column}", $"SELECT \"{column}\"{(table == "Jobs" ? ", Kind" : "")} FROM \"{table}\" WHERE \"{column}\" IS NOT NULL");
        }
    }
    // AssessedWords holds payload hashes, so each payload column is read through the payload table.
    if (tables.Contains("AssessedWords") && tables.Contains("AssessmentWordPayloads"))
        foreach (var column in new[] { "MorphologyJson", "CorrectnessJson", "ReadingGradesJson", "AnalysisComparisonJson", "MissedApprovedJson" })
            yield return ($"AssessedWords.{column}", $"SELECT p.Payload FROM AssessedWords w JOIN AssessmentWordPayloads p ON p.Hash = w.{column}");

    static bool Parses(string text)
    {
        try { return JsonNode.Parse(text) is JsonObject or JsonArray; } catch (JsonException) { return false; }
    }
}

// TEXT as is; BLOB through Brotli or GZip when it is compressed, else as UTF-8.
static string? Decode(object value)
{
    if (value is string text) return text;
    if (value is not byte[] bytes) return null;
    foreach (var open in new Func<Stream, Stream>[]
    {
        s => new BrotliStream(s, CompressionMode.Decompress),
        s => new GZipStream(s, CompressionMode.Decompress),
    })
    {
        try
        {
            using var input = new MemoryStream(bytes);
            using var stream = open(input);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
            var result = reader.ReadToEnd();
            if (result.Length > 0 && result[0] is '{' or '[') return result;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or DecoderFallbackException or InvalidOperationException) { }
    }
    try { return new UTF8Encoding(false, true).GetString(bytes); } catch (DecoderFallbackException) { return null; }
}

// Collects coverage atoms: "path:kind" for every value and "path={keys}" for every object.
void Walk(JsonNode? node, string path, SortedSet<string> atoms)
{
    switch (node)
    {
        case null: atoms.Add($"{path}:null"); break;
        case JsonObject o:
            atoms.Add($"{path}:object");
            if (IsMap(o))
            {
                atoms.Add($"{path}=*");
                foreach (var (_, child) in o) Walk(child, path + "/*", atoms);
            }
            else
            {
                atoms.Add($"{path}={{{string.Join(',', o.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))}}}");
                foreach (var (name, child) in o) Walk(child, path + "/" + name, atoms);
            }
            break;
        case JsonArray a:
            atoms.Add($"{path}:array");
            foreach (var child in a) Walk(child, path + "[]", atoms);
            break;
        case JsonValue v:
            if (v.TryGetValue<string>(out _)) atoms.Add($"{path}:string");
            else if (v.TryGetValue<bool>(out _)) atoms.Add($"{path}:bool");
            else atoms.Add($"{path}:number");
            break;
    }
}

// Words the product defines (allowed-values.txt) and its property names (allowed-keys.txt).
sealed class Allowlist
{
    private readonly HashSet<string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    public Allowlist(string valuesFile, string keysFile)
    {
        foreach (var line in File.ReadLines(valuesFile).Where(l => l.Length > 0 && l[0] != (char)35)) { var word = line.Split((char)9)[0]; _values.Add(Token.IsMatch(word) ? Normalise(word) : word); }
        foreach (var line in File.ReadLines(keysFile).Where(l => l.Length > 0 && l[0] != '#')) _keys.Add(line.Trim());
    }

    public static string Normalise(string value) => value.Replace("-", "").Replace("_", "").ToLowerInvariant();

    private static readonly Regex Token = new("^[A-Za-z][A-Za-z0-9_.:-]*$");

    public bool IsValue(string value) => value.Length >= 2 && _values.Contains(Token.IsMatch(value) ? Normalise(value) : value);

    public bool IsKey(string key) => key.Length > 0 && _keys.Contains(char.ToUpperInvariant(key[0]) + key[1..]);
}

// Default-deny: only words the product defines stay; every other value becomes a placeholder.
sealed class Anonymiser(Allowlist allow)
{
    private readonly Dictionary<string, string> _mapped = new(StringComparer.Ordinal);

    public JsonNode Run(JsonNode node) => Visit(node, "")!;

    private JsonNode? Visit(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject o:
                var result = new JsonObject();
                var map = IsMap(o);
                var dataKeys = 0;
                foreach (var (name, child) in o)
                {
                    // Keys that are not a product's property names are data (dictionary entries); at most two are kept.
                    if ((map || !allow.IsKey(name)) && ++dataKeys > 2) continue;
                    var key = allow.IsKey(name) && !map || allow.IsValue(name) ? name : Replace(name);
                    result[key] = Visit(child, path + "/" + name);
                }
                return result;
            case JsonArray a:
                // At most two elements, the first of each distinct shape before repeats.
                var picked = new SortedSet<int>();
                var shapes = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < a.Count && picked.Count < Cap(path); i++)
                    if (shapes.Add(Shape(a[i]))) picked.Add(i);
                for (var i = 0; i < a.Count && picked.Count < Cap(path); i++) picked.Add(i);
                var array = new JsonArray();
                foreach (var i in picked) array.Add(Visit(a[i], path + "[]"));
                return array;
            case JsonValue v when v.TryGetValue<string>(out var s):
                return JsonValue.Create(Replace(s));
            case JsonValue v when v.TryGetValue<bool>(out _):
                return v.DeepClone();
            case JsonValue v:
                var raw = v.ToJsonString();
                var negative = raw.StartsWith('-');
                var fractional = raw.AsSpan().IndexOfAny('.', 'e', 'E') >= 0;
                return fractional ? JsonValue.Create(negative ? -1.5 : 1.5) : JsonValue.Create(negative ? -1 : 1);
            default:
                return null;
        }
    }

    // ReportView.Validate requires exactly five flag-evidence entries, so that list keeps five.
    public static int Cap(string path) => path.EndsWith("/flagEvidence", StringComparison.Ordinal) ? 5 : 2;

    private static string Shape(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(',', o.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal)),
        JsonArray => "[",
        null => "null",
        _ => node.GetValueKind().ToString(),
    };

    public static string EntityId(int n) => Convert.ToBase64String(new Guid(n, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]).ToByteArray())[..22].Replace('+', '-').Replace('/', '_');

    private static readonly Regex GuidShape = new("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");
    private static readonly Regex DigestShape = new("^(sha256:)?[0-9a-fA-F]{16,}$");
    private static readonly Regex DateShape = new(@"^\d{4}-\d{2}-\d{2}([T ][\d:.]+(Z|[+-]\d{2}:\d{2})?)?$");

    private string Replace(string value)
    {
        if (value.Length == 0) return value;
        if (allow.IsValue(value)) return value;
        if (_mapped.TryGetValue(value, out var existing)) return existing;
        var n = _mapped.Count + 1;
        string replacement;
        if (GuidShape.IsMatch(value)) replacement = new Guid(n, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]).ToString();
        else if (DigestShape.IsMatch(value))
        {
            var prefix = value.StartsWith("sha256:", StringComparison.Ordinal) ? "sha256:" : "";
            replacement = prefix + n.ToString("x").PadLeft(value.Length - prefix.Length, '0');
        }
        else if (DateShape.IsMatch(value)) replacement = "2026-01-01" + Regex.Replace(value[10..], @"\d", "0");
        else if (Regex.IsMatch(value, @"^-?\d+(\.\d+)?$")) replacement = "1";
        else if (Regex.IsMatch(value, @"^(\d+\.)?\d{1,2}:\d{2}:\d{2}(\.\d+)?$")) replacement = "00:00:01";
        else replacement = EntityId(n);
        _mapped[value] = replacement;
        return replacement;
    }

    private static bool IsMap(JsonObject o) => o.Count > 64 || o.Any(p => !Regex.IsMatch(p.Key, "^[A-Za-z][A-Za-z0-9_]*$"));

    // Anything the anonymiser could not have produced: an unplaceholdered string or number.
    public static IEnumerable<string> Leaks(JsonNode? node, Allowlist allow, string path = "")
    {
        switch (node)
        {
            case JsonObject o:
                if (o.Count(p => !allow.IsKey(p.Key)) > 2) yield return $"{path}: more than two dictionary entries";
                foreach (var (name, child) in o)
                {
                    if (!IsPlaceholder(name) && !allow.IsKey(name) && !allow.IsValue(name)) yield return $"{path}/<key {name}>";
                    foreach (var leak in Leaks(child, allow, path + "/" + name)) yield return leak;
                }
                break;
            case JsonArray a:
                if (a.Count > Cap(path)) yield return $"{path}: {a.Count} elements";
                foreach (var child in a)
                    foreach (var leak in Leaks(child, allow, path + "[]")) yield return leak;
                break;
            case JsonValue v when v.TryGetValue<string>(out var s):
                if (!IsPlaceholder(s) && !allow.IsValue(s)) yield return $"{path}: {s}";
                break;
            case JsonValue v when v.TryGetValue<bool>(out _): break;
            case JsonValue v:
                if (v.ToJsonString() is not ("1" or "-1" or "1.5" or "-1.5")) yield return $"{path}: number {v.ToJsonString()}";
                break;
        }
    }

    // A placeholder is a counter in a fixed template that no real id, digest or date fits.
    public static bool IsPlaceholder(string s)
    {
        if (s.Length == 0 || s is "1" or "00:00:01") return true;
        if (Regex.IsMatch(s, "^[0-9a-f]{8}-0000-0000-0000-000000000001$") && Convert.ToInt32(s[..8], 16) < 1000000) return true;
        if (Regex.IsMatch(s, "^(sha256:)?0{10,}[0-9a-f]{1,6}$")) return true;
        if (Regex.IsMatch(s, @"^2026-01-01([T ][0:.]+(Z|[+-]00:00)?)?$")) return true;
        if (Regex.IsMatch(s, "^[A-Za-z0-9_-]{22}$"))
        {
            var bytes = Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/') + "==");
            return bytes.Length == 16 && bytes[4..15].All(b => b == 0) && bytes[15] == 1 && bytes[3] == 0;
        }
        return false;
    }
}
