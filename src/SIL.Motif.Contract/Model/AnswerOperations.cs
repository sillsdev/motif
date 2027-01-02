using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Canonicalization;

namespace SIL.Motif.Contract.Model;

/// <summary>
/// The Answers of a Proposal: the operations a person or the Motif assistant records about reading changes.
/// An Answer is outside the intent digest, so recording one never makes a Trial stale; its own digest is
/// <see cref="Digest(Proposal)"/>.
/// </summary>
/// <remarks>
/// An Answer is one <see cref="RecordKind"/> operation carrying the answer, plus any FieldWorks operations that
/// write it; every one of them names the answer in its <c>extensions</c> under <see cref="ExtensionName"/>.
/// </remarks>
public static class AnswerOperations
{
    /// <summary>The kind of the operation that records one Answer and changes nothing in the project.</summary>
    public const string RecordKind = "analysis/answer/record";

    /// <summary>The extension member that marks an operation as part of an Answer.</summary>
    public const string ExtensionName = "answer";

    /// <summary>The algorithm of <see cref="Digest(Proposal)"/>.</summary>
    public const string Algorithm = "motif-answers-v1/rfc8785/sha256";

    /// <summary>Whether the operation belongs to an Answer, and so stays out of the intent digest, the Dry Run and the Trial.</summary>
    public static bool IsAnswer(OperationEnvelope operation) =>
        operation.Kind == RecordKind ||
        operation.Extensions is { ValueKind: JsonValueKind.Object } extensions && extensions.TryGetProperty(ExtensionName, out _);

    /// <summary>
    /// Whether a new Answer by <paramref name="by"/> on the change replaces this operation: the same author's earlier Answer on it,
    /// or the assistant's pending Correction of it, which a person's Answer settles.
    /// </summary>
    public static bool ReplacedBy(OperationEnvelope operation, string change, string by)
    {
        if (operation.Extensions is not { ValueKind: JsonValueKind.Object } extensions ||
            !extensions.TryGetProperty(ExtensionName, out var marker) || marker.ValueKind != JsonValueKind.Object ||
            !marker.TryGetProperty("change", out var named) || named.GetString() != change) return false;
        var earlier = marker.TryGetProperty("by", out var author) ? author.GetString() : null;
        var pendingCorrection = earlier == AnswerAuthors.Assistant && marker.TryGetProperty("correction", out var flag) &&
            flag.ValueKind == JsonValueKind.True;
        return earlier == by || (by == AnswerAuthors.Person && pendingCorrection);
    }

    /// <summary>The contract versions a Proposal needs for its grammar operations: a group only Answers use is left out.</summary>
    public static IReadOnlyDictionary<string, string> VersionsWithoutAnswers(Proposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var keptGroups = proposal.Operations.Where(operation => !IsAnswer(operation))
            .Select(operation => OperationKind.GetGroup(operation.Kind)).ToHashSet(StringComparer.Ordinal);
        var answerOnly = proposal.Operations.Where(IsAnswer).Select(operation => OperationKind.GetGroup(operation.Kind))
            .Where(group => !keptGroups.Contains(group)).ToHashSet(StringComparer.Ordinal);
        return proposal.ContractVersions.Where(pair => !answerOnly.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    /// <summary>The Proposal without its Answers: its grammar operations only.</summary>
    public static Proposal WithoutAnswers(Proposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (!proposal.Operations.Any(IsAnswer)) return proposal;
        var kept = proposal.Operations.Where(operation => !IsAnswer(operation)).ToArray();
        var versions = VersionsWithoutAnswers(proposal);
        return new Proposal(versions, proposal.ProposalId, proposal.Requires, kept, proposal.Extensions);
    }

    /// <summary>The operations marked as part of an Answer whose change has no record in the Proposal, such as what is left after the record was removed.</summary>
    public static IReadOnlyList<OperationEnvelope> Orphaned(Proposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var recorded = Records(proposal).Select(record => record.Change).Where(change => change is not null).ToHashSet(StringComparer.Ordinal);
        return [.. proposal.Operations.Where(operation => operation.Kind != RecordKind &&
            operation.Extensions is { ValueKind: JsonValueKind.Object } extensions && extensions.TryGetProperty(ExtensionName, out var marker) &&
            marker.ValueKind == JsonValueKind.Object && marker.TryGetProperty("change", out var change) &&
            !recorded.Contains(change.GetString()))];
    }

    /// <summary>The Answer records of a Proposal, in order.</summary>
    public static IReadOnlyList<AnswerRecord> Records(Proposal proposal) =>
        [.. proposal.Operations.Where(operation => operation.Kind == RecordKind && operation.After is not null)
            .Select(operation => AnswerRecord.Parse(operation.After!.Value))];

    /// <summary>
    /// The digest of the Proposal's Answers, as <c>sha256:</c> and 64 hex characters. The same set of Answers gives the
    /// same digest whatever order they were recorded in; a Proposal with none has a digest of its own.
    /// </summary>
    public static string Digest(Proposal proposal) => Digest(Records(proposal));

    /// <summary>The digest of these Answers.</summary>
    public static string Digest(IEnumerable<AnswerRecord> records)
    {
        var payloads = records.Select(record => CanonicalJson.Canonicalize(record.ToPayload().GetRawText()))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return IntentDigest.Sha256Of(CanonicalJson.CanonicalizeToUtf8(
            "{\"algorithm\":\"" + Algorithm + "\",\"answers\":[" + string.Join(',', payloads) + "]}"));
    }
}

/// <summary>The decisions an Answer can record.</summary>
public static class AnswerDecisions
{
    public const string Approve = "approve";
    public const string Disapprove = "disapprove";
    public const string Misspelled = "misspelled";

    /// <summary>The decisions in the order they are listed.</summary>
    public static readonly IReadOnlyList<string> All = [Approve, Disapprove, Misspelled];
}

/// <summary>Who recorded an Answer.</summary>
public static class AnswerAuthors
{
    /// <summary>A person: the CLI without <c>--autonomous</c>.</summary>
    public const string Person = "person";

    /// <summary>The Motif assistant: an MCP caller, or a CLI call under <c>--autonomous</c>.</summary>
    public const string Assistant = "assistant";
}

/// <summary>One Answer: a decision on one change or one signature group, or a Promote of the assistant's Agent Approvals.</summary>
/// <param name="Word">The word the change belongs to, in NFC.</param>
/// <param name="Change">The change id, or null for a group Answer expanded to this word without one.</param>
/// <param name="Group">The signature group id, when the Answer named a group.</param>
/// <param name="Decision">One of <see cref="AnswerDecisions"/>, or <c>promote</c>.</param>
/// <param name="By">One of <see cref="AnswerAuthors"/>.</param>
/// <param name="Held">Whether the FieldWorks project holds the wordform, so its operations carry the Answer.</param>
/// <param name="Signature">The id of the Reading signature the Answer is about, when it has one.</param>
/// <param name="Rationale">Why, for a Correction or when the caller gave one.</param>
/// <param name="Correction">Whether the Answer overturns a person's decision.</param>
/// <param name="IntendedForm">The intended spelling of a misspelling, when the caller gave one.</param>
/// <param name="ResolvedDecision">The decision of the assistant's pending Correction this person's Answer settled, or null.</param>
/// <param name="ResolvedRationale">The rationale of that Correction, or null.</param>
public sealed record AnswerRecord(string Word, string? Change, string? Group, string Decision, string By, bool Held,
    string? Signature = null, string? Rationale = null, bool Correction = false, string? IntendedForm = null,
    string? ResolvedDecision = null, string? ResolvedRationale = null)
{
    /// <summary>The decision of a Promote.</summary>
    public const string Promote = "promote";

    private static readonly string[] Members =
        ["word", "change", "group", "decision", "by", "held", "signature", "rationale", "correction", "intendedForm", "resolvedDecision", "resolvedRationale"];

    /// <summary>The closed payload of the operation that records this Answer.</summary>
    public JsonElement ToPayload()
    {
        var values = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["word"] = Word, ["decision"] = Decision, ["by"] = By, ["held"] = Held,
        };
        if (Change is not null) values["change"] = Change;
        if (Group is not null) values["group"] = Group;
        if (Signature is not null) values["signature"] = Signature;
        if (Rationale is not null) values["rationale"] = Rationale;
        if (Correction) values["correction"] = true;
        if (IntendedForm is not null) values["intendedForm"] = IntendedForm;
        if (ResolvedDecision is not null) values["resolvedDecision"] = ResolvedDecision;
        if (ResolvedRationale is not null) values["resolvedRationale"] = ResolvedRationale;
        return JsonSerializer.SerializeToElement(values);
    }

    /// <summary>Reads the closed payload of a record operation.</summary>
    /// <exception cref="Parsing.ContractParseException">The payload is not a closed Answer.</exception>
    public static AnswerRecord Parse(JsonElement after)
    {
        const string kind = AnswerOperations.RecordKind;
        if (after.ValueKind != JsonValueKind.Object)
            throw new Parsing.ContractParseException($"'{kind}' operation 'after' must be an object.");
        foreach (var property in after.EnumerateObject())
            if (!Members.Contains(property.Name))
                throw new Parsing.ContractParseException($"'{kind}' operation 'after' has unknown member '{property.Name}'.");
        string Required(string name) => after.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: > 0 } text ? text
            : throw new Parsing.ContractParseException($"'{kind}' operation requires 'after.{name}' as a non-empty string.");
        var decision = Required("decision");
        if (decision != Promote && !AnswerDecisions.All.Contains(decision))
            throw new Parsing.ContractParseException($"'{kind}' operation 'after.decision' must be one of {string.Join(", ", AnswerDecisions.All)} or {Promote}.");
        var by = Required("by");
        if (by is not (AnswerAuthors.Person or AnswerAuthors.Assistant))
            throw new Parsing.ContractParseException($"'{kind}' operation 'after.by' must be 'person' or 'assistant'.");
        string? Optional(string name) => after.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        bool Flag(string name) => after.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        return new AnswerRecord(Required("word"), Optional("change"), Optional("group"),
            decision, by, Flag("held"), Optional("signature"), Optional("rationale"), Flag("correction"), Optional("intendedForm"),
            Optional("resolvedDecision"), Optional("resolvedRationale"));
    }

    /// <summary>What two records of one author about one change share, so a second replaces the first.</summary>
    public string Slot => (Change ?? Group ?? Word) + "|" + By;
}
