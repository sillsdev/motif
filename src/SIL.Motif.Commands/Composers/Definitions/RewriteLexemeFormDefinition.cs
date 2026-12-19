using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Rewrites the lexeme forms of existing entries, optionally keeping the old spelling as the citation form.</summary>
internal sealed class RewriteLexemeFormDefinition : ComposerDefinition<RewriteLexemeFormIntent>
{
    /// <inheritdoc />
    public override string Verb => "compose-rewrite-lexeme-form";

    /// <inheritdoc />
    public override string Composer => "RewriteLexemeForm";

    /// <inheritdoc />
    public override IReadOnlyList<string> Subjects { get; } = ["lexical-entries-and-glosses"];

    /// <inheritdoc />
    public override IntentShape Shape { get; } = IntentShape.Of(
        Field.Nested("entries", IntentShape.Of(
            Field.Id("entryGuid", IdRole.Target, required: true),
            Field.Text("writingSystem", required: true),
            Field.Text("expectedForm", required: true),
            Field.Text("newForm")), many: true),
        Field.Text("where"),
        Field.Text("writingSystem"),
        Field.Text("pattern"),
        Field.Text("replacement"),
        Field.Flag("setEmptyCitationForm"),
        Field.Flag("foldStressMarks"));

    /// <inheritdoc />
    public override ComposerExposure Exposure { get; } =
        new(CommandSurface.Released, AgentClass.Draft, ToolName: "motif_rewrite_lexeme_form");

    /// <inheritdoc />
    public override bool ScopeDependenciesToOperation => true;

    /// <inheritdoc />
    public override IReadOnlyCollection<Guid>? ExtraDependencyReferences(LcmCache cache, OperationEnvelope operation) =>
        operation.Kind == MoFormFormOperationKinds.SetForm &&
        operation.Target is { } target &&
        cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(target.ToGuid(), out var found) &&
        found is IMoForm { Owner: ILexEntry entry }
            ? [entry.Guid]
            : null;

    /// <inheritdoc />
    public override RewriteLexemeFormIntent Parse(JsonElement authored) => RewriteLexemeFormIntentParser.Parse(authored);

    /// <inheritdoc />
    public override IReadOnlyList<OperationEnvelope> Lower(ComposeContext context, RewriteLexemeFormIntent intent) =>
        RewriteLexemeFormComposer.Build(context.Cache, intent.Pattern is { } pattern ? Resolve(context.Cache, intent, pattern) : intent);

    // The same engine as query entries --where selects the entries.
    private static RewriteLexemeFormIntent Resolve(LcmCache cache, RewriteLexemeFormIntent intent, LexemeFormPattern pattern)
    {
        var evaluated = SubjectRunner.Evaluate(cache, ReadSubjects.Entries, new SubjectQuery("entries", Where: pattern.Where), null, null);
        if (!evaluated.Succeeded)
            throw new RewriteLexemeFormRefusalException(RefusalCodes.RewriteLexemeFormWhereInvalid,
                $"'RewriteLexemeForm': the where is not a query entries expression this project can read: {evaluated.Refusal!.Message}",
                "motif query entries --project <fwdata> --where '<expression>'");
        var ids = evaluated.Value!.Result.Rows.Select(row => CanonicalId.Parse(row.Id)).ToList();
        return intent with { Rewrites = LexemeFormPatternExpander.Expand(cache, pattern, ids) };
    }
}
