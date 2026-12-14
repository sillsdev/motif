using System.Globalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;

namespace SIL.Motif.Commands;

/// <summary>The refusal a write verb gives when the text it was handed fails the Guide's wording check.</summary>
public static class GuideWordingRefusal
{
    /// <summary>The most distinct hits the facts list; the rest are counted in <c>hitsOmitted</c>.</summary>
    public const int MaxListed = 15;

    /// <summary>The warnings for the hits that do not block a write, one line each.</summary>
    public static IReadOnlyList<string> WarningLines(IEnumerable<GuideWordingHit> hits) =>
        GuideWording.Warnings(hits).GroupBy(hit => (hit.RuleId, hit.Text))
            .Select(group => $"Wording: '{group.Key.Text}' ({group.Key.RuleId}, line {group.First().Line}): {group.First().Reason} Consider: {group.First().Instead}.")
            .ToArray();

    /// <summary>A refusal that names every distinct blocking hit (rule, text), or null when there are none.</summary>
    public static Refusal? For(IReadOnlyList<GuideWordingHit> hits, string where = "")
    {
        hits = GuideWording.Blocking(hits);
        if (hits.Count == 0) return null;
        var invariant = CultureInfo.InvariantCulture;
        var distinct = hits.GroupBy(hit => (hit.RuleId, hit.Text)).Select(group => (First: group.First(), Count: group.Count())).ToArray();
        var facts = new Dictionary<string, string>
        {
            ["hitCount"] = hits.Count.ToString(invariant),
            ["distinctHits"] = distinct.Length.ToString(invariant),
        };
        var lines = new List<string>();
        for (var i = 0; i < Math.Min(distinct.Length, MaxListed); i++)
        {
            var (hit, count) = distinct[i];
            var key = "hit" + (i + 1).ToString(invariant);
            facts[key + ".rule"] = hit.RuleId;
            facts[key + ".text"] = hit.Text;
            facts[key + ".line"] = hit.Line.ToString(invariant);
            facts[key + ".count"] = count.ToString(invariant);
            facts[key + ".reason"] = hit.Reason;
            facts[key + ".instead"] = hit.Instead;
            lines.Add($"'{hit.Text}' ({hit.RuleId}, line {hit.Line}{(count > 1 ? $", {count} times" : "")}): use {hit.Instead}.");
        }
        if (distinct.Length > MaxListed) facts["hitsOmitted"] = (distinct.Length - MaxListed).ToString(invariant);
        var omitted = distinct.Length > MaxListed ? $" {distinct.Length - MaxListed} more are not listed." : "";
        return new Refusal(RefusalCodes.GuideWording, FailureReason.InvalidArgument,
            $"The text {where}uses wording a reader of the grammar does not share, so nothing was staged. Fix every item and repeat (the facts give each reason). "
            + string.Join(" ", lines) + omitted, facts);
    }
}
