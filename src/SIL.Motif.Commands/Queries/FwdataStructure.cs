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

    private readonly Dictionary<string, string> _stemClass = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _formClasses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _classParent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _msaPos = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _posDefaultClass = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _formOwner = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _ownerForms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _ruleFeats = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _msaClassRefs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _compoundOutputClasses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _posParent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _msaSlots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The inflection class a stem analysis gives its stem; null when it names none.</summary>
    public string? StemClassOf(string msa) => _stemClass.GetValueOrDefault(msa);

    /// <summary>The inflection classes an allomorph lists as the stems it attaches to, as listed (not expanded to subclasses).</summary>
    public IReadOnlyCollection<string> ClassesListedBy(string form) => _formClasses.TryGetValue(form, out var found) ? found : [];

    /// <summary>The part of speech a stem or inflectional analysis names; null when it names none.</summary>
    public string? PosOf(string msa) => _msaPos.GetValueOrDefault(msa);

    /// <summary>How many slots an analysis fills.</summary>
    public int SlotCountOf(string msa) => _msaSlots.TryGetValue(msa, out var found) ? found.Count : 0;

    /// <summary>The part of speech itself and the categories above it, nearest first.</summary>
    public IEnumerable<string> PosChain(string pos)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (string? current = pos; current is not null && seen.Add(current); current = _posParent.GetValueOrDefault(current))
        {
            if (!_pos.Contains(current)) { if (!string.Equals(current, pos, StringComparison.OrdinalIgnoreCase)) yield break; }
            yield return current;
        }
    }

    /// <summary>
    /// A class and the classes above it, nearest first. <paramref name="owners"/> reads each named class as owned by the given owner
    /// instead of its stored owner, which is how a reparent is costed before it is applied. A loop ends the chain.
    /// </summary>
    public IEnumerable<string> ClassChain(string id, IReadOnlyDictionary<string, string?>? owners = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (string? current = id; current is not null && KindOf(current) == InflectionClass && seen.Add(current);
            current = owners is not null && owners.TryGetValue(current, out var moved) ? moved : _classParent.GetValueOrDefault(current))
            yield return current;
    }

    /// <summary>Whether reading these owners gives a class an ancestor loop.</summary>
    public bool Loops(string id, IReadOnlyDictionary<string, string?> owners)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (string? current = id; current is not null && KindOf(current) == InflectionClass; current = owners.TryGetValue(current, out var moved) ? moved : _classParent.GetValueOrDefault(current))
            if (!seen.Add(current)) return true;
        return false;
    }

    /// <summary>Every inflection class the project holds.</summary>
    public IEnumerable<string> Classes => _kind.Where(item => item.Value == InflectionClass).Select(item => item.Key);

    /// <summary>The default inflection class of a part of speech, taken from the nearest category at or above it that names one; null when none does.</summary>
    public string? DefaultClassOf(string pos) => PosChain(pos).Select(item => _posDefaultClass.GetValueOrDefault(item)).FirstOrDefault(item => item is not null);

    /// <summary>The lists of classes the allomorph and the other allomorphs of its entry give, each separately: a circumfix takes its classes from one of its parts.</summary>
    public IEnumerable<IReadOnlyCollection<string>> ClassListsOf(string form)
    {
        var forms = new List<string> { form };
        if (_formOwner.TryGetValue(form, out var owner) && _ownerForms.TryGetValue(owner, out var siblings)) forms.AddRange(siblings.Where(item => !string.Equals(item, form, StringComparison.OrdinalIgnoreCase)));
        return forms.Select(ClassesListedBy).Where(list => list.Count > 0);
    }

    /// <summary>The classes a derivational analysis names as the stems it takes or the class it gives.</summary>
    public IReadOnlyCollection<string> ClassRefsOf(string msa) => _msaClassRefs.TryGetValue(msa, out var found) ? found : [];

    /// <summary>The classes the stem analyses of compound rules give a compound.</summary>
    public IReadOnlyCollection<string> CompoundOutputClasses => _compoundOutputClasses;

    /// <summary>Every part of speech the project holds.</summary>
    public IEnumerable<string> Categories => _pos;

    /// <summary>The phonological rules that require or exclude the class or a class below it; their ids.</summary>
    public IReadOnlyCollection<string> RulesNaming(string cls) => _ruleFeats.TryGetValue(cls, out var found) ? found : [];

    internal void Declare(string id, string kind) => _kind[id] = kind;

    internal void SetStemClass(string msa, string cls) => _stemClass[msa] = cls;

    internal void AddFormClass(string form, string cls) => Add(_formClasses, form, cls);

    internal void SetClassParent(string cls, string owner) => _classParent[cls] = owner;

    internal void SetPos(string msa, string pos) => _msaPos[msa] = pos;

    internal void AddClassRef(string msa, string cls) => Add(_msaClassRefs, msa, cls);

    internal void AddCompoundOutputClass(string cls) => _compoundOutputClasses.Add(cls);

    internal void SetDefaultClass(string pos, string cls) => _posDefaultClass[pos] = cls;

    internal void AddFormOwner(string form, string owner)
    {
        _formOwner[form] = owner;
        if (!_ownerForms.TryGetValue(owner, out var list)) _ownerForms[owner] = list = [];
        list.Add(form);
    }

    internal void AddRuleFeat(string cls, string rule) => Add(_ruleFeats, cls, rule);

    internal void DeclarePos(string pos) => _pos.Add(pos);

    internal void SetPosParent(string pos, string owner) => _posParent[pos] = owner;

    internal void AddMsaSlot(string msa, string slot) => Add(_msaSlots, msa, slot);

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
        var compoundRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stemMsaOwner = new List<(string Msa, string Owner)>();
        var featItem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ruleFeats = new List<(string Rule, string Feat)>();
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
            if (owner is { Length: > 0 } && cls.StartsWith("Mo", StringComparison.Ordinal) && (cls.EndsWith("Allomorph", StringComparison.Ordinal) || cls == "MoAffixProcess")) map.AddFormOwner(guid, owner);
            if (cls is "MoEndoCompound" or "MoExoCompound" or "MoCompoundRule") compoundRules.Add(guid);
            if (cls == "MoStemMsa" && owner is { Length: > 0 }) stemMsaOwner.Add((guid, owner));
            if (cls is "MoInflAffMsa" or "MoStemMsa" or "MoDerivAffMsa")
                Fields(reader, (name, ids) =>
                {
                    if (name == "Slots") { slotOfMsa.AddRange(ids.Select(id => (id, guid))); foreach (var id in ids) map.AddMsaSlot(guid, id); }
                    else if (name == "PartOfSpeech" && cls is "MoInflAffMsa" or "MoStemMsa" && ids.Count > 0) map.SetPos(guid, ids[0]);
                    else if (name == "InflectionClass" && cls == "MoStemMsa" && ids.Count > 0) { map.SetStemClass(guid, ids[0]); classOfMsa.AddRange(ids.Select(id => (id, guid))); }
                    else if (name is "InflectionClass" or "FromInflectionClass" or "ToInflectionClass") { classOfMsa.AddRange(ids.Select(id => (id, guid))); foreach (var id in ids) map.AddClassRef(guid, id); }
                });
            else if (cls.StartsWith("Mo", StringComparison.Ordinal) && (cls.EndsWith("Allomorph", StringComparison.Ordinal) || cls == "MoAffixProcess"))
                Fields(reader, (name, ids) => { if (name == "InflectionClasses") { classOfForm.AddRange(ids.Select(id => (id, guid))); foreach (var id in ids) map.AddFormClass(guid, id); } });
            else if (cls == "MoInflAffixSlot") { map.Declare(guid, StructureMap.Slot); reader.Skip(); }
            else if (cls == "MoInflAffixTemplate")
            {
                map.Declare(guid, StructureMap.Template);
                Fields(reader, (name, ids) => { if (name is "PrefixSlots" or "SuffixSlots" or "Slots") templateSlots.AddRange(ids.Select(id => (guid, id))); });
            }
            else if (cls == "MoInflClass")
            {
                map.Declare(guid, StructureMap.InflectionClass);
                if (owner is { Length: > 0 }) { parentOf[guid] = owner; map.SetClassParent(guid, owner); }
                reader.Skip();
            }
            else if (cls == "PartOfSpeech")
            {
                map.DeclarePos(guid);
                if (owner is { Length: > 0 }) map.SetPosParent(guid, owner);
                Fields(reader, (name, ids) => { if (name == "DefaultInflectionClass" && ids.Count > 0) map.SetDefaultClass(guid, ids[0]); });
            }
            else if (cls.StartsWith("Ph", StringComparison.Ordinal))
                Fields(reader, (name, ids) =>
                {
                    if (cls == "PhPhonRuleFeat" && name == "Item" && ids.Count > 0) featItem[guid] = ids[0];
                    else if (name is "ReqRuleFeats" or "ExclRuleFeats") foreach (var id in ids) ruleFeats.Add((owner is { Length: > 0 } ? owner : guid, id));
                });
            else reader.Skip();
        }
        foreach (var (rule, feat) in ruleFeats) if (featItem.TryGetValue(feat, out var item)) map.AddRuleFeat(item, rule);
        foreach (var (msa, _) in stemMsaOwner.Where(item => compoundRules.Contains(item.Owner)))
            if ((map.StemClassOf(msa) ?? (map.PosOf(msa) is { } pos ? map.DefaultClassOf(pos) : null)) is { } output) map.AddCompoundOutputClass(output);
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
