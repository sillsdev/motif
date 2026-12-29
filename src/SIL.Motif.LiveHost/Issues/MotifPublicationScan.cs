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

    // A folder of home folders followed at once by a name, after slashes are made one kind.
    private static readonly Regex HomeFolder = new(@"/(?:home|Users|Documents and Settings)/(?=[^\s/<>""'|?*])", Options);

    private static readonly char[] PathStarts = [' ', '\t', '\r', '\n', '"', '\'', '<', '>', '|', '(', '[', '=', ',', ';'];

    private static readonly Regex OtherPath = new(
        @"(?<!\w)[a-z]:[\\/][^<>""|?*\r\n]*|(?<![\w:\\])\\\\[\w.$-]+\\[^<>""|?*\r\n]*|" +
        @"(?<![\w.<])/(?:mnt|media|srv|opt|var|tmp|data|root|Volumes|private)/[^<>""\s]*", Options);

    private static readonly Regex Slashes = new("/{2,}", Options);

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
        var profile = Profile();
        var machineFault = $"holds '{Environment.MachineName}' as a word, which is this machine's name, and a published " +
            "copy may not name it even where the word is meant otherwise: change the word, or publish from another machine";
        var refusals = new List<string>();
        var shipped = new List<MotifShippedName>();
        foreach (var (relative, path) in files)
        {
            var projectFile = ReferenceEquals(relative, files[0].Relative);
            if (user?.IsMatch(relative) == true) refusals.Add($"the name of the file '{relative}' holds the user name");
            if (machine?.IsMatch(relative) == true) refusals.Add($"the name of the file '{relative}' {machineFault}");
            if (!projectFile) ReadSettings(relative, path, user, machine, machineFault, profile, refusals, shipped);
            else ReadProject(path, leftOut, user, machine, machineFault, profile, refusals, shipped);
        }
        return new MotifPublicationScanResult(refusals.Distinct().ToList(), shipped.Distinct().ToList());
    }

    private static void ReadSettings(string relative, string path, Regex? user, Regex? machine, string machineFault,
        Regex? profile, List<string> refusals, List<MotifShippedName> shipped)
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
            if (IsHomePath(text, profile)) refusals.Add($"{place} holds a home folder path");
            else if (machine?.IsMatch(text) == true) refusals.Add($"{place} {machineFault}");
            else if (user?.IsMatch(text) == true) refusals.Add($"{place} holds the user name");
            else
                foreach (Match match in OtherPath.Matches(text))
                    shipped.Add(new MotifShippedName("absolute-path", $"{place}: {match.Value}"));
        }
    }

    private static void ReadProject(string path, IReadOnlySet<Guid> leftOut, Regex? user, Regex? machine,
        string machineFault, Regex? profile, List<string> refusals, List<MotifShippedName> shipped)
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
                var media = kind == "CmFile" && name == "InternalPath";
                if (IsHomePath(text, profile))
                    refusals.Add($"{place} holds a home folder path" + (media
                        ? ": in FieldWorks, link that file from inside the project's LinkedFiles folder, or remove the link"
                        : ""));
                if (machine?.IsMatch(text) == true) refusals.Add($"{place} {machineFault}");
                if (user?.IsMatch(text) == true) shipped.Add(new MotifShippedName("user-name", place));
                foreach (Match match in OtherPath.Matches(text))
                    if (!IsHomePath(match.Value, profile))
                        shipped.Add(new MotifShippedName("absolute-path", $"{place}: {match.Value.Trim()}"));
                if (media)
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

    // Anyone's home folder, or the last two parts of this user's own after any prefix, however it is spelled.
    private static bool IsHomePath(string text, Regex? profile)
    {
        var plain = Slashes.Replace(Uri.UnescapeDataString(text).Replace('\\', '/'), "/");
        if (profile?.IsMatch(plain) == true) return true;
        foreach (Match match in HomeFolder.Matches(plain))
        {
            var start = match.Index == 0 ? 0 : plain.LastIndexOfAny(PathStarts, match.Index - 1) + 1;
            var before = plain[start..match.Index];
            // Nothing, a root, a drive or a file address; a web address or a relative path is no home folder.
            if (before.Length == 0 || before[0] == '/' || (before.Length > 1 && before[1] == ':') ||
                before.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static Regex? Profile()
    {
        var parts = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).TakeLast(2).ToList();
        if (parts.Count == 0) return null;
        var start = parts.Count == 1 ? "/" : @"(?<![\p{L}\p{N}])";
        return new Regex(start + string.Join("/", parts.Select(Regex.Escape)) + @"(?![\p{L}\p{N}_-])", Options);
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
