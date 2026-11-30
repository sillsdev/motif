using System.Text.Json;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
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
        new(CommandSurface.AdvancedAi, AgentClass.Draft, ToolName: "motif_add_vernacular_writing_system");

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
        new(CommandSurface.AdvancedAi, AgentClass.Draft, ToolName: "motif_set_default_vernacular");

    /// <inheritdoc />
    public override SetDefaultVernacularIntent Parse(JsonElement authored) =>
        VernacularWritingSystemIntentParser.ParseDefault(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetDefaultVernacularIntent intent) =>
        SetDefaultVernacularComposer.Build(context.Cache, intent);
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
        Field.Text("converter", required: true),
        Field.Flag("overwrite"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.AdvancedAi, AgentClass.Draft, ToolName: "motif_transduce_forms");

    /// <inheritdoc />
    public override TransduceFormsIntent Parse(JsonElement authored) => TransduceFormsIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, TransduceFormsIntent intent)
    {
        using var converter = SIL.Motif.Host.Converters.ScriptConverter.Open(intent.Converter);
        return TransduceFormsComposer.Build(context.Cache, intent, converter.Convert);
    }
}
