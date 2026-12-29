using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.DomainServices;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.RichText;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Projection;
using SIL.TextEditing.LCModel;
using SIL.TextEditing.Markdown;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>
/// Reads the issues from a saved project file without opening the project: it streams the file and keeps only the Notebook
/// records, their paragraphs and, when a text links to an object, what names that object. The tree it gives is the one
/// <see cref="MotifIssueReader"/> gives for the same project open in LibLCM.
/// </summary>
public static class MotifIssueFileReader
{
    private const string ModelVersion = "7000072";

    private static readonly Regex GuidText = new(
        "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The issues as saved, or null when the file is of another model version, which only LibLCM can read.</summary>
    /// <exception cref="SavedProjectChangedException">The file is incomplete, as one being written is.</exception>
    /// <exception cref="ProjectWritingSystemsUnavailableException">The project folder has no writing system store.</exception>
    public static MotifIssueTree? TryRead(string fwDataPath)
    {
        ArgumentNullException.ThrowIfNull(fwDataPath);
        FwDataProjectLoader.Init();
        using var stream = new FileStream(fwDataPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            1 << 16, FileOptions.SequentialScan);
        if (!SavedProjectFileCopier.CapturedFiles(fwDataPath).Any(file =>
                file.Relative.StartsWith("WritingSystemStore/", StringComparison.Ordinal)))
            throw ProjectWritingSystemsUnavailableException.MissingStore(fwDataPath);
        try
        {
            return new ProjectFile(stream, Path.GetFileNameWithoutExtension(fwDataPath)).Read();
        }
        catch (XmlException exception)
        {
            throw new SavedProjectChangedException($"The project file '{fwDataPath}' is incomplete: {exception.Message}", exception);
        }
    }

    // One open handle serves every pass, so all of them read the same save if a new one replaces it.
    private sealed class ProjectFile(FileStream stream, string projectName)
    {
        private readonly Dictionary<Guid, XElement> _objects = [];
        private readonly List<XElement> _customFields = [];
        private readonly Dictionary<(Type, string), bool> _classes = [];

        public MotifIssueTree? Read()
        {
            if (!Pass(element => Class(element) is "LangProject" or "RnResearchNbk" or "RnGenericRec" or "StText", complete: true))
                return null;
            var languageProject = _objects.Values.FirstOrDefault(element => Class(element) == "LangProject")
                ?? throw new XmlException("The file holds no language project.");
            var notebook = Targets(languageProject, "ResearchNotebook").Select(Find).FirstOrDefault(found => found is not null);
            if (notebook is null || !HasIssueFields()) return MotifIssueReader.Build([], null);

            var records = Targets(notebook, "Records").Select(Find).OfType<XElement>()
                .Where(record => CustomText(record, MotifIssueSchema.NumberField).Length > 0).ToList();
            if (records.Count == 0) return MotifIssueReader.Build([], null);

            var texts = records.SelectMany(record => new[] { "Description", "Discussion", "FurtherQuestions" }
                .SelectMany(field => Targets(record, field))).Select(Find).OfType<XElement>().ToList();
            Load(texts.SelectMany(text => Targets(text, "Paragraphs")));
            var paragraphs = texts.SelectMany(text => Targets(text, "Paragraphs")).Select(Find).OfType<XElement>().ToList();
            LoadLinked(paragraphs);

            var handles = new WritingSystemManager();
            var writingSystems = new FileWritingSystems(handles, languageProject);
            var text = new MotifIssueText(writingSystems,
                MotifMarkdownOptions.Create(writingSystems, paths: new FilePaths(this, writingSystems), projectName: projectName));
            var recordIds = _objects.Where(pair => Class(pair.Value) == "RnGenericRec").Select(pair => pair.Key).ToHashSet();

            IReadOnlyList<StoredParagraph> Paragraphs(XElement record, string field) =>
                Targets(record, field).Select(Find).OfType<XElement>().SelectMany(owned => Targets(owned, "Paragraphs"))
                    .Select(Find).OfType<XElement>().Where(paragraph => Class(paragraph) == "StTxtPara")
                    .Select(paragraph => Paragraph(paragraph, writingSystems)).ToArray();

            var stored = records.Select(record => new StoredIssue(
                Id(record), CustomText(record, MotifIssueSchema.NumberField),
                Text(record.Element("Title")?.Element("Str"), writingSystems),
                CustomText(record, MotifIssueSchema.StatusField, writingSystems),
                CustomText(record, MotifIssueSchema.ParentField, writingSystems),
                CustomText(record, MotifIssueSchema.PositionField, writingSystems),
                CustomText(record, MotifIssueSchema.DataField, writingSystems),
                Date(record, "DateCreated"), Date(record, "DateModified"),
                Targets(record, "SeeAlso").Where(recordIds.Contains).ToArray(),
                Paragraphs(record, "Description"), Paragraphs(record, "Discussion"), Paragraphs(record, "FurtherQuestions")))
                .ToList();
            return MotifIssueReader.Build(stored, text);
        }

        /// <summary>Keeps the objects <paramref name="wanted"/> accepts; false for another model version.</summary>
        private bool Pass(Func<XElement, bool> wanted, bool complete, HashSet<Guid>? remaining = null)
        {
            stream.Position = 0;
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CheckCharacters = false, CloseInput = false,
            };
            using var reader = XmlReader.Create(stream, settings);
            reader.MoveToContent();
            if (reader.LocalName != "languageproject") throw new XmlException("It is not a FieldWorks project file.");
            if (reader.GetAttribute("version") != ModelVersion) return false;
            reader.Read();
            var header = new XElement("rt");
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element) { reader.Read(); continue; }
                if (reader.LocalName == "AdditionalFields")
                {
                    var declared = (XElement)XNode.ReadFrom(reader);
                    if (complete) _customFields.AddRange(declared.Elements("CustomField"));
                    continue;
                }
                header.RemoveAttributes();
                header.SetAttributeValue("class", reader.GetAttribute("class"));
                header.SetAttributeValue("guid", reader.GetAttribute("guid"));
                if (reader.LocalName != "rt" || !wanted(header)) { reader.Skip(); continue; }
                var element = (XElement)XNode.ReadFrom(reader);
                _objects[Id(element)] = element;
                if (remaining is not null && remaining.Remove(Id(element)) && remaining.Count == 0 && !complete) break;
            }
            return true;
        }

        private void Load(IEnumerable<Guid> ids)
        {
            var remaining = ids.Where(id => !_objects.ContainsKey(id)).ToHashSet();
            if (remaining.Count == 0) return;
            Pass(element => remaining.Contains(Id(element)), complete: false, remaining);
        }

        // A link is written as the target's project path, which needs the target and whatever names it.
        private void LoadLinked(IReadOnlyList<XElement> paragraphs)
        {
            var targets = paragraphs.Elements("Contents").Descendants("Run").Attributes()
                .SelectMany(attribute => GuidText.Matches(Uri.UnescapeDataString(attribute.Value)))
                .Select(match => Guid.Parse(match.Value)).Where(id => !_objects.ContainsKey(id)).ToHashSet();
            if (targets.Count == 0) return;
            Pass(element => targets.Contains(Id(element)) || Is<ICmPossibility>(Class(element)) || Class(element) == "CmPossibilityList",
                complete: false);
            Load(targets.Select(Find).OfType<XElement>().Where(target => Class(target) == "LexEntry")
                .SelectMany(entry => Targets(entry, "LexemeForm")));
        }

        public XElement? Find(Guid id) => _objects.GetValueOrDefault(id);

        private bool HasIssueFields() => MotifIssueSchema.Fields.All(field =>
        {
            var found = _customFields.Where(custom => (string?)custom.Attribute("name") == field.Name).ToList();
            return found.Count == 1 &&
                (string?)found[0].Attribute("class") == MotifIssueSchema.DeclaringClass &&
                (string?)found[0].Attribute("type") == "String" &&
                (string?)found[0].Attribute("wsSelector") == WritingSystemServices.kwsAnal.ToString(CultureInfo.InvariantCulture) &&
                found[0].Attribute("destclass") is null or { Value: "0" } &&
                found[0].Attribute("listRoot") is null;
        });

        private static XElement? Custom(XElement record, string name) =>
            record.Elements("Custom").FirstOrDefault(custom => (string?)custom.Attribute("name") == name);

        private static string CustomText(XElement record, string name) =>
            string.Concat(Custom(record, name)?.Elements().Elements("Run").Select(run => run.Value) ?? []);

        private static string CustomText(XElement record, string name, FileWritingSystems writingSystems) =>
            Text(Custom(record, name)?.Elements().FirstOrDefault(), writingSystems);

        private static string Text(XElement? str, FileWritingSystems writingSystems) =>
            str is null ? "" : writingSystems.String(str).Text ?? "";

        private static StoredParagraph Paragraph(XElement paragraph, FileWritingSystems writingSystems)
        {
            var str = paragraph.Element("Contents")?.Element("Str");
            var rules = paragraph.Element("StyleRules")?.Element("Prop");
            return new StoredParagraph(str is null ? writingSystems.Empty() : writingSystems.String(str),
                rules is null ? null : writingSystems.Props(rules));
        }

        private static DateTime Date(XElement record, string name) =>
            record.Element(name)?.Attribute("val")?.Value is { } text
                ? DateTime.ParseExact(text, "yyyy-M-d H:m:s.fff", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).ToLocalTime()
                : default;

        public static string Class(XElement element) => (string?)element.Attribute("class") ?? "";

        private static Guid Id(XElement element) => Guid.Parse((string)element.Attribute("guid")!);

        public static IEnumerable<Guid> Targets(XElement element, string property) =>
            element.Elements(property).Elements("objsur").Select(Id);

        /// <summary>Whether LibLCM's class of this name is a <typeparamref name="T"/>.</summary>
        public bool Is<T>(string className)
        {
            if (_classes.TryGetValue((typeof(T), className), out var known)) return known;
            var found = typeof(T).Assembly.GetType("SIL.LCModel.DomainImpl." + className);
            return _classes[(typeof(T), className)] = found is not null && typeof(T).IsAssignableFrom(found);
        }
    }

    // The project's writing systems as its language project lists them; handles exist only for this read.
    private sealed class FileWritingSystems : IWritingSystemHandles, IWritingSystemMapper
    {
        private readonly WritingSystemManager _manager;
        private readonly string[] _known;

        public FileWritingSystems(WritingSystemManager manager, XElement languageProject)
        {
            _manager = manager;
            string[] Tags(string property) => languageProject.Element(property)?.Element("Uni")?.Value
                .Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            DefaultAnalysis = Tags("CurAnalysisWss").FirstOrDefault() ?? "en";
            DefaultVernacular = Tags("CurVernWss").FirstOrDefault() ?? DefaultAnalysis;
            _known = Tags("AnalysisWss").Concat(Tags("VernWss")).Concat([DefaultAnalysis, DefaultVernacular]).ToArray();
            foreach (var tag in _known) Register(tag);
        }

        public string DefaultAnalysis { get; }

        public string DefaultVernacular { get; }

        public bool IsKnown(string tag) => _known.Contains(tag, StringComparer.Ordinal);

        public int GetHandle(string wsId) => _manager.GetWsFromStr(wsId);

        public string GetId(int handle) => handle == 0 ? "" : _manager.GetStrFromWs(handle) ?? "";

        public ITsString String(XElement str) => TsStringSerializer.DeserializeTsStringFromXml(Registered(str), _manager);

        public ITsTextProps Props(XElement prop) => TsPropsSerializer.DeserializePropsFromXml(Registered(prop), _manager);

        public ITsString Empty() => TsStringUtils.EmptyString(GetHandle(DefaultAnalysis));

        private void Register(string tag) => _manager.GetOrSet(tag, out _);

        private XElement Registered(XElement element)
        {
            foreach (var tag in element.DescendantsAndSelf().Attributes("ws")) Register(tag.Value);
            return element;
        }
    }

    // The same paths the project's own resolver writes for an open project.
    private sealed class FilePaths(ProjectFile file, FileWritingSystems writingSystems) : IProjectPathResolver
    {
        public Guid? Resolve(ProjectPath path, out IReadOnlyList<Guid> candidates) =>
            throw new NotSupportedException("Reading a saved file resolves no project path.");

        public string? ToolOf(Guid guid) => file.Find(guid) is { } item && ProjectFile.Class(item) == "LexEntry" ? "lexiconEdit" : null;

        public ProjectPath? PathOf(Guid guid)
        {
            if (file.Find(guid) is not { } item) return null;
            var type = ProjectFile.Class(item);
            if (type == "LexEntry")
            {
                var name = Name(item, "CitationForm");
                if (name.Length == 0 && ProjectFile.Targets(item, "LexemeForm").Select(file.Find).FirstOrDefault() is { } form)
                    name = Name(form, "Form");
                var homograph = (int?)item.Element("HomographNumber")?.Attribute("val") ?? 0;
                return name.Length == 0 ? ProjectPath.ForObject(guid) : new ProjectPath(new[]
                {
                    new ProjectPathSegment("lexicon"), new ProjectPathSegment(name, homograph > 0 ? homograph : null),
                });
            }
            if (file.Is<IPhSegmentRule>(type))
            {
                var name = Name(item, "Name", writingSystems.DefaultAnalysis);
                return name.Length == 0 ? ProjectPath.ForObject(guid) : new ProjectPath(new[]
                {
                    new ProjectPathSegment("grammar"), new ProjectPathSegment("phonological-rules"), new ProjectPathSegment(name),
                });
            }
            if (type == "CmPossibilityList")
                return Name(item, "Name").Length == 0 ? ProjectPath.ForObject(guid) : new ProjectPath("lists", Name(item, "Name"));
            if (!file.Is<ICmPossibility>(type)) return ProjectPath.ForObject(guid);
            var segments = new List<ProjectPathSegment>();
            var at = item;
            while (at is not null && file.Is<ICmPossibility>(ProjectFile.Class(at)))
            {
                var step = Name(at, "Name");
                if (step.Length == 0) return ProjectPath.ForObject(guid);
                segments.Insert(0, new ProjectPathSegment(step));
                at = Guid.TryParse((string?)at.Attribute("ownerguid"), out var owner) ? file.Find(owner) : null;
            }
            if (at is null || ProjectFile.Class(at) != "CmPossibilityList" || Name(at, "Name").Length == 0)
                return ProjectPath.ForObject(guid);
            segments.Insert(0, new ProjectPathSegment(Name(at, "Name")));
            segments.Insert(0, new ProjectPathSegment("lists"));
            return new ProjectPath(segments);
        }

        // The first non-empty alternative: the preferred writing systems, then the others as stored.
        private string Name(XElement item, string property, string? first = null)
        {
            var alternatives = item.Element(property)?.Elements().ToList() ?? [];
            var order = first is null ? new[] { writingSystems.DefaultVernacular, writingSystems.DefaultAnalysis } : [first];
            var found = order.SelectMany(ws => alternatives.Where(alternative => (string?)alternative.Attribute("ws") == ws))
                .Concat(alternatives).Select(alternative => alternative.Value).FirstOrDefault(value => value.Length > 0) ?? "";
            return found.Normalize(System.Text.NormalizationForm.FormD);
        }
    }
}
