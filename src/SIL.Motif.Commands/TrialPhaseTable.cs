using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands;

/// <summary>Renders a Trial receipt's phases as the table <c>trial --verbose</c> prints.</summary>
public static class TrialPhaseTable
{
    /// <summary>One line per phase, in the receipt's order, then the total of those not inside another.</summary>
    public static string Render(IReadOnlyList<TrialPhase> phases, params TrialPhase[] extra)
    {
        ArgumentNullException.ThrowIfNull(phases);
        var all = phases.Concat(extra).ToArray();
        var total = all.Where(phase => !TrialPhaseNames.IsPartOfAnother(phase.Name)).Sum(phase => phase.Seconds);
        return RenderTable(all, total);
    }

    /// <summary>One line per phase, in the receipt's order, with any unaccounted part of <paramref name="totalSeconds"/> as <c>not named</c>.</summary>
    public static string Render(IReadOnlyList<TrialPhase> phases, double totalSeconds, params TrialPhase[] extra)
    {
        ArgumentNullException.ThrowIfNull(phases);
        var timing = TrialTimes.Totalled(phases.Concat(extra).ToArray(), totalSeconds, parsedAgain: null);
        return RenderTable(timing.Phases, timing.TotalSeconds);
    }

    private static string RenderTable(IReadOnlyList<TrialPhase> all, double total)
    {
        var width = all.Max(phase => DisplayName(phase.Name).Length);
        var table = new StringBuilder("Trial phases (seconds):\n");
        foreach (var phase in all)
            table.Append("  ").Append(DisplayName(phase.Name).PadRight(width)).Append(' ')
                .Append(phase.Seconds.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(9))
                .Append(phase.Note is null ? string.Empty : "  (" + phase.Note + ")")
                .Append(phase.Detail is null ? string.Empty : "  [" + phase.Detail + "]")
                .Append(phase.Counts is { Count: > 0 } counts
                    ? "  {" + string.Join(", ", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => pair.Key + "=" + pair.Value.ToString(CultureInfo.InvariantCulture))) + "}"
                    : string.Empty).Append('\n');
        table.Append("  ").Append("total".PadRight(width)).Append(' ')
            .Append(total.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(9)).Append('\n');
        return table.ToString();
    }

    private static string DisplayName(string name) =>
        TrialPhaseNames.IsResidual(name) ? "not named" : name;
}
