using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.LCModel;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Host.Gdr;

/// <summary>
/// What <c>guide list</c> and <c>guide show</c> print from one Baseline, kept beside its folder so that they need not load
/// the project. The Baseline folder is sealed by its digest, so the file is a sibling named after it. It is disposable:
/// a read that finds no usable file, whatever the reason, answers null and the caller loads the project.
/// </summary>
/// <remarks>One JSON value per line: the header with the list, each distinct style set, then one section per record.</remarks>
public static class GuideReadFile
{
    private sealed record Header(string Build, string Project, GdrListResponse List, int StyleSets, int[] StyleOf);

    // Another build may read the project differently, so only the build that wrote a file reads it.
    private static readonly string Build = string.Join('.', Shaping().Select(assembly => assembly.ManifestModule.ModuleVersionId.ToString("N")));

    private static readonly JsonSerializerOptions Json = new() { Converters = { new Utf16Strings() } };

    // This assembly and every SIL assembly it can reach through our own, so that no hand-kept list can miss one.
    private static IEnumerable<Assembly> Shaping()
    {
        var root = typeof(GuideReadFile).Assembly;
        var found = new SortedDictionary<string, Assembly>(StringComparer.Ordinal) { [root.GetName().Name!] = root };
        var pending = new Stack<Assembly>([root]);
        while (pending.TryPop(out var from))
        {
            foreach (var reference in from.GetReferencedAssemblies())
            {
                var name = reference.Name!;
                if (!name.StartsWith("SIL.", StringComparison.Ordinal) || found.ContainsKey(name)) continue;
                var loaded = found[name] = Assembly.Load(reference);
                if (name.StartsWith("SIL.Motif.", StringComparison.Ordinal) || name.StartsWith("SIL.TextEditing", StringComparison.Ordinal))
                    pending.Push(loaded);
            }
        }
        return found.Values;
    }

    /// <summary>Where the file of the Baseline holding <paramref name="fwDataPath"/> is.</summary>
    public static string PathFor(string fwDataPath) => Path.GetDirectoryName(MachineScope.FullPath(fwDataPath)) + MotifDataPaths.GuideReadSuffix;

    /// <summary>The stored list, without the Baseline token and staleness, which each read states for itself; or null.</summary>
    public static GdrListResponse? TryList(string fwDataPath, string projectName) =>
        TryRead(fwDataPath, projectName, (header, _) => header.List);

    /// <summary>
    /// The stored whole section <paramref name="id"/> names, without token and staleness; or null, also when no section or more
    /// than one is named, so that the project's own read states the refusal.
    /// </summary>
    public static GdrShowResponse? TryShow(string fwDataPath, string projectName, string id) =>
        TryRead(fwDataPath, projectName, (header, reader) =>
        {
            var wanted = id.Normalize(NormalizationForm.FormD);
            var found = header.List.Records.Select((record, index) => (record, index))
                .Where(item => GdrReader.Matches(item.record.Abbreviation, item.record.Id, wanted)).ToArray();
            if (found.Length != 1) return null;
            var index = found[0].index;
            var styleSet = header.StyleOf[index];
            string? styles = null;
            for (var line = 0; line < header.StyleSets; line++)
            {
                var text = reader.ReadLine();
                if (line == styleSet) styles = text;
            }
            for (var line = 0; line < index; line++) reader.ReadLine();
            var section = reader.ReadLine();
            if (styles is null || section is null) return null;
            var shown = JsonSerializer.Deserialize<GdrShowResponse>(section, Json);
            return shown is null || shown.Record != found[0].record
                ? null
                : shown with { Styles = JsonSerializer.Deserialize<GdrStyle[]>(styles, Json)! };
        });

    /// <summary>
    /// Stores what the open Baseline copy shows of every section. A section that cannot be shown is left out, and a file
    /// that cannot be written is not left behind.
    /// </summary>
    public static void TryWrite(string fwDataPath, string projectName, LcmCache cache, GdrStyleCatalog styleCatalog)
    {
        var path = PathFor(fwDataPath);
        var temporary = Path.ChangeExtension(path, Guid.NewGuid().ToString("N") + MotifDataPaths.GuideReadSuffix);
        try
        {
            var list = new GdrListResponse(true, GdrReader.List(cache))
            {
                UsesOldListName = GdrReader.UsesOldListName(cache),
                Warnings = GdrReader.ListWarnings(cache),
            };
            var styleSets = new List<string>();
            var styleOf = new int[list.Records.Count];
            var sections = new string[list.Records.Count];
            for (var index = 0; index < sections.Length; index++)
            {
                GdrShowResponse? shown;
                try { shown = GdrReader.Show(cache, list.Records[index].Id, projectName, styleCatalog); }
                catch (GdrRefusalException)
                {
                    // Left out, so that the list is still stored and this section's read states the refusal.
                    (styleOf[index], sections[index]) = (-1, "");
                    continue;
                }
                if (shown is null) return;
                var styles = JsonSerializer.Serialize(shown.Styles, Json);
                styleOf[index] = styleSets.IndexOf(styles);
                if (styleOf[index] < 0)
                {
                    styleOf[index] = styleSets.Count;
                    styleSets.Add(styles);
                }
                sections[index] = JsonSerializer.Serialize(shown with { Styles = [] }, Json);
            }
            // No release of the Baseline passes this lease, so the file is never left beside a folder that has gone.
            using var held = AssessmentRunLock.AcquireForBaseline(fwDataPath, CancellationToken.None);
            if (!File.Exists(fwDataPath)) return;
            File.WriteAllLines(temporary, new[] { JsonSerializer.Serialize(new Header(Build, projectName, list, styleSets.Count, styleOf), Json) }
                .Concat(styleSets).Concat(sections));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    private static T? TryRead<T>(string fwDataPath, string projectName, Func<Header, StreamReader, T?> read) where T : class
    {
        try
        {
            var path = PathFor(fwDataPath);
            if (!File.Exists(path)) return null;
            using var reader = new StreamReader(path);
            var header = reader.ReadLine() is { } line ? JsonSerializer.Deserialize<Header>(line, Json) : null;
            return header is { List.Records: not null, StyleOf: not null } && header.Build == Build && header.Project == projectName &&
                header.StyleOf.Length == header.List.Records.Count
                ? read(header, reader)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    // Link data holds UTF-16 units that need not pair up, and JSON text would replace a lone one.
    private sealed class Utf16Strings : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) return reader.GetString();
            var units = new List<char>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) units.Add((char)reader.GetUInt16());
            return new string([.. units]);
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (IsWellFormed(value))
            {
                writer.WriteStringValue(value);
                return;
            }
            writer.WriteStartArray();
            foreach (var unit in value) writer.WriteNumberValue(unit);
            writer.WriteEndArray();
        }

        public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString()!;

        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WritePropertyName(value);

        private static bool IsWellFormed(string value)
        {
            for (var index = 0; index < value.Length; index++)
            {
                if (!char.IsSurrogate(value[index])) continue;
                if (index + 1 >= value.Length || !char.IsSurrogatePair(value[index], value[index + 1])) return false;
                index++;
            }
            return true;
        }
    }
}
