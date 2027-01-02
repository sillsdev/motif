using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Adds or removes a lexical relation link (synonym, antonym, compare, part-whole, etc.) between two entries or senses.</summary>
public sealed record EditLexicalRelationIntent(
    string Action,
    CanonicalId RelationType,
    CanonicalId From,
    CanonicalId To);

/// <summary>Reads an <see cref="EditLexicalRelationIntent"/> and lowers it to create, remove-link, or delete operations.</summary>
public static class EditLexicalRelationComposer
{
    private const string Construct = "EditLexicalRelation";

    /// <summary>Reads and validates the closed intent JSON.</summary>
    public static EditLexicalRelationIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, Construct, "action", "relationType", "from", "to");
        var action = SoundSystemIntentParsing.Text(authored, "action").Trim();
        if (action is not ("add" or "remove"))
            throw new ArgumentException($"'{Construct}': 'action' must be 'add' or 'remove'.");
        var relationType = SoundSystemIntentParsing.Id(authored, "relationType");
        var from = SoundSystemIntentParsing.Id(authored, "from");
        var to = SoundSystemIntentParsing.Id(authored, "to");
        return new EditLexicalRelationIntent(action, relationType, from, to);
    }

    /// <summary>Lowers the intent against the current project state, validating mapping type rules and duplicates.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditLexicalRelationIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        if (intent.Action is not ("add" or "remove"))
            throw new ArgumentException($"'{Construct}': 'action' must be 'add' or 'remove'.");

        var relationType = LexicalRelationMapping.ResolveType(cache, intent.RelationType);
        var from = LexicalRelationMapping.ResolveTarget(cache, relationType, intent.From, "from");
        var to = LexicalRelationMapping.ResolveTarget(cache, relationType, intent.To, "to");
        LexicalRelationMapping.RequireDistinct(from, to);

        var typeId = CanonicalId.FromGuid(relationType.Guid);
        var fromId = CanonicalId.FromGuid(from.Guid);
        var toId = CanonicalId.FromGuid(to.Guid);

        if (intent.Action == "add")
        {
            if (LexicalRelationMapping.FindMatching(relationType, from.Guid, to.Guid) is { } existing)
                throw LexicalRelationMapping.Refuse(RefusalCodes.LexicalRelationAlreadyExists,
                    $"Relation type '{LexicalRelationMapping.TypeName(relationType)}' already links " +
                    $"{LexicalRelationMapping.DescribeTarget(from)} and {LexicalRelationMapping.DescribeTarget(to)} " +
                    $"(relation '{CanonicalId.FromGuid(existing.Guid).Value}').");

            var after = JsonSerializer.SerializeToElement(new
            {
                targets = new[] { fromId.Value, toId.Value },
            });
            return
            [
                new(CanonicalId.Mint(), LexicalRelationOperationKinds.Create,
                    target: typeId,
                    entityId: CanonicalId.Mint(),
                    after: after,
                    rationale: "Authored by the EditLexicalRelation composer."),
            ];
        }

        // Action == "remove": prefer deleting a 2-target relation; otherwise remove 'to' from a multi-target relation.
        var match = LexicalRelationMapping.FindMatching(relationType, from.Guid, to.Guid);
        if (match is null)
            throw LexicalRelationMapping.Refuse(RefusalCodes.LexicalRelationNotFound,
                $"No '{LexicalRelationMapping.TypeName(relationType)}' relation links " +
                $"{LexicalRelationMapping.DescribeTarget(from)} to {LexicalRelationMapping.DescribeTarget(to)}. " +
                "Run 'query lexical-relations' to inspect existing relations.");

        var referenceId = CanonicalId.FromGuid(match.Guid);
        var expectedTargets = match.TargetsRS.Select(item => CanonicalId.FromGuid(item.Guid).Value).ToArray();
        if (match.TargetsRS.Count <= 2)
        {
            var deleteAfter = JsonSerializer.SerializeToElement(new { expectedTargets });
            return
            [
                new(CanonicalId.Mint(), LexicalRelationOperationKinds.Delete,
                    target: referenceId,
                    after: deleteAfter,
                    rationale: "Authored by the EditLexicalRelation composer."),
            ];
        }

        var removeAfter = JsonSerializer.SerializeToElement(new
        {
            remove = toId.Value,
            expectedTargets,
        });
        return
        [
            new(CanonicalId.Mint(), LexicalRelationOperationKinds.RemoveLink,
                target: referenceId,
                after: removeAfter,
                rationale: "Authored by the EditLexicalRelation composer."),
        ];
    }
}
