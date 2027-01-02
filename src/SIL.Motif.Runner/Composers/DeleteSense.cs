using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Deletes one sense, top-level or sub-sense, that carries content, with its sub-senses and examples.</summary>
/// <param name="Target">The sense to delete.</param>
/// <param name="Owner">The entry (for a top-level sense) or parent sense (for a sub-sense) that owns it, named so a wrong id is refused rather than deleted.</param>
/// <param name="Cascade">Must be <c>true</c> to confirm deleting descendant sub-senses and examples owned by the target sense.</param>
public sealed record DeleteSenseIntent(CanonicalId Target, CanonicalId Owner, bool Cascade = false);

/// <summary>Counts of owned objects beneath a sense that deleting it removes.</summary>
/// <param name="Subsenses">Descendant sub-senses at any depth under the target sense.</param>
/// <param name="Examples">Examples owned by the target sense or any of its descendant sub-senses.</param>
public readonly record struct SenseDescendantCounts(int Subsenses, int Examples)
{
    /// <summary>True when deleting the sense removes at least one sub-sense or example.</summary>
    public bool HasAny => Subsenses > 0 || Examples > 0;
}

/// <summary>Refusal thrown when a sense owns sub-senses or examples and the caller did not set <c>cascade: true</c>.</summary>
public sealed class DeleteSenseCascadeRefusalException(
    CanonicalId target, CanonicalId owner, ILexSense sense, SenseDescendantCounts counts)
    : ProposalRefusalException(
        RefusalCodes.DeleteSenseCascadeRequired,
        FailureReason.Refused,
        $"'DeleteSense': {SenseRemoval.Describe(sense)} owns {DeleteSenseComposer.FormatDescendants(counts)} " +
        "that would also be deleted. Review what goes, or re-run with \"cascade\": true to confirm deleting them.",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["target"] = target.Value,
            ["owner"] = owner.Value,
            ["subsenses"] = counts.Subsenses.ToString(CultureInfo.InvariantCulture),
            ["examples"] = counts.Examples.ToString(CultureInfo.InvariantCulture),
        });

/// <summary>Parses the closed JSON intent for deleting a sense.</summary>
public static class DeleteSenseIntentParser
{
    /// <summary>Reads the sense, its owner, and the optional <c>cascade</c> confirmation flag.</summary>
    public static DeleteSenseIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteSense", "target", "owner", "cascade");
        var cascade = false;
        if (authored.TryGetProperty("cascade", out var flag))
            cascade = flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean()
                : throw new ContractParseException("'DeleteSense': 'cascade' must be a Boolean.");
        return new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "target")),
            LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "owner")),
            cascade);
    }
}

/// <summary>
/// Lowers a sense deletion to one remove operation. LibLCM deletes a sense's owned
/// sub-senses and examples and silently drops references to it, so the composer declines a sense that anything refers
/// to, an entry's only sense unless the entry stays a variant of a stem (ADR 0003), and any sense with sub-senses or
/// examples unless <c>cascade: true</c> confirms the deletion. The sense's analysis is removed too, but only when no
/// remaining sense and no other object uses it.
/// </summary>
public static class DeleteSenseComposer
{
    /// <summary>The related-object kind carrying the descendant counts for a composed sense deletion.</summary>
    public const string DescendantsKind = "sense-descendants";

    private const string ConstructName = "DeleteSense";
    private const string Rationale = "Authored by the DeleteSense composer: the sense duplicates content kept elsewhere.";

    /// <summary>Composes the deletion without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, DeleteSenseIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var sense = ResolveSense(cache, intent.Target);
        if (sense.Owner.Guid != intent.Owner.ToGuid())
            throw new InvalidOperationException(
                $"'{ConstructName}': the sense belongs to a different owner than the one named.");
        var plan = SenseRemoval.Inspect(sense);
        var counts = CountDescendants(sense);
        if (counts.HasAny && !intent.Cascade)
            throw new DeleteSenseCascadeRefusalException(
                LexicalFormAuthoring.Normalize(intent.Target),
                LexicalFormAuthoring.Normalize(intent.Owner),
                sense,
                counts);
        var after = JsonSerializer.SerializeToElement(new
        {
            owner = CanonicalId.FromGuid(plan.Owner.Guid).Value,
            topLevel = plan.TopLevel,
            entry = CanonicalId.FromGuid(plan.Entry.Guid).Value,
            msas = plan.OrphanedAnalyses.Select(msa => CanonicalId.FromGuid(msa.Guid).Value).Order(StringComparer.Ordinal).ToArray(),
        });
        return [new(CanonicalId.Mint(), LexSenseRemoveOperationKinds.Remove,
            target: LexicalFormAuthoring.Normalize(intent.Target), after: after, rationale: Rationale)];
    }

    /// <summary>Reports how many sub-senses and examples are deleted with the target sense.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffected(LcmCache cache, DeleteSenseIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var sense = ResolveSense(cache, intent.Target);
        var counts = CountDescendants(sense);
        return
        [
            new ComposedRelatedObject(DescendantsKind, LexicalFormAuthoring.Normalize(intent.Target).Value,
                $"Deleted with {FormatDescendants(counts)}"),
        ];
    }

    /// <summary>Counts descendant sub-senses recursively across <c>SensesOS</c> and examples on the sense and its descendants.</summary>
    public static SenseDescendantCounts CountDescendants(ILexSense sense)
    {
        ArgumentNullException.ThrowIfNull(sense);
        var subsenses = 0;
        var examples = sense.ExamplesOS.Count;
        foreach (var child in sense.SensesOS)
        {
            var nested = CountDescendants(child);
            subsenses += 1 + nested.Subsenses;
            examples += nested.Examples;
        }
        return new SenseDescendantCounts(subsenses, examples);
    }

    internal static string FormatDescendants(SenseDescendantCounts counts) =>
        $"{counts.Subsenses} sub-sense(s) and {counts.Examples} example(s)";

    private static ILexSense ResolveSense(LcmCache cache, CanonicalId target) =>
        LexicalFormAuthoring.Resolve<ICmObject>(cache, target, ConstructName) as ILexSense
            ?? throw new InvalidOperationException($"'{ConstructName}': the target must be a sense.");
}
