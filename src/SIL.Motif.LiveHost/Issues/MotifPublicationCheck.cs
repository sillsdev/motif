using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>One issue a project file holds, and what it holds besides what a published copy may keep.</summary>
public sealed record MotifPublishedIssue(string Id, string Title, IReadOnlyList<string> OtherFields, bool Numbered)
{
    public Guid Record { get; init; }

    /// <summary>The text of each description paragraph.</summary>
    public IReadOnlyList<string> Description { get; init; } = [];

    /// <summary>The addresses the title and description link to.</summary>
    public IReadOnlyList<string> Links { get; init; } = [];
}

/// <summary>
/// Reads the XML of a saved project file and reports every issue record in it. It shares no rule with the publisher,
/// so that a mistake there is found here: a record counts as an issue by its type or by any Motif field, and anything
/// it holds that is not named here is reported.
/// </summary>
public static class MotifPublicationCheck
{
    private const string IssueTypeGuid = "5d0c6f1e-3b7a-4c52-9a11-0c1f2e3d4b5a";
    private const string IssueTypeName = "Motif issue";
    private const string FieldPrefix = "MotifIssue";

    /// <summary>The shortest left-out title whose exact words in a kept issue stop a publish.</summary>
    public const int QuotedTitleLength = 12;

    private static readonly Regex ClosingNote = new(
        @"^\s*(?:closure\s*\(|closing note\b)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex GuidText = new(
        "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly string[] RecordKept = ["Title", "Description", "Type", "DateCreated", "DateModified"];
    private static readonly string[] CustomKept = ["MotifIssueNumber", "MotifIssueStatus"];
    private static readonly string[] TextKept = ["Paragraphs", "DateModified", "RightToLeft"];
    private static readonly string[] ParagraphKept = ["Contents", "StyleRules", "Segments", "ParseIsCurrent"];
    private static readonly string[] SegmentKept = ["BeginOffset", "Analyses"];

    /// <exception cref="MotifPublishUnsafeException">The file declares Motif's fields in a way that cannot be trusted.</exception>
    public static IReadOnlyList<MotifPublishedIssue> Read(string fwDataPath)
    {
        var declared = new List<XElement>();
        var records = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var classes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var issueTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { IssueTypeGuid };
        foreach (var element in Elements(fwDataPath))
        {
            if (element.Name.LocalName == "AdditionalFields")
            {
                declared.AddRange(element.Elements("CustomField"));
                continue;
            }
            var guid = (string?)element.Attribute("guid") ?? "";
            var type = (string?)element.Attribute("class") ?? "";
            classes[guid] = type;
            if (type == "RnGenericRec") records[guid] = element;
            else if (type == "CmPossibility" && element.Element("Name")?.Elements().Any(name => name.Value == IssueTypeName) == true)
                issueTypes.Add(guid);
        }
        RequireUsableFields(declared);

        var issues = records.Values.Where(record => IsIssue(record, issueTypes)).ToList();
        if (issues.Count == 0) return [];

        // Only what hangs below an issue, or is a note on it, is read the second time.
        var below = new HashSet<string>(issues.Select(Guid), StringComparer.OrdinalIgnoreCase);
        var owned = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<XElement>();
        bool grew;
        do
        {
            grew = false;
            notes.Clear();
            foreach (var element in Elements(fwDataPath))
            {
                if (element.Attribute("guid") is not { } guid) continue;
                if ((string?)element.Attribute("ownerguid") is { } owner && below.Contains(owner))
                {
                    owned[guid.Value] = element;
                    grew |= below.Add(guid.Value);
                }
                if (((string?)element.Attribute("class"))?.Contains("Annotation", StringComparison.Ordinal) == true) notes.Add(element);
            }
        } while (grew);

        return issues.Select(record => Describe(record, owned, notes, classes)).OrderBy(issue => issue.Id.Length)
            .ThenBy(issue => issue.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>What the kept issues say about the ones a copy leaves out.</summary>
    /// <param name="before">The issues of the project being published.</param>
    /// <param name="after">The issues of the copy.</param>
    public static IReadOnlyList<string> LeftOutWords(
        IReadOnlyList<MotifPublishedIssue> before, IReadOnlyList<MotifPublishedIssue> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var kept = after.Select(issue => issue.Record).ToHashSet();
        var left = before.Where(issue => !kept.Contains(issue.Record)).ToList();
        var faults = new List<string>();
        foreach (var issue in after)
        {
            var words = OneSpaced(string.Join("\n", issue.Description.Prepend(issue.Title)));
            foreach (var other in left)
            {
                if (issue.Links.Any(link => link.Contains(other.Record.ToString(), StringComparison.OrdinalIgnoreCase)))
                    faults.Add($"the title or description of {issue.Id} links to {other.Id}, which is left out");
                var title = OneSpaced(other.Title);
                if (title.Length >= QuotedTitleLength && words.Contains(title, StringComparison.OrdinalIgnoreCase))
                    faults.Add($"the title or description of {issue.Id} quotes the title of {other.Id}, which is left out");
            }
        }
        return faults;
    }

    private static string OneSpaced(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Guid(XElement element) => (string?)element.Attribute("guid") ?? "";

    /// <summary>The files the project links to, none of which a published copy brings along.</summary>
    public static int MediaLinks(string fwDataPath) => Elements(fwDataPath).Count(element =>
        (string?)element.Attribute("class") == "CmFile" && element.Element("InternalPath")?.Value.Trim().Length > 0);

    internal static IEnumerable<XElement> Elements(string fwDataPath)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var stream = new FileStream(fwDataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = XmlReader.Create(stream, settings);
        reader.MoveToContent();
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element) yield return (XElement)XNode.ReadFrom(reader);
            else reader.Read();
        }
    }

    private static void RequireUsableFields(IReadOnlyList<XElement> declared)
    {
        var mine = declared.Where(field => ((string?)field.Attribute("name"))?.StartsWith(FieldPrefix, StringComparison.Ordinal) == true)
            .ToList();
        var bad = mine.Where(field => (string?)field.Attribute("class") != "RnGenericRec" || (string?)field.Attribute("type") != "String")
            .Concat(mine.GroupBy(field => (string?)field.Attribute("name")).Where(group => group.Count() > 1).SelectMany(group => group))
            .Select(field => (string)field.Attribute("name")!).Distinct(StringComparer.Ordinal).ToList();
        if (bad.Count > 0)
            throw new MotifPublishUnsafeException(
                $"The project's Motif issue fields are incompatible or ambiguous ({string.Join(", ", bad)}), " +
                "so Motif cannot tell which records are issues.");
    }

    private static bool IsIssue(XElement record, IReadOnlySet<string> issueTypes) =>
        record.Elements("Custom").Any(custom => ((string?)custom.Attribute("name"))?.StartsWith(FieldPrefix, StringComparison.Ordinal) == true) ||
        record.Elements("Type").Elements("objsur").Any(type => issueTypes.Contains(Guid(type)));

    private static MotifPublishedIssue Describe(XElement record, IReadOnlyDictionary<string, XElement> owned,
        IReadOnlyList<XElement> notes, IReadOnlyDictionary<string, string> classes)
    {
        var other = new List<string>();
        var mine = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Guid(record) };
        var description = new List<string>();
        var links = Addresses(record.Element("Title")).ToList();
        foreach (var property in record.Elements())
        {
            var custom = property.Name.LocalName == "Custom";
            var name = custom ? (string?)property.Attribute("name") ?? "" : property.Name.LocalName;
            if ((custom ? CustomKept : RecordKept).Contains(name, StringComparer.Ordinal)) continue;
            if (HoldsSomething(property, owned)) other.Add(name);
        }
        foreach (var text in Owned(record.Element("Description"), owned))
        {
            mine.Add(Guid(text));
            other.AddRange(Extra(text, TextKept, owned).Select(name => "Description: " + name));
            foreach (var paragraph in Owned(text.Element("Paragraphs"), owned))
            {
                mine.Add(Guid(paragraph));
                var words = paragraph.Element("Contents")?.Value ?? "";
                description.Add(words);
                links.AddRange(Addresses(paragraph.Element("Contents")));
                if (ClosingNote.IsMatch(words)) other.Add("Description: a closing note");
                if ((string?)paragraph.Attribute("class") != "StTxtPara") other.Add("Description: a paragraph that is not text");
                other.AddRange(Extra(paragraph, ParagraphKept, owned).Select(name => "Description: " + name));
                foreach (var segment in Owned(paragraph.Element("Segments"), owned))
                {
                    mine.Add(Guid(segment));
                    other.AddRange(Extra(segment, SegmentKept, owned).Select(name => "Description: segment " + name));
                }
            }
        }
        if (links.Any(link => link.StartsWith("silfw:", StringComparison.OrdinalIgnoreCase) &&
                GuidText.Matches(link).Any(match => !classes.ContainsKey(match.Value))))
            other.Add("a link to a record the file does not hold");
        if (notes.Any(note => note.Descendants("objsur").Any(target => mine.Contains(Guid(target))))) other.Add("a note on it");
        if ((string?)record.Attribute("ownerguid") is { } owner && classes.GetValueOrDefault(owner) == "RnGenericRec")
            other.Add("a record above it");

        var number = record.Elements("Custom").FirstOrDefault(custom => (string?)custom.Attribute("name") == "MotifIssueNumber")
            ?.Value.Trim() ?? "";
        return new MotifPublishedIssue(number.Length > 0 ? "BI-" + number : Guid(record),
            record.Element("Title")?.Value.Trim() ?? "", other.Distinct(StringComparer.Ordinal).ToList(), number.Length > 0)
        {
            Record = System.Guid.Parse(Guid(record)),
            Description = description,
            Links = links,
        };
    }

    private static IEnumerable<string> Addresses(XElement? text) =>
        text?.Descendants("Run").Attributes("externalLink").Select(link => Uri.UnescapeDataString(link.Value)) ?? [];

    private static IEnumerable<string> Extra(XElement item, string[] kept, IReadOnlyDictionary<string, XElement> owned) =>
        item.Elements().Where(property => !kept.Contains(property.Name.LocalName, StringComparer.Ordinal) && HoldsSomething(property, owned))
            .Select(property => property.Name.LocalName);

    private static IEnumerable<XElement> Owned(XElement? property, IReadOnlyDictionary<string, XElement> owned) =>
        property?.Elements("objsur").Select(target => owned.GetValueOrDefault(Guid(target))).OfType<XElement>() ?? [];

    // An owned text with no paragraphs and no tags is empty; a record cannot be without it.
    private static bool HoldsSomething(XElement property, IReadOnlyDictionary<string, XElement> owned)
    {
        var targets = property.Elements("objsur").ToList();
        if (targets.Count > 0)
            return targets.Any(target => !owned.TryGetValue(Guid(target), out var item) || (string?)item.Attribute("class") != "StText" ||
                item.Elements("Paragraphs").Elements("objsur").Any() || item.Elements("Tags").Elements("objsur").Any());
        return property.Value.Length > 0 || (string?)property.Attribute("val") is { } value && value is not ("0" or "False" or "");
    }
}
