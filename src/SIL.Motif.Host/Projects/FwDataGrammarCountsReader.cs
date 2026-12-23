using System.Xml;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Host.Projects;

/// <summary>
/// Counts a project's affix forms, compound rules and phonological rules by streaming the saved .fwdata XML, so no
/// scratch copy and no LcmCache is built. Each object is one top-level <c>rt</c> element named by its class.
/// </summary>
public static class FwDataGrammarCountsReader
{
    /// <summary>Counts the lexical entries in the project file at <paramref name="fwDataPath"/>.</summary>
    public static int CountEntries(string fwDataPath)
    {
        var entries = 0;
        ReadObjects(fwDataPath, className => entries += className == "LexEntry" ? 1 : 0);
        return entries;
    }

    /// <summary>Counts the three kinds in the project file at <paramref name="fwDataPath"/>.</summary>
    public static OverviewGrammarCounts Read(string fwDataPath)
    {
        int affixForms = 0, compoundRules = 0, phonologicalRules = 0;
        ReadObjects(fwDataPath, className =>
        {
            switch (className)
            {
                case "MoAffixAllomorph": affixForms++; break;
                case "MoEndoCompound" or "MoExoCompound": compoundRules++; break;
                case "PhRegularRule" or "PhMetathesisRule" or "PhReduplicationRule": phonologicalRules++; break;
            }
        });
        return new OverviewGrammarCounts(affixForms, compoundRules, phonologicalRules);
    }

    private static void ReadObjects(string fwDataPath, Action<string?> read)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fwDataPath);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true,
            CheckCharacters = false };
        using var stream = new FileStream(fwDataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1 << 16, FileOptions.SequentialScan);
        using var xml = XmlReader.Create(stream, settings);
        if (xml.MoveToContent() != XmlNodeType.Element || xml.Name != "languageproject")
            throw new XmlException($"'{Path.GetFileName(fwDataPath)}' is not a FieldWorks project file: its root element is not languageproject.");
        xml.Read();
        while (!xml.EOF && xml.NodeType != XmlNodeType.EndElement)
        {
            if (xml.NodeType == XmlNodeType.Element && xml.Name == "rt")
                read(xml.GetAttribute("class"));
            xml.Skip();
        }
    }
}
