using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Gdr;
using SIL.TextEditing.Markdown;

namespace SIL.Motif.Runner.Operations;

/// <summary>Reads the lines and links of a pattern item or a form, for the reader and for the check a create makes at Apply.</summary>
public static class GuidePatternReading
{
    /// <summary>The guid each non-picture hyperlink run of <paramref name="contents"/> names, in run order.</summary>
    public static IEnumerable<Guid> LinkGuids(ITsString contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        for (var run = 0; run < contents.RunCount; run++)
        {
            var data = contents.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData);
            if (!string.IsNullOrEmpty(data) && DefaultObjectMapper.Instance.Describe(data) is { Guid: { } guid } link &&
                link.Kind != MarkdownObjectKind.Picture)
                yield return guid;
        }
    }

    /// <summary>One line per paragraph of <paramref name="item"/>'s Discussion: its text, its links and the text between them.</summary>
    public static IReadOnlyList<GuidePatternLine> Lines(ICmPossibility item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var lines = new List<GuidePatternLine>();
        foreach (var paragraph in item.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>() ?? [])
        {
            var contents = paragraph.Contents;
            if (contents is null) { lines.Add(new GuidePatternLine("", [], "")); continue; }
            var residue = new System.Text.StringBuilder();
            var links = new List<Guid>();
            for (var run = 0; run < contents.RunCount; run++)
            {
                var linked = LinkGuids(contents.GetSubstring(contents.get_MinOfRun(run), contents.get_LimOfRun(run))).ToArray();
                if (linked.Length > 0) links.AddRange(linked);
                else residue.Append(contents.get_RunText(run));
            }
            lines.Add(new GuidePatternLine(contents.Text ?? "", links, residue.ToString()));
        }
        return lines;
    }

    /// <summary>Why a pattern item just written cannot be read back ok: its block, a form's line or a linked analysis; empty when it can.</summary>
    internal static IReadOnlyList<string> Problems(LcmCache cache, ICmPossibility item)
    {
        var problems = new List<string>();
        if (GuidePatternBlock.TryParse(Lines(item), out var blockProblem) is null) problems.Add(blockProblem ?? "the block does not parse");
        var forms = item.SubPossibilitiesOS.ToList();
        if (forms.Count < GuidePatternBlock.MinForms) problems.Add($"it holds {forms.Count} form(s)");
        foreach (var form in forms)
        {
            if (GuidePatternBlock.TryParseForm(Lines(form), out var formProblem) is not { } links) { problems.Add(formProblem ?? "a form does not parse"); continue; }
            foreach (var link in links)
                if (!cache.ServiceLocator.ObjectRepository.TryGetObject(link, out var target) || target is not IMoMorphSynAnalysis)
                    problems.Add($"a form links {CanonicalIdText(link)}, which is not a live morphological analysis");
        }
        return problems;
    }

    private static string CanonicalIdText(Guid guid) => SIL.Motif.Contract.Ids.CanonicalId.FromGuid(guid).Value;
}
