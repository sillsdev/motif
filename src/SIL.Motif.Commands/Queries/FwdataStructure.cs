using System.Xml;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The structural objects a project names and the analyses and forms that sit under each, read from the stored project for
/// <c>--what-if-draft</c>: an affix slot or template reaches the inflectional analyses that name it, and an inflection class reaches the
/// analyses that start, end or belong in it and the forms that list it, with its subclasses.
/// </summary>
internal sealed class StructureMap
{
    /// <summary>Object kinds this map knows.</summary>
    public const string Slot = "slot", Template = "template", InflectionClass = "inflection-class";

    private readonly Dictionary<string, string> _kind = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _msas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _forms = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The kind of a structural object; null when the id names none.</summary>
    public string? KindOf(string id) => _kind.TryGetValue(id, out var kind) ? kind : null;

    /// <summary>The analysis ids reached through the object.</summary>
    public IReadOnlyCollection<string> MsasOf(string id) => _msas.TryGetValue(id, out var found) ? found : [];

    /// <summary>The form ids reached through the object.</summary>
    public IReadOnlyCollection<string> FormsOf(string id) => _forms.TryGetValue(id, out var found) ? found : [];

    internal void Declare(string id, string kind) => _kind[id] = kind;

    internal void AddMsa(string id, string msa) => Add(_msas, id, msa);

    internal void AddForm(string id, string form) => Add(_forms, id, form);

    private static void Add(Dictionary<string, HashSet<string>> map, string id, string member)
    {
        if (!map.TryGetValue(id, out var set)) map[id] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        set.Add(member);
    }

    /// <summary>A map a test builds; each row is a slot, template or class and what it reaches.</summary>
    internal static StructureMap From(IEnumerable<(string Id, string Kind, IEnumerable<string> Msas, IEnumerable<string> Forms)> rows)
    {
        var map = new StructureMap();
        foreach (var (id, kind, msas, forms) in rows)
        {
            map.Declare(id, kind);
            foreach (var msa in msas) map.AddMsa(id, msa);
            foreach (var form in forms) map.AddForm(id, form);
        }
        return map;
    }

    /// <summary>Reads the map from the project file by streaming it; null with a reason when it cannot be read.</summary>
    public static StructureMap? Load(string path, out string? failure)
    {
        failure = null;
        try { return FwdataStructure.Read(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException or InvalidDataException or UnsupportedModelVersionException)
        {
            failure = $"The project '{path}' could not be read for its slots, templates and inflection classes: {exception.Message}";
            return null;
        }
    }
}

/// <summary>Streams a <c>.fwdata</c> file for the slots, templates, inflection classes and the analyses and forms that name them.</summary>
internal static class FwdataStructure
{
    public static StructureMap Read(string path)
    {
        var map = new StructureMap();
        var slotOfMsa = new List<(string Slot, string Msa)>();
        var classOfMsa = new List<(string Class, string Msa)>();
        var classOfForm = new List<(string Class, string Form)>();
        var templateSlots = new List<(string Template, string Slot)>();
        var parentOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit, CheckCharacters = false });
        reader.MoveToContent();
        if (reader.Name != "languageproject") throw new InvalidDataException("it is not a FieldWorks project file");
        var version = reader.GetAttribute("version");
        if (version != FwdataLexicon.SupportedVersion) throw new UnsupportedModelVersionException(version);
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Name != "rt") { reader.Read(); continue; }
            var cls = reader.GetAttribute("class") ?? "";
            var guid = reader.GetAttribute("guid") ?? "";
            var owner = reader.GetAttribute("ownerguid");
            if (cls is "MoInflAffMsa" or "MoStemMsa" or "MoDerivAffMsa")
                Fields(reader, (name, ids) =>
                {
                    if (name == "Slots") slotOfMsa.AddRange(ids.Select(id => (id, guid)));
                    else if (name is "InflectionClass" or "FromInflectionClass" or "ToInflectionClass") classOfMsa.AddRange(ids.Select(id => (id, guid)));
                });
            else if (cls.StartsWith("Mo", StringComparison.Ordinal) && (cls.EndsWith("Allomorph", StringComparison.Ordinal) || cls == "MoAffixProcess"))
                Fields(reader, (name, ids) => { if (name == "InflectionClasses") classOfForm.AddRange(ids.Select(id => (id, guid))); });
            else if (cls == "MoInflAffixSlot") { map.Declare(guid, StructureMap.Slot); reader.Skip(); }
            else if (cls == "MoInflAffixTemplate")
            {
                map.Declare(guid, StructureMap.Template);
                Fields(reader, (name, ids) => { if (name is "PrefixSlots" or "SuffixSlots" or "Slots") templateSlots.AddRange(ids.Select(id => (guid, id))); });
            }
            else if (cls == "MoInflClass")
            {
                map.Declare(guid, StructureMap.InflectionClass);
                if (owner is { Length: > 0 }) parentOf[guid] = owner;
                reader.Skip();
            }
            else reader.Skip();
        }
        foreach (var (slot, msa) in slotOfMsa) map.AddMsa(slot, msa);
        foreach (var (template, slot) in templateSlots)
            foreach (var msa in map.MsasOf(slot).ToList()) map.AddMsa(template, msa);
        // A class reaches what its subclasses reach, so each member goes to the class and its ancestors.
        foreach (var (cls, msa) in classOfMsa) foreach (var self in SelfAndAncestors(cls, parentOf, map)) map.AddMsa(self, msa);
        foreach (var (cls, form) in classOfForm) foreach (var self in SelfAndAncestors(cls, parentOf, map)) map.AddForm(self, form);
        return map;
    }

    private static IEnumerable<string> SelfAndAncestors(string id, Dictionary<string, string> parentOf, StructureMap map)
    {
        for (var current = id; current is not null && map.KindOf(current) == StructureMap.InflectionClass; current = parentOf.GetValueOrDefault(current))
            yield return current;
    }

    // Each child element of the object with the guids of its objsur children; other children are skipped.
    private static void Fields(XmlReader reader, Action<string, List<string>> each)
    {
        if (reader.IsEmptyElement) { reader.Read(); return; }
        reader.Read();
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType != XmlNodeType.Element) { reader.Read(); continue; }
            var name = reader.Name;
            var ids = new List<string>();
            if (reader.IsEmptyElement) { reader.Read(); continue; }
            reader.Read();
            while (reader.NodeType != XmlNodeType.EndElement)
            {
                if (reader.NodeType == XmlNodeType.Element) { if (reader.Name == "objsur") ids.Add(reader.GetAttribute("guid") ?? ""); reader.Skip(); }
                else reader.Read();
            }
            reader.Read();
            each(name, ids);
        }
        reader.Read();
    }
}
