using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>Something that ships in a copy and may name a person or a machine, and where it is.</summary>
public sealed record MotifShippedName(string Kind, string Place);

/// <summary>One thing that stops a publish.</summary>
/// <param name="Group">The field or file the fault is in; refusals that share it and the fault are reported as one.</param>
/// <param name="Record">The record's id, or null where the group names the place by itself.</param>
/// <param name="Fault">What is wrong there.</param>
public sealed record MotifScanRefusal(string Group, string? Record, string Fault)
{
    private const int PlaceLimit = 10;
    private const int GroupLimit = 10;

    /// <summary>One line per field and fault, with a count and the first ten records.</summary>
    public static IReadOnlyList<string> Grouped(IEnumerable<MotifScanRefusal> refusals)
    {
        var groups = refusals.Distinct().GroupBy(refusal => (refusal.Group, refusal.Fault)).ToList();
        var lines = groups.Take(GroupLimit).Select(group =>
        {
            var first = group.First();
            if (first.Record is null) return $"{first.Group} {first.Fault}".TrimEnd();
            if (group.Count() == 1) return $"{first.Group} record {first.Record} {first.Fault}";
            return $"{first.Group}, {group.Count()} records, each of which {first.Fault}; the first " +
                $"{Math.Min(group.Count(), PlaceLimit)}: {string.Join(", ", group.Take(PlaceLimit).Select(item => item.Record))}";
        }).ToList();
        if (groups.Count > GroupLimit) lines.Add($"and {groups.Count - GroupLimit} more kinds of fault");
        return lines;
    }
}

/// <summary>What the files of a copy hold that stops the publish, and what a person should look at first.</summary>
public sealed record MotifPublicationScanResult(
    IReadOnlyList<MotifScanRefusal> Refusals, IReadOnlyList<MotifShippedName> Shipped);

/// <summary>Reads the files of a copy for names of people, machines, home folders, and caller-supplied private words.</summary>
public static class MotifPublicationScan
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private const int PlaceLimit = 10;

    /// <summary>The kind of a text that may still hold a path, which the other patterns did not settle.</summary>
    public const string LookKind = "look-before-publishing";

    private static readonly Regex GuidText = new(
        "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", Options);

    /// <summary>Formats private-word matches with the total count and at most the first ten places, without echoing the words.</summary>
    public static string FormatPrivateWordFault(IReadOnlyList<string> places)
    {
        ArgumentNullException.ThrowIfNull(places);
        if (places.Count == 1)
            return $"holds a private word in 1 place: {places[0]}";
        var shown = Math.Min(places.Count, PlaceLimit);
        return $"holds a private word in {places.Count} places; the first {shown}: {string.Join("; ", places.Take(shown))}";
    }

    /// <param name="files">Each file's published relative path and where it lies now; the project file first.</param>
    /// <param name="leftOut">The records the copy does not hold.</param>
    /// <param name="privateWords">Caller-supplied words or names matched case-insensitively anywhere, including inside longer words.</param>
    public static MotifPublicationScanResult Read(
        IReadOnlyList<(string Relative, string Path)> files,
        IReadOnlySet<Guid> leftOut,
        IReadOnlyList<string>? privateWords = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(leftOut);
        var needles = NormalizePrivateWords(privateWords);
        var user = Token(Environment.UserName);
        var machine = Token(Environment.MachineName);
        var profile = MotifLocalPaths.Profile();
        var machineFault = $"holds '{Environment.MachineName}' as a word, which is this machine's name, and a published " +
            "copy may not name it even where the word is meant otherwise: change the word, or publish from another machine";
        var refusals = new List<MotifScanRefusal>();
        var shipped = new List<MotifShippedName>();
        var privatePlaces = new List<string>();
        foreach (var (relative, path) in files)
        {
            var projectFile = ReferenceEquals(relative, files[0].Relative);
            var fileHasPrivate = ContainsPrivateWord(relative, needles);
            var displayRelative = fileHasPrivate ? RedactedRelative(relative) : relative;
            var fileName = $"the name of the file '{relative}'";
            if (user?.IsMatch(relative) == true) refusals.Add(new(fileName, null, "holds the user name"));
            if (machine?.IsMatch(relative) == true) refusals.Add(new(fileName, null, machineFault));
            if (fileHasPrivate) privatePlaces.Add($"the name of the file '{displayRelative}'");
            if (!projectFile) ReadSettings(relative, displayRelative, path, user, machine, machineFault, profile, needles, scanBuiltIn: true, refusals, shipped, privatePlaces);
            else ReadProject(path, leftOut, user, machine, machineFault, profile, needles, scanBuiltIn: true, refusals, shipped, privatePlaces);
        }
        var distinctPrivate = privatePlaces.Distinct(StringComparer.Ordinal).ToList();
        if (distinctPrivate.Count > 0)
            refusals.Add(new("the copy", null, FormatPrivateWordFault(distinctPrivate)));
        return new MotifPublicationScanResult(refusals.Distinct().ToList(), shipped.Distinct().ToList());
    }

    /// <summary>Scans the given files solely for caller-supplied private words without running the built-in machine/user/path checks.</summary>
    public static IReadOnlyList<MotifScanRefusal> ReadPrivateWords(
        IReadOnlyList<(string Relative, string Path)> files,
        IReadOnlyList<string> privateWords)
    {
        ArgumentNullException.ThrowIfNull(files);
        var needles = NormalizePrivateWords(privateWords);
        if (needles.Count == 0) return [];
        var refusals = new List<MotifScanRefusal>();
        var shipped = new List<MotifShippedName>();
        var privatePlaces = new List<string>();
        var emptyLeftOut = new HashSet<Guid>();
        foreach (var (relative, path) in files)
        {
            var projectFile = ReferenceEquals(relative, files[0].Relative);
            var fileHasPrivate = ContainsPrivateWord(relative, needles);
            var displayRelative = fileHasPrivate ? RedactedRelative(relative) : relative;
            if (fileHasPrivate) privatePlaces.Add($"the name of the file '{displayRelative}'");
            if (!projectFile) ReadSettings(relative, displayRelative, path, null, null, "", null, needles, scanBuiltIn: false, refusals, shipped, privatePlaces);
            else ReadProject(path, emptyLeftOut, null, null, "", null, needles, scanBuiltIn: false, refusals, shipped, privatePlaces);
        }
        var distinctPrivate = privatePlaces.Distinct(StringComparer.Ordinal).ToList();
        if (distinctPrivate.Count > 0)
            refusals.Add(new("the copy", null, FormatPrivateWordFault(distinctPrivate)));
        return refusals.Distinct().ToList();
    }

    private static void ReadSettings(string relative, string displayRelative, string path, Regex? user, Regex? machine, string machineFault,
        Regex? profile, IReadOnlyList<string> privateWords, bool scanBuiltIn,
        List<MotifScanRefusal> refusals, List<MotifShippedName> shipped, List<string> privatePlaces)
    {
        XDocument document;
        try { document = XDocument.Load(path); }
        catch (XmlException)
        {
            refusals.Add(new($"the file '{relative}'", null, "cannot be read as XML"));
            return;
        }
        foreach (var element in document.Descendants())
        {
            var text = Words(element, deep: false);
            var place = $"file '{relative}', element {element.Name.LocalName}";
            if (ContainsPrivateWord(text, privateWords))
                privatePlaces.Add($"file '{displayRelative}', element {element.Name.LocalName}");
            if (!scanBuiltIn) continue;
            try
            {
                if (MotifLocalPaths.IsHomePath(text, profile))
                    refusals.Add(new(place, null, "holds a home folder path"));
                else if (machine?.IsMatch(text) == true) refusals.Add(new(place, null, machineFault));
                else if (user?.IsMatch(text) == true) refusals.Add(new(place, null, "holds the user name"));
                else
                {
                    if (MotifLocalPaths.StillHoldsAHomeFolder(text)) shipped.Add(new MotifShippedName(LookKind, place));
                    foreach (Match match in MotifLocalPaths.OtherPath.Matches(text))
                        shipped.Add(new MotifShippedName("absolute-path", $"{place}: {match.Value}"));
                }
            }
            catch (TimeoutException) { shipped.Add(new MotifShippedName(LookKind, place)); }
        }
        if (privateWords.Count > 0)
        {
            foreach (var comment in document.DescendantNodes().OfType<XComment>())
                if (ContainsPrivateWord(comment.Value, privateWords))
                    privatePlaces.Add($"file '{displayRelative}', comment");
        }
    }

    private static void ReadProject(string path, IReadOnlySet<Guid> leftOut, Regex? user, Regex? machine,
        string machineFault, Regex? profile, IReadOnlyList<string> privateWords, bool scanBuiltIn,
        List<MotifScanRefusal> refusals, List<MotifShippedName> shipped, List<string> privatePlaces)
    {
        foreach (var record in MotifPublicationCheck.Elements(path))
        {
            var kind = (string?)record.Attribute("class") ?? record.Name.LocalName;
            var at = $"{kind} record {(string?)record.Attribute("guid")}";
            if (scanBuiltIn && kind == "CmPerson")
                shipped.Add(new MotifShippedName("person", $"{at}: {record.Element("Name")?.Value.Trim()}"));
            foreach (var property in record.Elements())
            {
                var name = property.Name.LocalName == "Custom"
                    ? (string?)property.Attribute("name") ?? "Custom"
                    : property.Name.LocalName;
                var place = $"field {name} of {at}";
                var id = (string?)record.Attribute("guid");
                MotifScanRefusal Fault(string fault) => new($"field {name} of {kind}", id, fault);
                var text = Words(property, deep: true);
                if (ContainsPrivateWord(text, privateWords))
                    privatePlaces.Add(place);
                if (!scanBuiltIn) continue;
                var media = kind == "CmFile" && name == "InternalPath";
                if (machine?.IsMatch(text) == true) refusals.Add(Fault(machineFault));
                if (user?.IsMatch(text) == true) shipped.Add(new MotifShippedName("user-name", place));
                try
                {
                    if (MotifLocalPaths.IsHomePath(text, profile))
                        refusals.Add(Fault("holds a home folder path" + (media
                            ? ": in FieldWorks, link that file from inside the project's LinkedFiles folder, or remove the link"
                            : "")));
                    else if (MotifLocalPaths.StillHoldsAHomeFolder(text))
                        shipped.Add(new MotifShippedName(LookKind, place));
                    foreach (Match match in MotifLocalPaths.OtherPath.Matches(text))
                        if (!MotifLocalPaths.IsHomePath(match.Value, profile))
                            shipped.Add(new MotifShippedName("absolute-path", $"{place}: {match.Value.Trim()}"));
                }
                catch (TimeoutException) { shipped.Add(new MotifShippedName(LookKind, place)); }
                if (media)
                    shipped.Add(new MotifShippedName("media-path", $"{place}: {property.Value.Trim()}"));
                if (HumanJudgmentFieldSchema.IsPublicationTrackedField(name))
                    shipped.Add(new MotifShippedName("motif-record", $"{place}: {Actor(property.Value) ?? "no actor name"}"));
                var named = GuidText.Matches(text).Select(match => Guid.Parse(match.Value)).Where(leftOut.Contains).Distinct();
                foreach (var guid in named)
                {
                    var linked = property.DescendantsAndSelf().Attributes("externalLink")
                        .Any(link => link.Value.Contains(guid.ToString(), StringComparison.OrdinalIgnoreCase));
                    var owned = property.Descendants("objsur").Attributes("guid")
                        .Any(target => Guid.TryParse(target.Value, out var other) && other == guid);
                    if (linked) shipped.Add(new MotifShippedName("link-to-left-out-issue", place));
                    if (owned || !linked) refusals.Add(Fault("still names a record the copy leaves out"));
                }
            }
        }
    }

    private static IReadOnlyList<string> NormalizePrivateWords(IReadOnlyList<string>? privateWords) =>
        privateWords is null || privateWords.Count == 0
            ? []
            : privateWords.Where(word => !string.IsNullOrWhiteSpace(word)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string RedactedRelative(string relative)
    {
        var slash = relative.LastIndexOf('/');
        var folder = slash >= 0 ? relative[..(slash + 1)] : "";
        var ext = Path.GetExtension(relative);
        return $"{folder}<redacted>{ext}";
    }

    private static bool ContainsPrivateWord(string text, IReadOnlyList<string> privateWords)
    {
        for (var i = 0; i < privateWords.Count; i++)
            if (text.Contains(privateWords[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    // The text of an element and every attribute in it, where paths and links are written.
    private static string Words(XElement element, bool deep)
    {
        var items = deep ? element.DescendantsAndSelf() : [element];
        var text = deep ? element.Value : string.Concat(element.Nodes().OfType<XText>().Select(node => node.Value));
        return string.Join("\n", items.Attributes().Select(attribute => attribute.Value).Prepend(text));
    }

    private static string? Actor(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            foreach (var property in document.RootElement.EnumerateObject())
                if (property.Name.Equals("actor", StringComparison.OrdinalIgnoreCase))
                    foreach (var inner in property.Value.EnumerateObject())
                        if (inner.Name.Equals("name", StringComparison.OrdinalIgnoreCase)) return inner.Value.GetString();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { }
        return null;
    }

    private static Regex? Token(string name) => name.Length < 3
        ? null
        : new Regex($@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(name)}(?![\p{{L}}\p{{N}}])", Options);
}
