using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>Something that ships in a copy and may name a person or a machine, and where it is.</summary>
public sealed record MotifShippedName(string Kind, string Place);

/// <summary>What the files of a copy hold that stops the publish, and what a person should look at first.</summary>
public sealed record MotifPublicationScanResult(IReadOnlyList<string> Refusals, IReadOnlyList<MotifShippedName> Shipped);

/// <summary>Reads the files of a copy for names of people, machines and home folders.</summary>
public static class MotifPublicationScan
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    // A home folder of anyone: drive, mounted drive, network share, file address or a link's escaped address.
    private static readonly Regex HomePath = new(
        @"[a-z]:[\\/]+(?:Users|Documents and Settings)[\\/]|/mnt/[a-z]/Users/|(?<![\w.:/])/(?:home|Users)/|" +
        @"file:/+(?:[\w.-]+/)?(?:[a-z]\$/)?(?:home|Users)/|\\\\[\w.$-]+\\(?:[a-z]\$\\|[^\\]+\\(?=home\\))?(?:home|Users)\\|" +
        @"(?<![\w.:])//[\w.$-]+/(?:[a-z]\$/)?(?:home|Users)/|%5cUsers%5c|%2f(?:home|Users)%2f", Options);

    private static readonly Regex OtherPath = new(
        @"(?<!\w)[a-z]:[\\/][^<>""|?*\r\n]*|(?<![\w:\\])\\\\[\w.$-]+\\[^<>""|?*\r\n]*|" +
        @"(?<![\w.<])/(?:mnt|media|srv|opt|var|tmp|data|root|Volumes|private)/[^<>""\s]*", Options);

    private static readonly Regex GuidText = new(
        "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", Options);

    /// <param name="files">Each file's published relative path and where it lies now; the project file first.</param>
    /// <param name="leftOut">The records the copy does not hold.</param>
    public static MotifPublicationScanResult Read(
        IReadOnlyList<(string Relative, string Path)> files, IReadOnlySet<Guid> leftOut)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(leftOut);
        var user = Token(Environment.UserName);
        var machine = Token(Environment.MachineName);
        var refusals = new List<string>();
        var shipped = new List<MotifShippedName>();
        foreach (var (relative, path) in files)
        {
            var projectFile = ReferenceEquals(relative, files[0].Relative);
            if (user?.IsMatch(relative) == true || machine?.IsMatch(relative) == true)
                refusals.Add($"the name of the file '{relative}' holds the user or machine name");
            if (!projectFile) ReadSettings(relative, path, user, machine, refusals, shipped);
            else ReadProject(path, leftOut, user, machine, refusals, shipped);
        }
        return new MotifPublicationScanResult(refusals.Distinct().ToList(), shipped.Distinct().ToList());
    }

    private static void ReadSettings(string relative, string path, Regex? user, Regex? machine,
        List<string> refusals, List<MotifShippedName> shipped)
    {
        XDocument document;
        try { document = XDocument.Load(path); }
        catch (XmlException)
        {
            refusals.Add($"the file '{relative}' cannot be read as XML");
            return;
        }
        foreach (var element in document.Descendants())
        {
            var text = Words(element, deep: false);
            var place = $"file '{relative}', element {element.Name.LocalName}";
            if (HomePath.IsMatch(text)) refusals.Add($"{place} holds a home folder path");
            else if (machine?.IsMatch(text) == true) refusals.Add($"{place} holds this machine's name");
            else if (user?.IsMatch(text) == true) refusals.Add($"{place} holds the user name");
            else
                foreach (Match match in OtherPath.Matches(text))
                    shipped.Add(new MotifShippedName("absolute-path", $"{place}: {match.Value}"));
        }
    }

    private static void ReadProject(string path, IReadOnlySet<Guid> leftOut, Regex? user, Regex? machine,
        List<string> refusals, List<MotifShippedName> shipped)
    {
        foreach (var record in MotifPublicationCheck.Elements(path))
        {
            var kind = (string?)record.Attribute("class") ?? record.Name.LocalName;
            var at = $"{kind} record {(string?)record.Attribute("guid")}";
            if (kind == "CmPerson")
                shipped.Add(new MotifShippedName("person", $"{at}: {record.Element("Name")?.Value.Trim()}"));
            foreach (var property in record.Elements())
            {
                var name = property.Name.LocalName == "Custom"
                    ? (string?)property.Attribute("name") ?? "Custom"
                    : property.Name.LocalName;
                var place = $"field {name} of {at}";
                var text = Words(property, deep: true);
                if (HomePath.IsMatch(text)) refusals.Add($"{place} holds a home folder path");
                if (machine?.IsMatch(text) == true) refusals.Add($"{place} holds this machine's name");
                if (user?.IsMatch(text) == true) shipped.Add(new MotifShippedName("user-name", place));
                foreach (Match match in OtherPath.Matches(text))
                    if (!HomePath.IsMatch(match.Value))
                        shipped.Add(new MotifShippedName("absolute-path", $"{place}: {match.Value.Trim()}"));
                if (name == "LinkedFilesRootDir" && property.Value.Trim() is { Length: > 0 } folder)
                    shipped.Add(new MotifShippedName("linked-files-folder", $"{place}: {folder}"));
                if (kind == "CmFile" && name == "InternalPath")
                    shipped.Add(new MotifShippedName("media-path", $"{place}: {property.Value.Trim()}"));
                if (name is "MotifJudgmentData" or "MotifHumanJudgment")
                    shipped.Add(new MotifShippedName("motif-record", $"{place}: {Actor(property.Value) ?? "no actor name"}"));
                var named = GuidText.Matches(text).Select(match => Guid.Parse(match.Value)).Where(leftOut.Contains).Distinct();
                foreach (var guid in named)
                {
                    var linked = property.DescendantsAndSelf().Attributes("externalLink")
                        .Any(link => link.Value.Contains(guid.ToString(), StringComparison.OrdinalIgnoreCase));
                    var owned = property.Descendants("objsur").Attributes("guid")
                        .Any(target => Guid.TryParse(target.Value, out var other) && other == guid);
                    if (linked) shipped.Add(new MotifShippedName("link-to-left-out-issue", place));
                    if (owned || !linked) refusals.Add($"{place} still names a record the copy leaves out");
                }
            }
        }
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
