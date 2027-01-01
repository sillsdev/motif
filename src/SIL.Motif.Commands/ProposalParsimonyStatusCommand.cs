using System.Text.Json;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Reads what Parsimony said in a Proposal's latest Trial. It reads stored jobs only:
/// it queues nothing, starts no parse, and has no effect on the Trial, Readiness or Apply.
/// </summary>
public static class ProposalParsimonyStatusCommand
{
    /// <summary>The reason code a status carries when the parser is not set up.</summary>
    public const string ParserMissingCode = "status-parser-missing";

    private static readonly string[] GroupOrder = ["grammar", "text"];

    /// <summary>Reads the status of one Proposal.</summary>
    /// <param name="request">The Proposal to read.</param>
    /// <param name="parserPath">The PanGloss executable this caller would run jobs with, or null when none is set up.</param>
    public static CommandOutcome<ProposalParsimonyStatus> Read(ReadProposalParsimonyStatusRequest request,
        string? parserPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!CanonicalId.TryParse(request.ProposalId, out var proposalId))
            return CommandOutcome<ProposalParsimonyStatus>.Refused(new Refusal(RefusalCodes.ProposalNotFound,
                FailureReason.Refused, $"'{request.ProposalId}' is not a Proposal id."));
        var parserKey = ParserIdentity.ReadFreshKey(parserPath ?? JobRunnerLaunchOptions.ResolveParserPath());
        var absent = new ProposalParsimonyStatus(ProposalParsimonyStatus.CurrentSchemaVersion,
            proposalId.Value, null, null,
            parserKey is null ? ProposalParsimonyState.NotSetUp : ProposalParsimonyState.NotYetRun,
            parserKey is null
                ? new ProposalParsimonyReason(ParserMissingCode, "PanGloss is not set up, so Parsimony cannot run.")
                : new ProposalParsimonyReason("status-no-trial",
                    "Parsimony runs during the Proposal's Trial, and no Trial has finished."),
            null, null, null, [UnrunGrammar(), TextGroup(false)]);
        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ProposalParsimonyStatus>.Success(absent),
            (database, project) =>
            CommandOutcome<ProposalParsimonyStatus>.Success(Build(database, project, proposalId.Value,
                parserKey)));
    }

    private static ProposalParsimonyStatus Build(MotifDatabase database, ProjectLocator project,
        string proposalId, string? parserKey)
    {
        var projectKey = ProjectWorkspaceKey.Compute(project);
        var hasSelection = new NamedSelectionRepository(database).GetParsimony() is not null;
        var trial = Trials.SelectJob(database, projectKey, proposalId) is { } listed
            ? new JobRepository(database).GetWithoutDryRun(listed.JobId) : null;
        var intentDigest = trial is null ? null : TryIntentDigest(trial);

        ProposalParsimonyStatus Make(ProposalParsimonyState state, ProposalParsimonyReason? reason,
            ProposalParsimonyStale? stale = null, ProposalParsimonyGroup? grammar = null) =>
            new(ProposalParsimonyStatus.CurrentSchemaVersion, proposalId, intentDigest, trial?.JobId, state, reason,
                null, stale, null, [grammar ?? UnrunGrammar(), TextGroup(hasSelection)]);

        if (parserKey is null)
            return Make(ProposalParsimonyState.NotSetUp, new ProposalParsimonyReason(ParserMissingCode,
                "PanGloss is not set up, so Parsimony cannot run."));
        if (trial is null)
            return Make(ProposalParsimonyState.NotYetRun, new ProposalParsimonyReason("status-no-trial",
                "Parsimony runs during the Proposal's Trial, and no Trial has finished."));
        if (TrialSampleKind.IsWorkingSet(TrialJobInput.Parse(trial.InputJson).Sample))
            return Make(ProposalParsimonyState.NotYetRun, new ProposalParsimonyReason("status-working-set-trial",
                "The latest Trial measured only a chosen word list, so Parsimony did not run. " +
                "Run a Trial (`motif trial <id>`)."));
        if (trial.Status != JobStatus.Completed)
            return Make(ProposalParsimonyState.NotYetRun, new ProposalParsimonyReason("status-no-completed-trial",
                "Parsimony runs during the Trial, and the newest Trial has not completed."));

        var (compared, baseline) = ReadTrial(trial);
        if (compared is null)
            return Make(ProposalParsimonyState.NotYetRun, new ProposalParsimonyReason("status-not-compared",
                "The latest Trial did not run Parsimony. Run a Trial (`motif trial <id>`)."));
        if (compared.NotAvailableReason is { } unavailable)
            return Make(ProposalParsimonyState.NotYetRun, new ProposalParsimonyReason("status-not-available",
                "Parsimony is not available for the latest Trial: " + unavailable));

        var grammar = ReadGrammar(compared);
        var refused = ListedStemGuesses.RefusedFor(project.FullFwDataPath);
        var effectiveParserKey = ListedStemGuesses.ParserKey(parserKey, refused);
        var measuredParser = MeasuredParserKey(database, projectKey, proposalId, trial, effectiveParserKey, refused)
            ?? JobParserPin.KeyOf(trial.InputJson) ?? "";
        var current = new BaselineRepository(database).GetCurrentPublished(projectKey)?.Token ?? baseline;
        var reasons = new List<ProposalParsimonyStaleReason>();
        if (current != baseline) reasons.Add(ProposalParsimonyStaleReason.BaselineChanged);
        if (measuredParser != effectiveParserKey) reasons.Add(ProposalParsimonyStaleReason.ParserChanged);
        if (reasons.Count > 0)
        {
            var onlySetting = reasons.Count == 1 && reasons[0] == ProposalParsimonyStaleReason.ParserChanged &&
                ListedStemGuesses.OnlySettingDiffers(measuredParser, effectiveParserKey);
            return Make(ProposalParsimonyState.Stale, new ProposalParsimonyReason("status-stale",
                    onlySetting ? "Since the Trial, " + ListedStemGuesses.ChangedReason + "."
                        : "These results were measured against inputs that have since changed."),
                new ProposalParsimonyStale(reasons, baseline?.BundleDigest + "|" + measuredParser,
                    current?.BundleDigest + "|" + effectiveParserKey), grammar);
        }
        return Make(ProposalParsimonyState.Ready, new ProposalParsimonyReason("status-freshness-partial",
            "Checked against the Baseline and PanGloss. An edit to the Proposal or to a human judgment since the " +
            "Trial is not checked; run the Trial again after either."), grammar: grammar);
    }

    private static string? MeasuredParserKey(MotifDatabase database, string projectKey, string proposalId,
        JobRecord trial, string effectiveParserKey, bool refused)
    {
        try
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT ReportId FROM ReviewReports
                WHERE ProjectKey=$project AND ProposalId=$proposal AND TrialJobId=$job
                ORDER BY {ReviewReportRepository.JudgedAtSql()} DESC, ReportId DESC LIMIT 1;
                """;
            command.Parameters.AddWithValue("$project", projectKey);
            command.Parameters.AddWithValue("$proposal", proposalId);
            command.Parameters.AddWithValue("$job", trial.JobId);
            var reportId = command.ExecuteScalar() as string;
            var pins = reportId is not null
                ? new ReviewReportRepository(database).ReadPins(new SIL.Motif.Contract.Review.ReviewReportId(reportId))
                : Review.TrialJobPins.ReadPins(trial, TrialJobInput.Parse(trial.InputJson), new AssessmentRepository(database));
            var after = pins?.Checkpoints.FirstOrDefault(pin => pin.Side == SIL.Motif.Contract.Review.Side.After &&
                !string.IsNullOrWhiteSpace(pin.ParserDigest))?.ParserDigest;
            var before = pins?.Checkpoints.FirstOrDefault(pin => pin.Side == SIL.Motif.Contract.Review.Side.Before &&
                !string.IsNullOrWhiteSpace(pin.ParserDigest))?.ParserDigest;
            if (after is not null && before == effectiveParserKey && refused &&
                ListedStemGuesses.OnlySettingDiffers(after, effectiveParserKey) &&
                ListedStemGuesses.CandidateTurnedGuessRootsOff(trial.ResultJson))
                return before;
            return after ?? before;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static (TrialParsimony? Compared, BaselineToken? Baseline) ReadTrial(JobRecord trial)
    {
        if (trial.ResultJson is null) return default;
        var options = MotifJson.CreateOptions();
        try
        {
            using var document = JsonDocument.Parse(trial.ResultJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            return (root.TryGetProperty("parsimony", out var block) ? block.Deserialize<TrialParsimony>(options) : null,
                root.TryGetProperty("baselineToken", out var token) ? token.Deserialize<BaselineToken>(options) : null);
        }
        catch (JsonException) { return default; }
    }

    private static string? TryIntentDigest(JobRecord trial)
    {
        try { return TrialJobInput.Parse(trial.InputJson).Proposal?.IntentDigest; }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static ProposalParsimonyGroup UnrunGrammar() => new(ParsimonyMeasureGroup.Grammar,
        ProposalParsimonyGroupState.NotYetRun, null, null, [], []);

    private static ProposalParsimonyGroup TextGroup(bool hasSelection) => hasSelection
        ? new ProposalParsimonyGroup(ParsimonyMeasureGroup.Text, ProposalParsimonyGroupState.NotYetRun,
            "The Text group is not measured automatically yet; run parsimony --group text.", null, [], [])
        : new ProposalParsimonyGroup(ParsimonyMeasureGroup.Text, ProposalParsimonyGroupState.NotSetUp,
            ParsimonyCommands.TextGroupSkippedNote, null, [], []);

    // The Trial stores no Reports, so a change names none.
    private static ProposalParsimonyGroup ReadGrammar(TrialParsimony compared)
    {
        var runs = compared.Checks.Select(check => new ParsimonyMeasureRun(check.MeasureId, check.Status, null,
            check.After, check.Unit, null, null, null)).ToArray();
        var changes = compared.Checks.Where(check => check.Limitation is null).Select(check =>
            new ProposalParsimonyMeasureChange(check.MeasureId, check.Added.Count, check.Removed.Count,
                check.Unchanged.Count, check.EvidenceChanged.Count, null, null)).ToArray();
        var state = runs.Any(run => run.Status == ParsimonyMeasureStatus.Computed) ? ProposalParsimonyGroupState.Ready
            : runs.Any(run => run.Status == ParsimonyMeasureStatus.Failed) ? ProposalParsimonyGroupState.Failed
            : ProposalParsimonyGroupState.Abstained;
        return new ProposalParsimonyGroup(ParsimonyMeasureGroup.Grammar, state, null, null, runs, changes);
    }
}
