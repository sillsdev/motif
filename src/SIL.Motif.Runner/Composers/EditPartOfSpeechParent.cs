using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>A refusal of a category edit (a part of speech move or a stem category set by query), with its stable code and the call that fixes it.</summary>
public sealed class CategoryEditRefusalException(string code, string message, string next)
    : ProposalRefusalException(code, SIL.Motif.Contract.Responses.FailureReason.InvalidArgument, message,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["next"] = next });

/// <summary>Moves an existing part of speech, with its subcategories, under another part of speech; a null parent makes it top-level.</summary>
public sealed record EditPartOfSpeechParentIntent(CanonicalId PartOfSpeech, CanonicalId? Parent);

/// <summary>Parses the closed part of speech and required nullable parent.</summary>
public static class EditPartOfSpeechParentIntentParser
{
    public static EditPartOfSpeechParentIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, "EditPartOfSpeechParent", "partOfSpeech", "parent");
        if (!input.TryGetProperty("parent", out var parent))
            throw new Contract.Parsing.ContractParseException("'parent' is required: a part of speech id, or null for top level.");
        return new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "partOfSpeech")),
            parent.ValueKind == JsonValueKind.Null ? null : LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "parent")));
    }
}

/// <summary>Lowers a part of speech move to one <see cref="PartOfSpeechMoveOperationKinds.MoveToOwner"/>.</summary>
public static class EditPartOfSpeechParentComposer
{
    private const string Construct = "EditPartOfSpeechParent";

    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditPartOfSpeechParentIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var item = LexicalFormAuthoring.Resolve<IPartOfSpeech>(cache, intent.PartOfSpeech, Construct);
        ICmObject to = cache.LanguageProject.PartsOfSpeechOA
            ?? throw new InvalidOperationException("The project has no category list.");
        if (intent.Parent is { } parentId)
            to = LexicalFormAuthoring.Resolve<IPartOfSpeech>(cache, parentId, Construct);
        if (to.Guid == item.Owner?.Guid)
            throw new CategoryEditRefusalException(RefusalCodes.EditPartOfSpeechParentSameParent,
                $"'{Construct}': '{Name(item)}' already sits under {(to is IPartOfSpeech same ? $"'{Name(same)}'" : "the top level")}; nothing would move.",
                "motif query objects --project <fwdata> --where 'class is part_of_speech' --select id,label,parent");
        for (var current = to; current is not null; current = current.Owner)
            if (current.Guid == item.Guid)
                throw new CategoryEditRefusalException(RefusalCodes.EditPartOfSpeechParentCycle,
                    $"'{Construct}': '{Name(item)}' cannot go under '{Name((IPartOfSpeech)to)}', which is the category itself or one of its own subcategories; " +
                    "nothing was staged.",
                    "Pick a parent outside the category's subtree, or null for the top level; read the tree with " +
                    "motif query objects --project <fwdata> --where 'class is part_of_speech' --select id,label,parent");
        PartOfSpeechMoveHandler.Require(cache, item, to);
        var after = JsonSerializer.SerializeToElement(new
        {
            fromOwner = CanonicalId.FromGuid(item.Owner!.Guid).Value,
            fromIsList = item.Owner is ICmPossibilityList,
            toOwner = CanonicalId.FromGuid(to.Guid).Value,
            toIsList = to is ICmPossibilityList,
        });
        return [new(CanonicalId.Mint(), PartOfSpeechMoveOperationKinds.MoveToOwner, target: LexicalFormAuthoring.Normalize(intent.PartOfSpeech),
            after: after, rationale: "Authored by the EditPartOfSpeechParent composer.")];
    }

    private static string Name(IPartOfSpeech item) =>
        item.Name.BestAnalysisAlternative.Text is { Length: > 0 } text && text != "***" ? text : CanonicalId.FromGuid(item.Guid).Value;
}
