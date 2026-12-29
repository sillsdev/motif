using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Parsimony.SameShapes;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;

namespace SIL.Motif.Commands;

/// <summary>The <c>parsimony --rule-attempts</c> check: the same-shape groups a plan file's variants make (ADR 0022).</summary>
public static class SameShapeCommands
{
    /// <summary>
    /// Reads the intents of a <c>compose-batch</c> file and groups the variants they add by shape. Cost is O(intents) plus
    /// one object lookup per variant link in the project's current Baseline; no parse runs.
    /// </summary>
    public static CommandOutcome<SameShapeSummary> Check(CheckRuleAttemptsRequest request) =>
        ProjectStoreCommand.ReadExisting(request.FwDataPath,
            Refuse(RefusalCodes.RuleAttemptsNoBaseline, BaselineAdvice.Missing("A published Baseline is required to read the main entries' forms.", request.FwDataPath)),
            (database, project) =>
        {
            try
            {
                using var document = JsonDocument.Parse(request.PlanJson);
                var root = document.RootElement;
                var intents = root.ValueKind == JsonValueKind.Array ? root
                    : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("intents", out var inner) ? inner : default;
                if (intents.ValueKind != JsonValueKind.Array)
                    return Refuse(RefusalCodes.RuleAttemptsPlanInvalid, "The plan file must be a JSON array of intents, or an object with an 'intents' array.");
                var current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project,
                    includeResolvedReadings: false, includeWordContext: false);
                if (!current.Succeeded) return CommandOutcome<SameShapeSummary>.Refused(current.Refusal!);
                if (current.Value!.Baseline is not { } baseline || !File.Exists(baseline.FwDataPath))
                    return Refuse(RefusalCodes.RuleAttemptsNoBaseline, BaselineAdvice.Missing("A published Baseline is required to read the main entries' forms.", request.FwDataPath));
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                var repository = reader.Cache.ServiceLocator.GetInstance<ICmObjectRepository>();
                var shapes = VariantIntentShapes.FromIntents(intents.EnumerateArray().ToArray(),
                    id => VariantFormCapture.FormOf(repository, id));
                return CommandOutcome<SameShapeSummary>.Success(
                    SameShapeSummary.Create(shapes));
            }
            catch (Exception exception) when (exception is JsonException)
            {
                return Refuse(RefusalCodes.RuleAttemptsInvalid, exception.Message);
            }
        });

    private static CommandOutcome<SameShapeSummary> Refuse(string code, string message) =>
        CommandOutcome<SameShapeSummary>.Refused(new Refusal(code, FailureReason.Refused, message,
            new Dictionary<string, string>()));
}
