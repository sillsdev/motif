using System.Xml;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Projects;

/// <summary>
/// Reads a project's name, lexical entry count and current writing-system ids by streaming the saved .fwdata
/// XML, so no scratch copy and no LcmCache is built.
/// </summary>
/// <remarks>
/// LibLCM's XML backend stores every object as a top-level <c>rt</c> element: each lexical entry is one
/// <c>rt class="LexEntry"</c>, and the single <c>LangProject</c> holds the current writing-system tags as
/// space-separated <c>CurVernWss</c> and <c>CurAnalysisWss</c> strings. The cache is not asked to resolve the
/// tags, so a tag without a definition on disk is listed here rather than refused.
/// </remarks>
public static class FwDataIdentityReader
{
    public static ProjectIdentity Read(string fwDataPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true,
            CheckCharacters = false };
        using var stream = new FileStream(fwDataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1 << 16, FileOptions.SequentialScan);
        using var xml = XmlReader.Create(stream, settings);
        var entries = 0;
        var sawLangProject = false;
        string[] vernacular = [], analysis = [];
        if (xml.MoveToContent() != XmlNodeType.Element || xml.Name != "languageproject")
            throw new XmlException($"'{Path.GetFileName(fwDataPath)}' is not a FieldWorks project file: its root element is not languageproject.");
        xml.Read();
        while (!xml.EOF && xml.NodeType != XmlNodeType.EndElement)
        {
            if (xml.NodeType != XmlNodeType.Element || xml.Name != "rt") { xml.Skip(); continue; }
            switch (xml.GetAttribute("class"))
            {
                case "LexEntry":
                    entries++;
                    xml.Skip();
                    break;
                case "LangProject":
                    sawLangProject = true;
                    (vernacular, analysis) = ReadLangProject(xml);
                    break;
                default:
                    xml.Skip();
                    break;
            }
        }
        if (!sawLangProject)
            throw new XmlException($"'{Path.GetFileName(fwDataPath)}' is not a FieldWorks project file: it has no LangProject object.");
        return new ProjectIdentity(Name(fwDataPath), entries, [.. Describe(vernacular, WritingSystemKind.Vernacular),
            .. Describe(analysis, WritingSystemKind.Analysis)]);
    }

    private static string Name(string fwDataPath) => Path.GetFileNameWithoutExtension(fwDataPath);

    private static IEnumerable<ProjectWritingSystem> Describe(string[] tags, WritingSystemKind kind) =>
        tags.Select((tag, position) => new ProjectWritingSystem(tag, kind, position, position == 0));

    // Reads the LangProject element and leaves the reader after it.
    private static (string[] Vernacular, string[] Analysis) ReadLangProject(XmlReader xml)
    {
        string[] vernacular = [], analysis = [];
        using (var project = xml.ReadSubtree())
        {
            project.Read();
            project.Read();
            while (!project.EOF)
            {
                if (project.NodeType != XmlNodeType.Element) { project.Read(); continue; }
                switch (project.Name)
                {
                    case "CurVernWss":
                        vernacular = Tags(project);
                        break;
                    case "CurAnalysisWss":
                        analysis = Tags(project);
                        break;
                    default:
                        project.Skip();
                        break;
                }
            }
        }
        xml.Read();
        return (vernacular, analysis);
    }

    // Reads one tag-list property (<Uni>sw fr</Uni>) and leaves the reader after it.
    private static string[] Tags(XmlReader project)
    {
        string text;
        using (var property = project.ReadSubtree())
            text = property.ReadToDescendant("Uni") ? property.ReadElementContentAsString() : "";
        project.Read();
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
    }
}

/// <summary>What <see cref="FwDataIdentityReader"/> found in a project file.</summary>
public sealed record ProjectIdentity(string Name, int LexicalEntryCount, IReadOnlyList<ProjectWritingSystem> WritingSystems);
