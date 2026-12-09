using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

internal static class HypothesisRenderer
{
    public static string RenderChanged(HypothesisResponse response)
    {
        var h = response.Hypothesis;
        var text = new StringBuilder();
        text.AppendLine($"{h.HypothesisId} {h.Status}: {h.Change}{Condition(h.Environment, h.HostClass, h.Slot)}");
        text.AppendLine($"  {h.Statement}");
        if (h.Tests.Count > 0)
            text.AppendLine($"  Latest test {h.Tests[^1].TestNumber}: {h.Tests[^1].Verdict}, margin {h.Tests[^1].Margin}");
        if (response.NonWords is { } nonWords)
        {
            text.AppendLine($"  Real words: {nonWords.RealHits} of {nonWords.Forms} predicted forms attested ({nonWords.RealRate:P1}).");
            text.AppendLine($"  Non-words ({nonWords.Kind}, letters {string.Join(", ", nonWords.Letters)}): {nonWords.NonWordHits} of {nonWords.Forms} attested anyway ({nonWords.NonWordRate:P1}).");
            foreach (var note in nonWords.Notes) text.AppendLine($"  {note}");
        }
        if (response.Neighbours.Count > 0)
        {
            text.AppendLine("  Neighbours on this shape:");
            foreach (var n in response.Neighbours)
                text.AppendLine($"    {n.HypothesisId} {n.Status} ({n.Mechanism}){(n.LatestVerdict is null ? "" : ", " + n.LatestVerdict)}");
        }
        return text.ToString();
    }

    public static string RenderNeighbours(HypothesisNeighboursResponse response)
    {
        var text = new StringBuilder();
        if (response.Neighbours.Count == 0)
            return $"No hypothesis on record for {response.Query}.{Environment.NewLine}";
        text.AppendLine($"{response.Neighbours.Count} on record for {response.Query}" +
            $"{(response.HasPassed ? "; a passed rule stands: widen or merge it" : "")}" +
            $"{(response.HasFailedAttempt ? "; a rule attempt failed, so a list is allowed" : "")}:");
        foreach (var n in response.Neighbours)
            text.AppendLine($"  {n.HypothesisId} {n.Status} ({n.Mechanism}){(n.LatestVerdict is null ? "" : ", " + n.LatestVerdict)}: {n.Statement}");
        if (response.Out is { } written) text.AppendLine($"Wrote {written.Rows:N0} rows to {written.Path} ({written.Sha256}).");
        if (response.NextCursor is { } next)
            text.AppendLine($"Showing {response.Neighbours.Count:N0} of {response.Total:N0} rows. Next: {response.NextStep ?? "read with cursor " + next}");
        return text.ToString();
    }

    public static string RenderList(HypothesisListResponse response)
    {
        if (response.Hypotheses.Count == 0) return $"No hypotheses.{Environment.NewLine}";
        var text = new StringBuilder();
        text.AppendLine($"Hypotheses {response.Hypotheses.Count} of {response.Total}:");
        foreach (var h in response.Hypotheses)
            text.AppendLine($"  {h.HypothesisId}  {h.Status}  {h.Change}{Condition(h.Environment, h.HostClass, h.Slot)}  {h.Statement}");
        return text.ToString();
    }

    private static string Condition(string environment, string hostClass, string slot)
    {
        var parts = new[] { environment, hostClass, slot }.Where(p => p.Length > 0).ToList();
        return parts.Count == 0 ? "" : " (" + string.Join("; ", parts) + ")";
    }
}
