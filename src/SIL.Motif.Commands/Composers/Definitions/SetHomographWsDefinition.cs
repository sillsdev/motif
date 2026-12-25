using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Commands;

/// <summary>Sets <c>LanguageProject.HomographWs</c> to a current vernacular writing system and resets homograph numbers.</summary>
internal sealed class SetHomographWsDefinition : ComposerDefinition<SetHomographWsIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-set-homograph-ws";

    /// <inheritdoc />
    public override string Composer => "SetHomographWs";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["sound-inventory"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(Field.Text("ws", required: true));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_set_homograph_ws");

    /// <inheritdoc />
    public override SetHomographWsIntent Parse(JsonElement authored) =>
        SetHomographWsIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, SetHomographWsIntent intent) =>
        SetHomographWsComposer.Build(context.Cache, intent);

    /// <summary>Reports the current <c>HomographWs</c> and how many entries currently carry a homograph number.</summary>
    public override IReadOnlyList<ComposedRelatedObject>? RelatedObjects(LcmCache cache, SetHomographWsIntent intent)
    {
        var currentWs = cache.LangProject.HomographWs ?? string.Empty;
        var currentLabel = currentWs.Length == 0 ? "(unset)" : currentWs;
        var numberedCount = cache.ServiceLocator.GetInstance<ILexEntryRepository>().AllInstances()
            .Count(entry => entry.IsValidObject && entry.HomographNumber > 0);
        return
        [
            new ComposedRelatedObject(
                "homographWs",
                intent.WritingSystem,
                $"HomographWs {currentLabel} -> {intent.WritingSystem}; {numberedCount} entries currently numbered.",
                []),
        ];
    }
}
