using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Converters;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Fills one vernacular writing system's forms from another's through a script converter, once, and stores the result,
/// as FieldWorks' Bulk Edit, Transduce does (ADR 0037). Lexeme forms, allomorphs, phoneme codes and wordforms are covered; the
/// parser never converts. A dry run reports counts; <c>--write</c> stages the writes in a Draft, which a person Applies.
/// </summary>
public static class FormsTransduceCommand
{
    /// <summary>Counts the conversion, or stages it in the named Draft when the request writes.</summary>
    public static CommandOutcome<FormsTransduceResponse> Run(FormsTransduceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ProjectPath) || string.IsNullOrWhiteSpace(request.From) ||
            string.IsNullOrWhiteSpace(request.To) || string.IsNullOrWhiteSpace(request.Converter) ||
            string.Equals(request.From, request.To, StringComparison.Ordinal))
            return Refused(RefusalCodes.FormsTransduceRequestInvalid, FailureReason.InvalidArgument,
                "Name the project, two different writing systems (--from, --to) and an ICU converter id (--converter).");
        if (request.Write && string.IsNullOrWhiteSpace(request.Draft))
            return Refused(RefusalCodes.FormsTransduceRequestInvalid, FailureReason.InvalidArgument,
                "--write needs --draft <name>, the Draft that receives the writes.");
        var path = Path.GetFullPath(request.ProjectPath);
        if (!File.Exists(path))
            return Refused("project.not-found", FailureReason.NotFound, $"Project file not found: '{Path.GetFileName(path)}'.");

        ScriptConverter converter;
        try
        {
            converter = ScriptConverter.Open(request.Converter);
        }
        catch (UnknownConverterException failure)
        {
            return Refused(RefusalCodes.FormsTransduceUnknownConverter, FailureReason.InvalidArgument, failure.Message);
        }
        using (converter)
        {
            var intent = new TransduceFormsIntent(VernacularWritingSystemPayload.Canonical(request.From.Trim()), VernacularWritingSystemPayload.Canonical(request.To.Trim()), converter.Id, request.Overwrite);
            TransduceFormsPlan plan;
            try
            {
                var project = new ProjectLocator(path, Path.GetFileNameWithoutExtension(path));
                plan = ProjectReadCache.ReadSaved(project, (_, cache) => TransduceFormsComposer.Plan(cache, intent, converter.Convert));
            }
            catch (TransduceWritingSystemException failure)
            {
                return Refused(RefusalCodes.FormsTransduceWritingSystemMissing, FailureReason.NotFound, failure.Message);
            }

            if (request.Write)
            {
                var intentJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    from = intent.From,
                    to = intent.To,
                    converter = intent.Converter,
                    overwrite = intent.Overwrite,
                });
                var staged = ProposalCommands.ComposeIntent(new ComposeIntentRequest(
                    path, MotifProductVersion.CurrentText, request.Draft!, "compose-transduce-forms", intentJson));
                if (!staged.Succeeded) return CommandOutcome<FormsTransduceResponse>.Refused(staged.Refusal!);
                // The counts above are from one load and the Draft from another; they must agree or the report would lie.
                var stagedCount = staged.Value!.OperationTotal ?? staged.Value.Operations.Count;
                var planned = plan.Counts.Values.Sum(count => count.Filled);
                if (stagedCount != planned)
                    return Refused(RefusalCodes.FormsTransduceRequestInvalid, FailureReason.Refused,
                        $"The project changed while staging: {planned} writes were counted and {stagedCount} were staged into Draft " +
                        $"'{request.Draft}'. Check that Draft, then run again.");
                SetSharedRationale(path, request.Draft!, intent);
            }
            return CommandOutcome<FormsTransduceResponse>.Success(Describe(request, intent, plan));
        }
    }

    /// <summary>
    /// Gives the Draft one Rationale for all its writes, in place of a line on every operation, unless its author
    /// already wrote one.
    /// </summary>
    private static void SetSharedRationale(string path, string draft, TransduceFormsIntent intent)
    {
        var shown = ProposalCommands.Show(new ShowProposalRequest(path, MotifProductVersion.CurrentText, draft));
        if (!shown.Succeeded || !string.IsNullOrWhiteSpace(shown.Value!.Rationale?.Markdown)) return;
        _ = ProposalTexts.SetRationale(new SetRationaleRequest(path, MotifProductVersion.CurrentText, shown.Value.ProposalId,
            $"Fills `{intent.To}` from `{intent.From}` with the ICU converter {intent.Converter}, once, and stores the result, as " +
            "FieldWorks' Bulk Edit, Transduce does (ADR 0037). Existing forms are kept" + (intent.Overwrite ? ", except where `--overwrite` replaces them." : ".")));
    }

    private static FormsTransduceResponse Describe(FormsTransduceRequest request, TransduceFormsIntent intent, TransduceFormsPlan plan)
    {
        var kinds = TransduceFormsComposer.Kinds
            .Select(kind => new FormsTransduceKindCounts(kind, plan.Counts[kind].Filled, plan.Counts[kind].Skipped, plan.Counts[kind].Failed))
            .ToList();
        return new FormsTransduceResponse(intent.From, intent.To, intent.Converter, request.Write, request.Write ? request.Draft : null,
            kinds.Sum(kind => kind.Filled), kinds.Sum(kind => kind.Skipped), kinds.Sum(kind => kind.Failed), kinds,
            plan.Examples.Select(example => new FormsTransduceExample(example.Kind, example.Source, example.Result, example.Outcome)).ToList());
    }

    private static CommandOutcome<FormsTransduceResponse> Refused(string code, FailureReason reason, string message) =>
        CommandOutcome<FormsTransduceResponse>.Refused(new Refusal(code, reason, message, new Dictionary<string, string>()));
}
