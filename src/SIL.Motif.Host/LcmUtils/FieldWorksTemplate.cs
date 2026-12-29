using System.Xml.Linq;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>FieldWorks' new-project template, which LibLCM ships and the build copies beside Motif.</summary>
public static class FieldWorksTemplate
{
    /// <summary>The folder holding <c>NewLangProj.fwdata</c> and <c>POS.xml</c>.</summary>
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Templates");

    // LibLCM needs a semantic domain file to create a project; Motif does not ship FieldWorks', so this is empty.
    private const string EmptySemanticDomainList = """
        <?xml version="1.0" encoding="utf-8"?>
        <LangProject><SemanticDomainList><CmPossibilityList>
        <IsSorted><Boolean val="true"/></IsSorted>
        <ItemClsid><Integer val="66"/></ItemClsid>
        <Depth><Integer val="127"/></Depth>
        <WsSelector><Integer val="-3"/></WsSelector>
        <Name><AUni ws="en">Semantic Domains</AUni></Name>
        <Abbreviation><AUni ws="en">Sem</AUni></Abbreviation>
        </CmPossibilityList></SemanticDomainList></LangProject>
        """;

    /// <summary>Writes into an empty <paramref name="folder"/> the files LibLCM creates a new project from.</summary>
    public static void PrepareForNewProject(string folder)
    {
        foreach (var name in new[] { "NewLangProj.fwdata", "POS.xml" })
            File.Copy(Path.Combine(Folder, name), Path.Combine(folder, name));
        File.WriteAllText(Path.Combine(folder, "SemDom.xml"), EmptySemanticDomainList);
    }

    private sealed record Slot(string Owner, string Property, Func<ILangProject, ICmPossibilityList?> Get,
        Action<ILangProject, ICmPossibilityList> Set);

    // The lists a LibLCM blank project lacks; every other list of the template is already in any project.
    private static readonly Slot[] Slots =
    [
        new("LangProject", "AffixCategories", p => p.AffixCategoriesOA, (p, l) => p.AffixCategoriesOA = l),
        new("LangProject", "Education", p => p.EducationOA, (p, l) => p.EducationOA = l),
        new("LangProject", "GenreList", p => p.GenreListOA, (p, l) => p.GenreListOA = l),
        new("LangProject", "People", p => p.PeopleOA, (p, l) => p.PeopleOA = l),
        new("LangProject", "Positions", p => p.PositionsOA, (p, l) => p.PositionsOA = l),
        new("LangProject", "Restrictions", p => p.RestrictionsOA, (p, l) => p.RestrictionsOA = l),
        new("LangProject", "Roles", p => p.RolesOA, (p, l) => p.RolesOA = l),
        new("LangProject", "Status", p => p.StatusOA, (p, l) => p.StatusOA = l),
        new("LangProject", "TextMarkupTags", p => p.TextMarkupTagsOA, (p, l) => p.TextMarkupTagsOA = l),
        new("LangProject", "TimeOfDay", p => p.TimeOfDayOA, (p, l) => p.TimeOfDayOA = l),
        new("LexDb", "References", p => p.LexDbOA.ReferencesOA, (p, l) => p.LexDbOA.ReferencesOA = l),
        new("DsDiscourseData", "ChartMarkers", p => p.DiscourseDataOA?.ChartMarkersOA,
            (p, l) => p.DiscourseDataOA.ChartMarkersOA = l),
        new("DsDiscourseData", "ConstChartTempl", p => p.DiscourseDataOA?.ConstChartTemplOA,
            (p, l) => p.DiscourseDataOA.ConstChartTemplOA = l),
    ];

    /// <summary>The names of the template's lists the project lacks altogether.</summary>
    public static IReadOnlyList<string> MissingLists(LcmCache cache) =>
        Slots.Where(slot => slot.Get(cache.LangProject) is null).Select(slot => slot.Property).ToArray();

    /// <summary>
    /// Adds each list the project lacks altogether, with the template's entries and ids; a list it has is not touched.
    /// Runs inside the caller's unit of work.
    /// </summary>
    public static void AddMissingLists(LcmCache cache)
    {
        var records = XDocument.Load(Path.Combine(Folder, "NewLangProj.fwdata")).Root!.Elements("rt")
            .ToDictionary(record => (string)record.Attribute("guid")!);
        var project = cache.LangProject;
        foreach (var slot in Slots)
        {
            if (slot.Get(project) is not null) continue;
            // Its factory takes no id, and FieldWorks adds it to an older project with a random one too.
            if (slot.Owner == "DsDiscourseData")
                project.DiscourseDataOA ??= cache.ServiceLocator.GetInstance<IDsDiscourseDataFactory>().Create();
            var owner = records.Values.Single(record => (string)record.Attribute("class")! == slot.Owner);
            var source = records[Owned(owner, slot.Property).Single()];
            var listGuid = Id(source);
            var name = source.Elements("Name").Elements().Single();
            var list = cache.ServiceLocator.GetInstance<ICmPossibilityListFactory>()
                .CreateUnowned(listGuid, name.Value, Handle(cache, (string)name.Attribute("ws")!));
            slot.Set(project, list);
            Fill(cache, source, list);
            foreach (var child in Owned(source, "Possibilities"))
                Add(cache, records, records[child], list, null);
        }
    }

    private static void Add(LcmCache cache, IReadOnlyDictionary<string, XElement> records, XElement source,
        ICmPossibilityList list, ICmPossibility? parent)
    {
        var services = cache.ServiceLocator;
        var id = Id(source);
        ICmPossibility item;
        switch ((string)source.Attribute("class")!)
        {
            case "CmPossibility":
                item = parent is null
                    ? services.GetInstance<ICmPossibilityFactory>().Create(id, list)
                    : services.GetInstance<ICmPossibilityFactory>().Create(id, parent);
                break;
            case "CmPerson":
                item = services.GetInstance<ICmPersonFactory>().Create(id, list);
                break;
            case "LexRefType":
                var relation = services.GetInstance<ILexRefTypeFactory>().Create(id, null);
                list.PossibilitiesOS.Add(relation);
                if (Number(source, "MappingType") is { } mapping) relation.MappingType = mapping;
                Set(cache, source, "ReverseName", relation.ReverseName);
                Set(cache, source, "ReverseAbbreviation", relation.ReverseAbbreviation);
                item = relation;
                break;
            case var other:
                throw new InvalidDataException($"The template list holds a {other}, which Motif cannot copy.");
        }
        Set(cache, source, "Name", item.Name);
        Set(cache, source, "Abbreviation", item.Abbreviation);
        Set(cache, source, "Description", item.Description);
        if (Number(source, "SortSpec") is { } sort) item.SortSpec = sort;
        if (Number(source, "ForeColor") is { } fore) item.ForeColor = fore;
        if (Number(source, "BackColor") is { } back) item.BackColor = back;
        if (Number(source, "UnderColor") is { } under) item.UnderColor = under;
        if (Number(source, "UnderStyle") is { } style) item.UnderStyle = style;
        if (Flag(source, "IsProtected") is { } kept) item.IsProtected = kept;
        foreach (var child in Owned(source, "SubPossibilities"))
            Add(cache, records, records[child], list, item);
    }

    private static void Fill(LcmCache cache, XElement source, ICmPossibilityList list)
    {
        Set(cache, source, "Name", list.Name);
        Set(cache, source, "Abbreviation", list.Abbreviation);
        Set(cache, source, "Description", list.Description);
        if (Number(source, "Depth") is { } depth) list.Depth = depth;
        if (Number(source, "ItemClsid") is { } items) list.ItemClsid = items;
        if (Number(source, "WsSelector") is { } selector) list.WsSelector = selector;
        if (Number(source, "PreventChoiceAboveLevel") is { } level) list.PreventChoiceAboveLevel = level;
        if (Number(source, "DisplayOption") is { } display) list.DisplayOption = display;
        if (Flag(source, "IsSorted") is { } sorted) list.IsSorted = sorted;
        if (Flag(source, "IsClosed") is { } closed) list.IsClosed = closed;
        if (Flag(source, "PreventDuplicates") is { } distinct) list.PreventDuplicates = distinct;
        if (Flag(source, "PreventNodeChoices") is { } leaves) list.PreventNodeChoices = leaves;
        if (Flag(source, "UseExtendedFields") is { } extended) list.UseExtendedFields = extended;
    }

    // The template's text stays in its own language, whichever analysis languages the project has.
    private static int Handle(LcmCache cache, string tag)
    {
        cache.ServiceLocator.WritingSystemManager.GetOrSet(tag, out var writingSystem);
        return writingSystem.Handle;
    }

    private static Guid Id(XElement record) => Guid.Parse((string)record.Attribute("guid")!);

    private static IEnumerable<string> Owned(XElement record, string property) =>
        record.Elements(property).Elements("objsur").Select(reference => (string)reference.Attribute("guid")!);

    private static int? Number(XElement record, string property) =>
        record.Element(property)?.Attribute("val") is { } value ? (int)value : null;

    private static bool? Flag(XElement record, string property) =>
        record.Element(property)?.Attribute("val") is { } value ? bool.Parse(value.Value) : null;

    private static void Set(LcmCache cache, XElement record, string property, IMultiAccessorBase target)
    {
        foreach (var alternative in record.Elements(property).Elements())
        {
            var ws = Handle(cache, (string)alternative.Attribute("ws")!);
            target.set_String(ws, TsStringUtils.MakeString(alternative.Value, ws));
        }
    }
}
