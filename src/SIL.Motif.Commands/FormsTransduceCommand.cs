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
/// parser never converts. The converter is an ICU id or a file of custom ICU rules (EncConverters' ICU Transliterator with rules).
/// A dry run reports counts; <c>--write</c> stages the writes in a Draft, which a person Applies.
/// </summary>
public static class FormsTransduceCommand
{
    /// <summary>The largest rules file accepted; the Draft's intent stores the text.</summary>
    public const int MaxRulesBytes = 256 * 1024;

    /// <summary>Counts the conversion, or stages it in the named Draft when the request writes.</summary>
    public static CommandOutcome<FormsTransduceResponse> Run(FormsTransduceRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(request.ProjectPath) || string.IsNullOrWhiteSpace(request.From) ||
            string.IsNullOrWhiteSpace(request.To) ||
            string.IsNullOrWhiteSpace(request.Converter) == string.IsNullOrWhiteSpace(request.ConverterRules) ||
            string.Equals(request.From, request.To, StringComparison.Ordinal))
            return Refused(RefusalCodes.FormsTransduceRequestInvalid, FailureReason.InvalidArgument,
                "Name the project, two different writing systems (--from, --to) and exactly one of an ICU converter id (--converter) or a file of ICU rules (--converter-rules).");
        IReadOnlyList<string>? kinds;
        try { kinds = TransduceFormsIntent.ParseKinds(request.Kinds); }
        catch (SIL.Motif.Contract.Parsing.ContractParseException failure)
        {
            return Refused(RefusalCodes.FormsTransduceRequestInvalid, FailureReason.InvalidArgument, failure.Message);
        }
        string? rules = null;
        if (!string.IsNullOrWhiteSpace(request.ConverterRules))
        {
            if (ReadFileGuard.Check(request.ConverterRules, request.ProjectPath, actor, argument: "converter_rules") is { } confined)
                return CommandOutcome<FormsTransduceResponse>.Refused(confined);
            try
            {
                var rulesPath = MachineScope.FullPath(request.ConverterRules);
                var size = new FileInfo(rulesPath).Length;
                if (size > MaxRulesBytes)
                    return Refused(RefusalCodes.FormsTransduceRulesInvalid, FailureReason.InvalidArgument,
                        $"The converter rules file '{request.ConverterRules}' is {size} bytes; the limit is {MaxRulesBytes} bytes, because the Draft stores the rules text.");
                rules = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(File.ReadAllBytes(rulesPath));
            }
            catch (System.Text.DecoderFallbackException failure)
            {
                return Refused(RefusalCodes.FormsTransduceRulesInvalid, FailureReason.InvalidArgument,
                    $"The converter rules file '{request.ConverterRules}' is not valid UTF-8 (invalid byte at offset {failure.Index}).");
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                return Refused(RefusalCodes.FormsTransduceRulesInvalid, FailureReason.InvalidArgument,
                    $"The converter rules file '{request.ConverterRules}' could not be read: {failure.Message}");
            }
        }
        if (request.Write && string.IsNullOrWhiteSpace(request.Draft))
            return Refused(RefusalCodes.FormsTransduceRequestInvalid, FailureReason.InvalidArgument,
                "--write needs --draft <name>, the Draft that receives the writes.");
        // Refused before the plan below loads the project.
        if (request.Write && ProposalCommands.PersonOnlyComposerRefusal("compose-transduce-forms", actor.IsAgent) is { } personOnly)
            return CommandOutcome<FormsTransduceResponse>.Refused(personOnly);
        var path = MachineScope.FullPath(request.ProjectPath);
        if (!File.Exists(path))
            return Refused("project.not-found", FailureReason.NotFound, $"Project file not found: '{Path.GetFileName(path)}'.");

        ScriptConverter converter;
        try
        {
            converter = rules is null ? ScriptConverter.Open(request.Converter!) : ScriptConverter.OpenRules(rules);
        }
        catch (ConverterRulesException failure)
        {
            return Refused(RefusalCodes.FormsTransduceRulesInvalid, FailureReason.InvalidArgument, failure.Message);
        }
        catch (UnknownConverterException failure)
        {
            return Refused(RefusalCodes.FormsTransduceUnknownConverter, FailureReason.InvalidArgument, failure.Message);
        }
        using (converter)
        {
            var intent = new TransduceFormsIntent(VernacularWritingSystemPayload.Canonical(request.From.Trim()), VernacularWritingSystemPayload.Canonical(request.To.Trim()), converter.Id, request.Overwrite, rules, kinds);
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
                // A rules Draft stores the rules text and its hash; an id Draft stores the id.
                var intentFields = new Dictionary<string, object?>
                {
                    ["from"] = intent.From,
                    ["to"] = intent.To,
                    ["overwrite"] = intent.Overwrite,
                };
                if (rules is null) intentFields["converter"] = intent.Converter;
                else
                {
                    intentFields["rules"] = rules;
                    intentFields["rulesSha256"] = TransduceFormsIntent.RulesSha256(rules);
                }
                if (kinds is not null)
                    intentFields["kinds"] = string.Join(',', TransduceFormsIntent.KindNames.Where(pair => kinds.Contains(pair.Value)).Select(pair => pair.Key));
                var intentJson = System.Text.Json.JsonSerializer.Serialize(intentFields);
                var staged = ProposalCommands.ComposeIntent(new ComposeIntentRequest(
                    path, MotifProductVersion.CurrentText, request.Draft!, "compose-transduce-forms", intentJson), actor);
                if (!staged.Succeeded) return CommandOutcome<FormsTransduceResponse>.Refused(staged.Refusal!);
                // The counts above are from one load and the Draft from another; they must agree or the report would lie.
                var stagedCount = staged.Value!.OperationTotal ?? staged.Value.Operations.Count;
                var planned = plan.Counts.Values.Sum(count => count.Filled);
                if (stagedCount != planned)
                    return Refused(RefusalCodes.FormsTransduceRequestInvalid, FailureReason.InvalidArgument,
                        $"The project changed while staging: {planned} writes were counted and {stagedCount} were staged into Draft " +
                        $"'{request.Draft}'. Check that Draft, then run again.");
            }
            return CommandOutcome<FormsTransduceResponse>.Success(Describe(request, intent, plan));
        }
    }

    private static FormsTransduceResponse Describe(FormsTransduceRequest request, TransduceFormsIntent intent, TransduceFormsPlan plan)
    {
        var kinds = TransduceFormsComposer.Kinds
            .Select(kind => new FormsTransduceKindCounts(kind, plan.Counts[kind].Filled, plan.Counts[kind].Skipped, plan.Counts[kind].Failed))
            .ToList();
        return new FormsTransduceResponse(intent.From, intent.To, intent.Converter, request.Write, request.Write ? request.Draft : null,
            kinds.Sum(kind => kind.Filled), kinds.Sum(kind => kind.Skipped), kinds.Sum(kind => kind.Failed), kinds,
            plan.Examples.Select(example => new FormsTransduceExample(example.Kind, example.Source, example.Result, example.Outcome)).ToList(),
            intent.Rules is null ? null : TransduceFormsIntent.RulesSha256(intent.Rules));
    }

    private static CommandOutcome<FormsTransduceResponse> Refused(string code, FailureReason reason, string message) =>
        CommandOutcome<FormsTransduceResponse>.Refused(new Refusal(code, reason, message, new Dictionary<string, string>()));
}
