using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

/// <summary>The text of <c>workset build</c>: one line per part, the total and what the cap left out.</summary>
internal static class WorksetText
{
    internal static string Render(WorksetBuildResponse set)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"Working set for {set.HypothesisId}: {set.Total:N0} words (seed {set.Seed})");
        text.Append(set.Capped ? $", capped, {set.Shortfall:N0} left out\n" : "\n");
        foreach (var part in set.Parts)
            text.Append(CultureInfo.InvariantCulture,
                $"  {part.Name}: {part.Count:N0}{(part.Trimmed > 0 ? $" (+{part.Trimmed:N0} trimmed)" : "")}  {part.Source}\n");
        foreach (var note in set.Notes) text.Append(note).Append('\n');
        return text.ToString().TrimEnd('\n');
    }
}
