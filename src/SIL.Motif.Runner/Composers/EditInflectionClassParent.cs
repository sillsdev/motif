using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Moves an existing inflection class, with its subclasses, under a parent class; a null parent makes it top-level.</summary>
public sealed record EditInflectionClassParentIntent(CanonicalId Class, CanonicalId? Parent);

/// <summary>Parses the closed class and required nullable parent.</summary>
public static class EditInflectionClassParentIntentParser
{
    public static EditInflectionClassParentIntent Parse(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Object)
            foreach (var property in input.EnumerateObject())
                if (property.Name.Contains("exclu", StringComparison.OrdinalIgnoreCase))
                    throw new Contract.Parsing.ContractParseException(InflectionClassRecipe.ExcludeRefusal);
        SoundSystemIntentParsing.Object(input, "EditInflectionClassParent", "class", "parent");
        if (!input.TryGetProperty("parent", out var parent))
            throw new Contract.Parsing.ContractParseException("'parent' is required: a class id, or null for top level.");
        return new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "class")),
            parent.ValueKind == JsonValueKind.Null ? null : LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "parent")));
    }
}

/// <summary>Lowers a class move to one <see cref="MoInflClassMoveOperationKinds.MoveToOwner"/>.</summary>
public static class EditInflectionClassParentComposer
{
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditInflectionClassParentIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var item = LexicalFormAuthoring.Resolve<IMoInflClass>(cache, intent.Class, "EditInflectionClassParent");
        var category = InflectionAuthoring.OwningCategory(item)
            ?? throw new InvalidOperationException("The class has no owning part of speech.");
        ICmObject to = category;
        if (intent.Parent is { } parentId)
            to = LexicalFormAuthoring.Resolve<IMoInflClass>(cache, parentId, "EditInflectionClassParent");
        MoInflClassMoveHandler.Require(item, to);
        var after = JsonSerializer.SerializeToElement(new
        {
            fromOwner = CanonicalId.FromGuid(item.Owner.Guid).Value,
            fromIsCategory = item.Owner is IPartOfSpeech,
            toOwner = CanonicalId.FromGuid(to.Guid).Value,
            toIsCategory = to is IPartOfSpeech,
        });
        return [new(CanonicalId.Mint(), MoInflClassMoveOperationKinds.MoveToOwner, target: LexicalFormAuthoring.Normalize(intent.Class),
            after: after, rationale: "Authored by the EditInflectionClassParent composer.")];
    }
}

/// <summary>The FieldWorks recipe that stands in for "all classes except X", named by refusals and warnings.</summary>
public static class InflectionClassRecipe
{
    public const string HelpPage = "docs/parser-help/workflow/inflection-classes-all-except.md";

    public const string ExcludeRefusal =
        "FieldWorks has no 'all classes except X' (ADR 0037). Make X a top-level class, move every other class under one parent " +
        "with compose-edit-inflection-class-parent, restrict the affix to that parent with compose-edit-affix-inflection-classes, " +
        "and give the part of speech a default class under the parent with compose-edit-part-of-speech-inflection-class-default. " +
        "See " + HelpPage + ".";
}
