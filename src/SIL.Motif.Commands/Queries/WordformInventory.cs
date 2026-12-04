using System.Text;
using System.Xml;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The wordforms of one project: each wordform's spelling in the project's default vernacular writing system, and every
/// spelling it holds in any writing system. Read by streaming the <c>.fwdata</c> XML, as <see cref="FwdataLexicon"/> does.
/// </summary>
internal sealed class WordformInventory
{
    private readonly Dictionary<string, string> _main = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _any = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _byMain = new(StringComparer.Ordinal);

    /// <summary>The default vernacular writing system tag; empty when the project names none.</summary>
    public string DefaultWritingSystem { get; private init; } = "";

    /// <summary>Every wordform's guid.</summary>
    public IEnumerable<string> Guids => _main.Keys;

    /// <summary>Wordforms by guid.</summary>
    public int Count => _main.Count;

    /// <summary>The wordform's spelling in the default vernacular writing system, falling back to its first spelling; null for an unknown guid.</summary>
    public string? FormOf(string guid) => _main.GetValueOrDefault(guid);

    /// <summary>The wordform whose main spelling is <paramref name="form"/>; null when none.</summary>
    public string? GuidByMainForm(string form) => _byMain.GetValueOrDefault(Norm(form));

    /// <summary>The wordforms that hold <paramref name="form"/> as a spelling in any writing system.</summary>
    public IReadOnlyList<string> GuidsByAnyForm(string form) => _any.GetValueOrDefault(Norm(form)) is { } found ? found : [];

    /// <summary>Whether the guid is a wordform of the project.</summary>
    public bool Has(string guid) => _main.ContainsKey(guid);

    /// <summary>Builds an inventory from wordforms; a test supplies them. Each wordform lists its spellings by writing system tag.</summary>
    internal static WordformInventory From(string defaultWritingSystem, IEnumerable<(string Guid, IReadOnlyList<(string Ws, string Text)> Forms)> wordforms)
    {
        var inventory = new WordformInventory { DefaultWritingSystem = defaultWritingSystem };
        foreach (var (guid, forms) in wordforms) inventory.Add(guid, forms, defaultWritingSystem);
        return inventory;
    }

    private void Add(string guid, IReadOnlyList<(string Ws, string Text)> forms, string defaultWs)
    {
        var present = forms.Where(form => form.Text.Length > 0).ToList();
        if (present.Count == 0) return;
        var main = present.FirstOrDefault(form => form.Ws == defaultWs) is { Text.Length: > 0 } chosen ? chosen : present[0];
        _main[guid] = main.Text;
        _byMain[Norm(main.Text)] = guid;
        foreach (var form in present)
        {
            if (!_any.TryGetValue(Norm(form.Text), out var guids)) _any[Norm(form.Text)] = guids = [];
            if (!guids.Contains(guid)) guids.Add(guid);
        }
    }

    private static string Norm(string text) => text.Normalize(NormalizationForm.FormC);

    /// <summary>Reads the wordforms of a project file. Throws <see cref="NotAProjectFileException"/> when the file is not a FieldWorks project.</summary>
    public static WordformInventory Read(string path)
    {
        var raw = new List<(string, IReadOnlyList<(string, string)>)>();
        var vernacular = new List<string>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit, CheckCharacters = false });
            reader.MoveToContent();
            if (reader.Name != "languageproject") throw new NotAProjectFileException(path);
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Name != "rt") { reader.Read(); continue; }
                var cls = reader.GetAttribute("class") ?? "";
                var guid = reader.GetAttribute("guid") ?? "";
                if (cls == "WfiWordform") raw.Add((guid, ReadForm(reader)));
                else if (cls == "LangProject") Children(reader, (name, r) =>
                {
                    if (name == "CurVernWss") Children(r, (_, inner) => vernacular.AddRange(inner.ReadElementContentAsString().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
                    else r.Skip();
                });
                else reader.Read();
            }
        }
        catch (XmlException) { throw new NotAProjectFileException(path); }
        return From(vernacular.FirstOrDefault() ?? "", raw);
    }

    private static List<(string, string)> ReadForm(XmlReader reader)
    {
        var forms = new List<(string, string)>();
        Children(reader, (name, r) =>
        {
            if (name == "Form")
                Children(r, (alternative, inner) =>
                {
                    if (alternative == "AUni") { var ws = inner.GetAttribute("ws") ?? ""; forms.Add((ws, inner.ReadElementContentAsString())); }
                    else inner.Skip();
                });
            else r.Skip();
        });
        return forms;
    }

    private static void Children(XmlReader reader, Action<string, XmlReader> each)
    {
        if (reader.IsEmptyElement) { reader.Read(); return; }
        reader.Read();
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType == XmlNodeType.Element) each(reader.Name, reader); else reader.Read();
        }
        reader.Read();
    }
}

/// <summary>The file is not a FieldWorks project, so it holds no wordforms to pair by.</summary>
internal sealed class NotAProjectFileException(string path) : Exception($"'{path}' is not a FieldWorks project file.");
