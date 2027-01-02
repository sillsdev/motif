using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Compares Parsimony decisions by their whole logical value, never by their minted identities.</summary>
internal static class ParsimonyDecisionIdentity
{
    private static readonly string[] MintedMembers = ["projectId", "judgmentId", "revisionId", "replaces"];

    /// <summary>The key of a decision as it would be stored, excluding minted ids and Report or Proposal provenance.</summary>
    internal static string KeyOf(RecordParsimonyDispositionIntent intent, string projectId, JudgmentActor actor)
    {
        // Placeholder ids are valid so the codec accepts the value; the key drops them.
        var judgment = RecordParsimonyDispositionComposer.JudgmentFor(intent, projectId,
            CanonicalId.Mint().Value, CanonicalId.Mint().Value, proposalId: null, actor);
        return KeyOf(judgment);
    }

    /// <summary>Whether an effective person's Ruling already stands in the saved project for this finding and evidence.</summary>
    internal static bool HasPersonRuling(LcmCache cache, RecordParsimonyDispositionIntent intent)
    {
        var subjectKey = HumanJudgmentCodec.SubjectKey(intent.Subject);
        var lineage = JudgmentLineageResolver.Resolve(HumanJudgmentReader.Read(cache));
        var revisions = lineage.Revisions.ToDictionary(item => item.RevisionId, StringComparer.Ordinal);
        return lineage.Heads
            .Where(head => head.State == "effective")
            .Select(head => revisions.GetValueOrDefault(head.RevisionId))
            .OfType<HumanJudgmentRevisionProjection>()
            .Any(item => MatchesPersonRuling(item.Judgment, intent, subjectKey));
    }

    /// <summary>Whether a Draft already stages a person's Ruling for this finding and evidence.</summary>
    internal static bool HasStagedPersonRuling(
        IEnumerable<OperationEnvelope> operations, string projectId, RecordParsimonyDispositionIntent intent)
    {
        var subjectKey = HumanJudgmentCodec.SubjectKey(intent.Subject);
        var all = operations as IReadOnlyList<OperationEnvelope> ?? operations.ToArray();
        JudgmentRecordOperations.StagedParagraphIndex? paragraphs = null;
        foreach (var operation in all)
        {
            if (operation.Kind != HumanJudgmentCustomFieldOperationKinds.Set ||
                operation.Target is null ||
                operation.After is not { } after ||
                !after.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.String)
                continue;
            paragraphs ??= new JudgmentRecordOperations.StagedParagraphIndex(all);
            try
            {
                var judgment = HumanJudgmentCodec.Read(text.GetString()!, null,
                    paragraphs.StagedParagraphs(operation.Target!.Value),
                    projectId, operation.Target!.Value.Value).Judgment;
                if (MatchesPersonRuling(judgment, intent, subjectKey))
                    return true;
            }
            catch (FormatException)
            {
            }
        }
        return false;
    }

    private static bool MatchesPersonRuling(
        HumanJudgment judgment, RecordParsimonyDispositionIntent intent, string subjectKey) =>
        JudgmentActor.IsPerson(judgment.Actor) &&
        judgment.Body is DispositionJudgment disposition &&
        disposition.MeasureId == intent.MeasureId &&
        HumanJudgmentCodec.SubjectKey(disposition.Subject) == subjectKey &&
        string.Equals(disposition.EvidenceDigest, intent.EvidenceDigest, StringComparison.OrdinalIgnoreCase) &&
        disposition.EvidenceContract == intent.EvidenceContract;

    /// <summary>Whether a current, non-superseded disposition in the saved project has the same key.</summary>
    internal static bool IsRecorded(LcmCache cache, string key)
    {
        var lineage = JudgmentLineageResolver.Resolve(HumanJudgmentReader.Read(cache));
        return lineage.Revisions.Any(item => item.State == "head" &&
            item.Judgment.Body is DispositionJudgment && KeyOf(item.Judgment) == key);
    }

    /// <summary>Whether a Draft already stages a disposition with the same key.</summary>
    internal static bool IsStaged(IEnumerable<OperationEnvelope> operations, string projectId, string key)
    {
        var all = operations as IReadOnlyList<OperationEnvelope> ?? operations.ToArray();
        JudgmentRecordOperations.StagedParagraphIndex? paragraphs = null;
        foreach (var operation in all)
        {
            if (operation.Kind != HumanJudgmentCustomFieldOperationKinds.Set ||
                operation.Target is null ||
                operation.After is not { } after ||
                !after.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.String)
                continue;
            paragraphs ??= new JudgmentRecordOperations.StagedParagraphIndex(all);
            if (IsSameStagedDecision(paragraphs, operation, text.GetString()!, projectId, key))
                return true;
        }
        return false;
    }

    private static bool IsSameStagedDecision(
        JudgmentRecordOperations.StagedParagraphIndex paragraphs, OperationEnvelope operation, string text,
        string projectId, string key)
    {
        try
        {
            var judgment = HumanJudgmentCodec.Read(text, null,
                paragraphs.StagedParagraphs(operation.Target!.Value),
                projectId, operation.Target!.Value.Value).Judgment;
            return judgment.Body is DispositionJudgment && KeyOf(judgment) == key;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string KeyOf(HumanJudgment judgment)
    {
        var node = JsonNode.Parse(HumanJudgmentCodec.ToJson(judgment))!.AsObject();
        foreach (var member in MintedMembers) node.Remove(member);
        // Report and Proposal ids are provenance: a re-run measure reissues the Report for the same finding.
        if (node["source"] is JsonObject source)
        {
            source.Remove("reportId");
            source.Remove("proposalId");
        }
        return CanonicalJson.Canonicalize(node.ToJsonString());
    }
}
