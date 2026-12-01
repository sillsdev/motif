using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

/// <summary>The text of <c>inventory</c>: the counts, then the pages that list the rows behind them, or one page's rows.</summary>
internal static class InventoryText
{
    internal static string Render(InventoryResponse inventory)
    {
        var text = new StringBuilder();
        var c = inventory.Counts;
        void Line(string label, int value, string? note = null) =>
            text.Append(CultureInfo.InvariantCulture, $"  {label}: {value:N0}{(note is null ? "" : "  " + note)}\n");
        text.Append("Grammar inventory (current Baseline)\n");
        Line("parts of speech", c.PartsOfSpeech);
        Line("templates", c.Templates, $"on {c.PartsOfSpeechWithTemplates:N0} parts of speech, {c.Slots:N0} slots");
        Line("inflection classes", c.InflectionClasses, $"{c.OneMemberInflectionClasses:N0} with one stem");
        Line("natural classes", c.NaturalClasses);
        Line("phonological rules", c.PhonologicalRules);
        Line("affix processes", c.AffixProcesses);
        Line("features", c.Features, $"{c.FeatureValues:N0} values");
        Line("ad hoc prohibitions", c.AdhocProhibitions, $"{c.AdhocProhibitionsInGuide:N0} in a Guide section");
        Line("entries", c.Entries, $"{c.Glosses:N0} glosses, {c.GlossesOnManyEntries:N0} on more than one entry, most on one gloss {c.MostEntriesOnOneGloss:N0}");
        Line("environments", c.Environments, $"{c.WholeWordEnvironments:N0} spell a whole word");
        Line("listed stem alternates", c.ListedStemAlternates,
            $"{c.ListedStemAlternatesWithoutEnvironment:N0} without an environment, {c.EnvironmentsWithListedStemAlternates:N0} environments");
        if (inventory.Page is not { } page)
        {
            text.Append("Pages (--page <name>): ").Append(string.Join(", ", inventory.Pages.Select(item => $"{item.Name} {item.Rows:N0}")));
            return text.ToString();
        }
        text.Append(CultureInfo.InvariantCulture, $"Page {page.Name}: {page.Returned:N0} of {page.Total:N0} rows\n");
        foreach (var row in page.Rows)
            text.Append(CultureInfo.InvariantCulture,
                $"{row.Count,6:N0}  {row.Name}{(row.Group is null ? "" : "  [" + row.Group + "]")}{(row.Note is null ? "" : "  " + row.Note)}\n");
        if (page.NextCursor is { } next) text.Append("More: --cursor ").Append(next);
        return text.ToString().TrimEnd('\n');
    }
}
