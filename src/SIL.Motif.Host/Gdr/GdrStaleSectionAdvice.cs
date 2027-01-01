using System.Globalization;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Host.Gdr;

/// <summary>
/// Advisory findings for Guide sections whose linked objects (or siblings under the same parent on create)
/// changed in an applied Receipt (or pending Trial Proposal) newer than the section's last text change.
/// Appending a decision under <c>Decisions</c> does not refresh it; reaffirming an owned pattern does.
/// </summary>
public static class GdrStaleSectionAdvice
{
    /// <summary>A Proposal being evaluated in a Trial before its Receipt exists in the store.</summary>
    public sealed record PendingProposal(string ProposalId, IReadOnlyList<OperationEnvelope> Operations);

    private const int SubjectCap = 10;
    private const string DiscussionField = "CmPossibility.Discussion";
    private static readonly UTF8Encoding Utf8NoBom = new(false, true);

    private sealed record AppliedProposal(string ProposalId, DateTimeOffset AppliedUtc, IReadOnlyList<OperationEnvelope> Operations);

    /// <summary>
    /// Returns one advisory <c>guide.section-stale</c> finding per stale section, in outline order.
    /// </summary>
    public static IReadOnlyList<GdrSyncFinding> Findings(LcmCache cache, MotifDatabase database,
        IReadOnlyList<PendingProposal>? pending = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(database);
        var index = GuideLinkIndex.Build(cache);
        if (index.Sections.Count == 0) return [];
        var applied = ReadReceipts(database).ToList();
        if (pending is { Count: > 0 })
        {
            var nextUtc = applied.Count == 0
                ? DateTimeOffset.UtcNow
                : applied.Max(item => item.AppliedUtc).AddTicks(1);
            if (DateTimeOffset.UtcNow > nextUtc) nextUtc = DateTimeOffset.UtcNow;
            foreach (var item in pending)
            {
                applied.Add(new AppliedProposal(item.ProposalId, nextUtc, item.Operations));
                nextUtc = nextUtc.AddTicks(1);
            }
        }
        if (applied.Count == 0) return [];

        var lastTextChange = new Dictionary<Guid, DateTimeOffset>();
        var linkedChanges = new Dictionary<Guid, List<(DateTimeOffset Utc, string ProposalId)>>();
        var sectionById = index.Sections.ToDictionary(section => section.CanonicalIdText, section => section.Id, StringComparer.Ordinal);
        var patternSections = index.Sections
            .SelectMany(section => section.Patterns.Select(pattern => (pattern.Id, section.Id)))
            .GroupBy(pair => pair.Item1)
            .ToDictionary(group => group.Key, group => group.First().Item2);

        foreach (var receipt in applied)
        {
            // Drop decision-only paragraph appends so they neither refresh lastTextChange nor hide edits.
            var substantive = receipt.Operations.Where(operation => !IsDecisionOnlyParagraphEdit(operation)).ToArray();
            if (substantive.Length == 0) continue;

            foreach (var operation in substantive)
                foreach (var sectionId in TextChangedSections(operation, index, patternSections))
                    if (!lastTextChange.TryGetValue(sectionId, out var prev) || receipt.AppliedUtc > prev)
                        lastTextChange[sectionId] = receipt.AppliedUtc;

            foreach (var hit in GuideSectionImpact.Compute(index, cache, substantive))
            {
                if (hit.Reason != GuideSectionImpact.Linked) continue;
                if (!sectionById.TryGetValue(hit.Id, out var sectionId)) continue;
                if (!linkedChanges.TryGetValue(sectionId, out var list)) linkedChanges[sectionId] = list = [];
                list.Add((receipt.AppliedUtc, receipt.ProposalId));
            }
        }

        var findings = new List<GdrSyncFinding>();
        foreach (var section in index.Sections)
        {
            if (!linkedChanges.TryGetValue(section.Id, out var changes)) continue;
            var hasLastEdit = lastTextChange.TryGetValue(section.Id, out var lastEdit);
            var newer = changes.Where(change => !hasLastEdit || change.Utc > lastEdit)
                .Select(change => change.ProposalId).Distinct(StringComparer.Ordinal).ToArray();
            if (newer.Length == 0) continue;
            var label = section.Number.Length > 0 ? section.Number : section.Title;
            var shown = string.Join(", ", newer.Take(SubjectCap)) + (newer.Length > SubjectCap ? ", ..." : "");
            var editTarget = section.Number.Length > 0 ? section.Number : section.CanonicalIdText;
            var since = hasLastEdit ? $"after its last text change ({lastEdit:yyyy-MM-dd})" : "with no recorded text change";
            findings.Add(new GdrSyncFinding(
                GdrSyncCodes.SectionStale,
                $"{label} ({section.Title}): {newer.Length} applied Proposal(s) ({shown}) changed objects it describes {since}. " +
                $"Review the section and update it with 'motif guide edit {editTarget} --from-file <file.md>' (a decision record alone does not refresh it).",
                label, null, null, newer.Length, newer.Take(SubjectCap).ToArray()));
        }
        return findings;
    }

    private static IEnumerable<Guid> TextChangedSections(OperationEnvelope operation, GuideLinkIndex index,
        IReadOnlyDictionary<Guid, Guid> patternSections)
    {
        if (operation.Kind == GdrSectionOperationKinds.Create && operation.EntityId is { } created)
        {
            var id = created.ToGuid();
            if (index.ById(id) is not null) yield return id;
            yield break;
        }
        if (operation.Kind == GuidePatternOperationKinds.Reaffirm && operation.Target is { } pattern &&
            patternSections.TryGetValue(pattern.ToGuid(), out var ownerSection))
        {
            yield return ownerSection;
            yield break;
        }
        if (operation.Kind is TextRichStringOperationKinds.Set or TextParagraphsOperationKinds.Set &&
            operation.Target is { } target)
        {
            var id = target.ToGuid();
            if (index.ById(id) is not null) yield return id;
        }
    }

    /// <summary>
    /// True when <c>text/setParagraphs</c> appends only blank lines, Decisions headings, or decision bullets.
    /// </summary>
    public static bool IsDecisionOnlyParagraphEdit(OperationEnvelope operation)
    {
        if (operation.Kind != TextParagraphsOperationKinds.Set || operation.After is not { } after) return false;
        TextParagraphsPayload payload;
        try { payload = TextParagraphsPayload.Parse(after); }
        catch (Exception ex) when (ex is ContractParseException or InvalidOperationException) { return false; }
        if (payload.Field != DiscussionField || payload.Removed.Count > 0 || payload.Changed.Count == 0) return false;
        foreach (var change in payload.Changed)
        {
            if (change.Key is not null &&
                (!payload.Expected.TryGetValue(change.Key, out var previous) || !string.IsNullOrWhiteSpace(previous.Text)))
                return false;
            var text = string.Concat(change.Runs.Select(run => run.Text)).Trim();
            if (text.Length == 0) continue;
            if (GdrSyncChecker.HeadingLevel(change.Style) > 0 &&
                text.TrimEnd(':').Trim().Equals("Decisions", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsDecisionLine(change.Style, text)) continue;
            return false;
        }
        return true;
    }

    private static bool IsDecisionLine(string? style, string text) =>
        (text.StartsWith("- ", StringComparison.Ordinal) ||
            style?.Contains("Bullet", StringComparison.OrdinalIgnoreCase) == true ||
            style?.Contains("List", StringComparison.OrdinalIgnoreCase) == true) &&
        text.Contains(", I am choosing ", StringComparison.Ordinal) &&
        text.Contains(", because ", StringComparison.Ordinal);

    private static IReadOnlyList<AppliedProposal> ReadReceipts(MotifDatabase database)
    {
        var results = new List<(string ProposalId, string RawUtc, DateTimeOffset Utc, string ReceiptId, IReadOnlyList<OperationEnvelope> Ops)>();
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.ProposalId, r.RecordedUtc, r.ReceiptId, rv.ProposalJson
            FROM Receipts r
            JOIN ProposalRevisions rv ON rv.ProposalId = r.ProposalId AND rv.IntentDigest = r.IntentDigest
            ORDER BY r.RecordedUtc ASC, r.ReceiptId ASC;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var proposalId = reader.GetString(0);
            var rawUtc = reader.GetString(1);
            var receiptId = reader.GetString(2);
            var utc = DateTimeOffset.TryParse(rawUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed : DateTimeOffset.MinValue;
            try
            {
                var json = reader[3] is byte[] bytes
                    ? Utf8NoBom.GetString(ProposalRevisionStorage.Decode(bytes)).TrimStart('\uFEFF')
                    : reader.GetString(3);
                var proposal = ProposalJsonParser.Parse(json);
                results.Add((proposalId, rawUtc, utc, receiptId, proposal.Operations));
            }
            catch (Exception ex) when (ex is ContractParseException or System.Text.Json.JsonException or DecoderFallbackException or InvalidDataException)
            {
            }
        }
        return results
            .OrderBy(item => item.Utc)
            .ThenBy(item => item.RawUtc, StringComparer.Ordinal)
            .ThenBy(item => item.ReceiptId, StringComparer.Ordinal)
            .Select(item => new AppliedProposal(item.ProposalId, item.Utc, item.Ops))
            .ToArray();
    }
}
