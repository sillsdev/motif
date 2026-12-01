using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Adds a vernacular writing system, as FieldWorks' Writing Systems, Add does.</summary>
internal sealed class AddVernacularWritingSystemDefinition : ComposerDefinition<AddVernacularWritingSystemIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-add-vernacular-writing-system";

    /// <inheritdoc />
    public override string Composer => "AddVernacularWritingSystem";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["sound-inventory"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("ws", required: true),
        Field.Text("name"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, InBatch: false, ToolName: "motif_add_vernacular_writing_system");

    /// <inheritdoc />
    public override AddVernacularWritingSystemIntent Parse(JsonElement authored) =>
        VernacularWritingSystemIntentParser.ParseAdd(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, AddVernacularWritingSystemIntent intent) =>
        AddVernacularWritingSystemComposer.Build(context.Cache, intent);
}

/// <summary>Makes one current vernacular writing system the default, the one FieldWorks' parser reads.</summary>
internal sealed class SetDefaultVernacularDefinition : ComposerDefinition<SetDefaultVernacularIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-default-vernacular";

    /// <inheritdoc />
    public override string Composer => "SetDefaultVernacular";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["sound-inventory"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(Field.Text("ws", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, InBatch: false, ToolName: "motif_set_default_vernacular");

    /// <inheritdoc />
    public override SetDefaultVernacularIntent Parse(JsonElement authored) =>
        VernacularWritingSystemIntentParser.ParseDefault(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetDefaultVernacularIntent intent) =>
        SetDefaultVernacularComposer.Build(context.Cache, intent);

    /// <summary>Counts by kind what has no form in the new default; the parser reads only that writing system.</summary>
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, SetDefaultVernacularIntent intent) =>
        SetDefaultVernacularWarning.Read(cache, intent.WritingSystem);
}

/// <summary>Fills one vernacular writing system's forms from another's through a script converter, as Bulk Edit, Transduce does.</summary>
internal sealed class TransduceFormsDefinition : ComposerDefinition<TransduceFormsIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-transduce-forms";

    /// <inheritdoc />
    public override string Composer => "TransduceForms";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["sound-inventory", "lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("from", required: true),
        Field.Text("to", required: true),
        Field.Text("converter"),
        Field.Text("rules"),
        Field.Text("rulesSha256"),
        Field.Text("kinds"),
        Field.Flag("overwrite"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, InBatch: false, ToolName: "motif_transduce_forms", CliRoute: "forms transduce");

    /// <inheritdoc />
    public override TransduceFormsIntent Parse(JsonElement authored) => TransduceFormsIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, TransduceFormsIntent intent) =>
        PlanFor(context.Cache, intent).Operations;

    /// <summary>
    /// The counts by kind and at most <see cref="TransduceFormsComposer.ExamplesPerKind"/> examples of each outcome of
    /// each kind, so a reader sees what the write does without a line for every form.
    /// </summary>
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, TransduceFormsIntent intent)
    {
        var plan = PlanFor(cache, intent);
        var lines = TransduceFormsComposer.Kinds.Select(kind => new ComposedRelatedObject(
            "transduceCounts", kind, $"{plan.Counts[kind].Filled} filled, {plan.Counts[kind].Skipped} skipped, {plan.Counts[kind].Failed} failed",
            plan.Examples.Where(example => example.Kind == kind)
                .Select(example => $"{example.Outcome}: {example.Source} -> {example.Result}").ToArray()));
        return lines.ToArray();
    }

    /// <inheritdoc />
    public override bool WritesDraftRationale => true;

    /// <inheritdoc />
    public override string? DraftRationale(TransduceFormsIntent intent) =>
        $"Fills `{intent.To}` from `{intent.From}` with the ICU converter {(intent.Rules is null ? intent.Converter : $"rules `{intent.Converter}` (the rules text is in this Draft's intent)")}, " +
        $"for {(intent.Kinds is null ? "all kinds of form" : string.Join(", ", intent.Kinds))}, once, and stores the result, as " +
        "FieldWorks' Bulk Edit, Transduce does (ADR 0037). Existing forms are kept" +
        (intent.Overwrite ? ", except where overwrite replaces them." : ".");

    // Lower and RelatedObjects share one plan, so ICU runs over every form once.
    [ThreadStatic] private static (LcmCache Cache, TransduceFormsIntent Intent, TransduceFormsPlan Plan)? _last;

    private static TransduceFormsPlan PlanFor(LcmCache cache, TransduceFormsIntent intent)
    {
        if (_last is { } last && ReferenceEquals(last.Cache, cache) && last.Intent == intent) return last.Plan;
        using var converter = intent.Rules is null
            ? SIL.Motif.Host.Converters.ScriptConverter.Open(intent.Converter)
            : SIL.Motif.Host.Converters.ScriptConverter.OpenRules(intent.Rules);
        var plan = TransduceFormsComposer.Plan(cache, intent, converter.Convert);
        _last = (cache, intent, plan);
        return plan;
    }
}

/// <summary>
/// Rewrites the literal segments of every environment from one writing system's phoneme codes to the default's. FieldWorks has no
/// bulk answer (a person retypes each environment), so this is a faster path over the same <c>StringRepresentation</c> (ADR 0003).
/// </summary>
internal sealed class RewriteEnvironmentsDefinition : ComposerDefinition<RewriteEnvironmentsIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-rewrite-environments";

    /// <inheritdoc />
    public override string Composer => "RewriteEnvironments";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["sound-inventory"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Text("from", required: true),
        Field.Text("to", required: true),
        Field.Ids("drop", IdRole.Opaque));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, InBatch: false, ToolName: "motif_rewrite_environments");

    /// <inheritdoc />
    public override RewriteEnvironmentsIntent Parse(JsonElement authored) => RewriteEnvironmentsIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, RewriteEnvironmentsIntent intent) =>
        RewriteEnvironmentsComposer.Build(context.Cache, intent);

    /// <inheritdoc />
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, RewriteEnvironmentsIntent intent) =>
        intent.Drop is { Count: > 0 } && RewriteEnvironmentsComposer.DropCounts(cache, intent) is { Count: > 0 } counts ? counts : null;
}
