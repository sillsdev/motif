using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Runtime.Review;

internal sealed record TrialReviewParsimonySnapshot(string ResultDigest,
    IReadOnlyList<ParsimonyPair> Pins, ReviewFindingDelta Findings, IReadOnlyList<ReviewSectionItem> Rows);

/// <summary>The Parsimony section of a review report, read from the comparison the Trial stored.</summary>
internal static class TrialReviewParsimony
{
    /// <summary>Null when the Trial stored no comparison or no check ran, so the report says it is unavailable.</summary>
    internal static TrialReviewParsimonySnapshot? Read(JobRecord trial)
    {
        var stored = Stored(trial.ResultJson);
        if (stored is not { NotAvailableReason: null }) return null;
        var measures = new List<ReviewMeasureDelta>();
        var pins = new List<ParsimonyPair>();
        var rows = new List<ReviewSectionItem>();
        foreach (var check in stored.Checks)
        {
            measures.Add(new ReviewMeasureDelta("grammar", check.MeasureId, check.Unit,
                [.. check.Added.Select(item => item.FindingId)], [.. check.Removed.Select(item => item.FindingId)],
                [.. check.EvidenceChanged.Select(item => item.FindingId)], check.Limitation));
            pins.Add(new ParsimonyPair("grammar", check.MeasureId, null, null));
            foreach (var (change, findings) in new[]
                     {
                         (FindingChange.Added, check.Added), (FindingChange.Removed, check.Removed),
                         (FindingChange.EvidenceChanged, check.EvidenceChanged),
                         (FindingChange.Unchanged, check.Unchanged),
                     })
            foreach (var finding in findings)
                rows.Add(new ReviewSectionItem("parsimony", new FindingRow(
                        check.MeasureId + ":" + finding.FindingId, check.MeasureId, finding.FindingId, change,
                        "grammar", check.Unit, check.Tier, null, finding.EvidenceDigest, []),
                    Group: check.MeasureId, Outcome: change.ToString().ToLowerInvariant(),
                    Flags: change == FindingChange.Added ? [ReviewFlagId.NewWarningsOrParsimony] : [],
                    Changed: change != FindingChange.Unchanged));
        }
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(stored, MotifJson.CreateOptions())));
        return new TrialReviewParsimonySnapshot(digest, pins, new ReviewFindingDelta([], [], measures, []), rows);
    }

    private static TrialParsimony? Stored(string? resultJson)
    {
        if (resultJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("parsimony", out var block)
                    ? block.Deserialize<TrialParsimony>(MotifJson.CreateOptions()) : null;
        }
        catch (JsonException) { return null; }
    }
}
