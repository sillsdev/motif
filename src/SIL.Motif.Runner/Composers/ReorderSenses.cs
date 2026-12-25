using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Reorders all existing top-level senses of one lexical entry while keeping every sense id and link unchanged.</summary>
/// <param name="Entry">Canonical identity of the owning lexical entry.</param>
/// <param name="Senses">Full list of the entry's top-level sense ids in the requested order.</param>
/// <param name="ExpectedSenses">Optional current order guard; when given, must match the entry's current order exactly.</param>
public sealed record ReorderSensesIntent(
    CanonicalId Entry,
    IReadOnlyList<CanonicalId> Senses,
    IReadOnlyList<CanonicalId>? ExpectedSenses = null);

/// <summary>Parses the closed JSON intent for reordering an entry's top-level senses.</summary>
public static class ReorderSensesIntentParser
{
    private const string ConstructName = "ReorderSenses";

    /// <summary>Reads the entry, the full requested sense order, and optional expectedSenses guard.</summary>
    public static ReorderSensesIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "entry", "senses", "expectedSenses");
        return new ReorderSensesIntent(
            SoundSystemIntentParsing.Id(authored, "entry"),
            SoundSystemIntentParsing.Ids(authored, "senses", ordered: true),
            authored.TryGetProperty("expectedSenses", out _)
                ? SoundSystemIntentParsing.Ids(authored, "expectedSenses", ordered: true)
                : null);
    }
}

/// <summary>Lowers a <see cref="ReorderSensesIntent"/> into minimal identity-anchored moves on <c>LexEntry.SensesOS</c>.</summary>
public static class ReorderSensesComposer
{
    private const string ConstructName = "ReorderSenses";
    private const string Rationale = "Authored by the ReorderSenses composer.";

    /// <summary>Validates exact set membership (and optional order guard) and emits moves without altering any sense.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, ReorderSensesIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(intent.Senses);
        var entryId = LexicalFormAuthoring.Normalize(intent.Entry);
        var entry = LexicalFormAuthoring.Resolve<ILexEntry>(cache, entryId, ConstructName);
        var current = entry.SensesOS.Select(sense => CanonicalId.FromGuid(sense.Guid)).ToArray();
        var requested = Unique(intent.Senses.Select(LexicalFormAuthoring.Normalize).ToArray(), "senses");

        if (intent.ExpectedSenses is { } expectedRaw)
        {
            var expected = Unique(expectedRaw.Select(LexicalFormAuthoring.Normalize).ToArray(), "expectedSenses");
            if (!expected.SequenceEqual(current))
                throw new InvalidOperationException(
                    $"'{ConstructName}': entry '{entryId.Value}' senses differ from the expected order.");
        }

        if (current.Length != requested.Length || !current.ToHashSet().SetEquals(requested))
            throw new InvalidOperationException(
                $"'{ConstructName}': 'senses' must contain exactly the current top-level senses of entry '{entryId.Value}'.");

        var source = mintId ?? (() => CanonicalId.Mint());
        var edits = OrderedSequenceDiff.Create(current, requested);
        var operations = new List<OperationEnvelope>(edits.Count);
        CanonicalId? previousOperation = null;
        foreach (var edit in edits)
        {
            if (edit.Kind != OrderedSequenceEditKind.Move || edit.Placement is null)
                throw new InvalidOperationException("Sense reordering may only move existing senses.");
            var operationId = LexicalFormAuthoring.Normalize(source());
            operations.Add(new OperationEnvelope(
                operationId,
                LexEntrySensesMoveOperationKinds.MoveSenses,
                target: entryId,
                after: JsonSerializer.SerializeToElement(new { member = edit.Member.Value }),
                placement: edit.Placement,
                dependsOn: previousOperation is { } previous
                    ? [new OperationDependency(previous)]
                    : null,
                rationale: Rationale));
            previousOperation = operationId;
        }
        return operations;
    }

    private static CanonicalId[] Unique(CanonicalId[] ids, string name)
    {
        if (ids.Distinct().Count() != ids.Count())
            throw new InvalidOperationException($"'{ConstructName}': '{name}' must contain unique sense identities.");
        return ids;
    }
}
