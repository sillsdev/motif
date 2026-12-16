using System.Text;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Host.Store;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The one report on a Proposal: its grammar change, its latest Trial's words gained, lost and changed, parser work and open
/// warnings. It reads what is stored; it starts no parser and no Trial.
/// </summary>
public static class ProposalReport
{
    /// <summary>The report's document schema.</summary>
    public const string Schema = "motif.proposal.report.v1";

    private static readonly string[] ChangedKinds =
    [
        BaselineSet.Doubled, BaselineSet.MoreReadings, BaselineSet.FewerReadings, BaselineSet.MsaRetarget,
        BaselineSet.FeaturesChanged, BaselineSet.ReadingsChanged,
    ];

    /// <summary>The document as the CLI and MCP write it, within the byte budget.</summary>
    public static string ToJson(JsonObject report) => ProposalReportDocument.ToJson(report);

    /// <summary>Reads the report for one saved Proposal or Draft.</summary>
    public static CommandOutcome<ProposalReportResponse> Read(ProposalReportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var format = request.Format ?? "md";
        var words = request.Words ?? ProposalReportRequest.DefaultWords;
        if (format is not ("md" or "json"))
            return Invalid($"--format is md or json, not '{request.Format}'.");
        if (words is < 1 or > ProposalReportRequest.MaximumWords)
            return Invalid($"--words is 1 to {ProposalReportRequest.MaximumWords}, not {words}.");
        if (string.IsNullOrWhiteSpace(request.ProposalId))
            return Invalid("A Proposal id is required.");
        return ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<ProposalReportResponse>.Refused(ProposalCommands.ProposalLoadRefusal(
                new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found."))),
            (database, project) => Build(request, database, project, format, words));
    }

    /// <summary>Reads the report inside a store session the caller already holds.</summary>
    internal static CommandOutcome<ProposalReportResponse> Read(MotifDatabase database, ProjectLocator project, ProposalReportRequest request) =>
        Build(request, database, project, request.Format ?? "md", request.Words ?? ProposalReportRequest.DefaultWords);

    private static CommandOutcome<ProposalReportResponse> Invalid(string message) =>
        CommandOutcome<ProposalReportResponse>.Refused(new Refusal(RefusalCodes.ProposalReportInvalid, FailureReason.InvalidArgument, message));

    private static CommandOutcome<ProposalReportResponse> Build(ProposalReportRequest request, MotifDatabase database,
        ProjectLocator project, string format, int cap)
    {
        var repository = new SIL.Motif.Worker.Store.ProposalRepository(database);
        SIL.Motif.Worker.Store.ProposalRecord record;
        try
        {
            record = repository.Get(CanonicalId.Parse(ProposalCommands.NormalizeId(request.ProposalId)))
                ?? throw new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found.");
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException)
        {
            return CommandOutcome<ProposalReportResponse>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }
        var id = record.ProposalId.Value;
        var (operations, prerequisites) = GrammarChange(repository, record);
        var read = Trials.GateTrialReadFor(database, project, id, includeWordResults: true);
        var trial = read?.Record is { } stored ? TrialPart(database, project, record, stored) : null;
        var data = new ReportData(id, record.Label, record.Status, operations, prerequisites, trial?.Trial, trial?.Notice,
            request.Parsimony ? Parsimony(database) : null,
            trial is { Trial.Current: true } ? $"motif proposal show {id} --project <fwdata>" : $"motif proposal trial {id} --project <fwdata>");
        var (report, text) = ProposalReportDocument.Render(data, format, cap);
        return CommandOutcome<ProposalReportResponse>.Success(new ProposalReportResponse(report, text));
    }

    private static (IReadOnlyList<(string Kind, string? Target, string Summary)>, IReadOnlyList<string>) GrammarChange(
        SIL.Motif.Worker.Store.ProposalRepository repository, SIL.Motif.Worker.Store.ProposalRecord record)
    {
        var rows = new List<(string Kind, string? Target, string Summary)>();
        if (record.DraftName is not null)
        {
            var draft = ProposalCommands.DeserializeDraft(record.ProposalJson!);
            foreach (var operation in draft.Operations)
                rows.Add((operation.Kind, operation.Target, ChangeVocabulary.Of(operation).Title));
            return (rows, [.. draft.Requires]);
        }
        var envelope = repository.GetFinalized(record.ProposalId).Envelope;
        foreach (var operation in envelope.Operations)
            rows.Add((operation.Kind, operation.Target?.Value, ChangeVocabulary.Of(operation).Title));
        return (rows, [.. envelope.Requires.Select(required => required.Value)]);
    }

    private sealed record TrialPartResult(ReportTrial Trial, string? Notice);

    private static TrialPartResult TrialPart(MotifDatabase database, ProjectLocator project,
        SIL.Motif.Worker.Store.ProposalRecord proposal, TrialRecord trial)
    {
        var id = proposal.ProposalId.Value;
        var completed = trial.Status == SIL.Motif.Contract.Jobs.JobStatus.Completed;
        var current = completed && trial.Freshness == TrialFreshness.Current;
        var unavailable = new Dictionary<string, string>(StringComparer.Ordinal);
        var read = new TrialReviewCommands(database).Read(new ReviewReadRequest(
            ProjectWorkspaceKey.Compute(project), id, trial.JobId, Detail: DetailLevel.Summary));
        var available = read.Value as AvailableTrialResult;
        var recorded = available?.Gate ?? available?.Report.Gate;

        string state;
        string? reason = null;
        if (!completed)
        {
            state = "unmeasured";
            reason = $"The Trial is {trial.Status.ToString().ToLowerInvariant()}, not completed.";
        }
        else if (recorded is null)
        {
            state = "unmeasured";
            reason = "The Trial's gate was not recorded.";
        }
        else
        {
            state = recorded.State.ToString().ToLowerInvariant();
            reason = recorded.Reason;
        }
        var stopped = recorded is null ? 0 : recorded.StoppedWordsTotal ?? recorded.StoppedWords.Count;
        var gate = current || !completed
            ? new ReportGate(state, null, reason, recorded?.LostWords ?? 0, stopped)
            : new ReportGate("not-current", state, reason, recorded?.LostWords ?? 0, stopped);

        ReportWords? words = null;
        ReportParserWork? work = null;
        ReportWarnings? warnings = null;
        if (!completed)
        {
            var why = $"The Trial is {trial.Status.ToString().ToLowerInvariant()}, not completed.";
            unavailable["words"] = why;
            unavailable["parserWork"] = why;
            unavailable["warnings"] = why;
        }
        else
        {
            words = WordChanges(database, project, trial, out var wordsWhy);
            if (words is null) unavailable["words"] = wordsWhy!;
            work = ParserWork(trial, out var workWhy);
            if (work is null) unavailable["parserWork"] = workWhy!;
            warnings = Warnings(database, trial, out var warningsWhy);
            if (warnings is null) unavailable["warnings"] = warningsWhy!;
        }

        var notices = new List<string>();
        if (!completed)
            notices.Add($"The latest Trial is {trial.Status.ToString().ToLowerInvariant()}, not completed, so it says nothing about this Proposal yet.");
        else if (!current)
        {
            var reasons = trial.FreshnessReasons is { Count: > 0 } listed ? listed : [Kebab(trial.Freshness)];
            notices.Add($"The latest Trial is not current ({string.Join(", ", reasons)}): its words and gate describe an earlier state, not this Proposal as it stands.");
            if (proposal.Status == "applied") notices.Add("The Proposal is applied, so this Trial was measured before it.");
        }
        if (completed && stopped > 0)
            notices.Add($"{stopped} word(s) stopped at a parser limit, so they were not compared.");
        var notice = notices.Count == 0 ? null : string.Join(" ", notices) + (current && completed ? "" : $" Run `motif proposal trial {id}`.");

        var scope = trial.AllWords ? "all" : TrialSampleKind.IsWorkingSet(trial.Sample) ? "working-set" : "affected";
        var finished = new ReportTrial(trial.JobId, scope, trial.CompletedUtc?.ToString("o"), current, gate, words, work, warnings, unavailable);
        return new TrialPartResult(finished, notice);
    }

    private static string Kebab(TrialFreshness freshness) =>
        System.Text.RegularExpressions.Regex.Replace(freshness.ToString(), "(?<!^)([A-Z])", "-$1").ToLowerInvariant();

    // Each word is judged by the classifier `query words --vs` uses, over the Trial's retained readings.
    private static ReportWords? WordChanges(MotifDatabase database, ProjectLocator project, TrialRecord trial, out string? why)
    {
        why = null;
        if (TrialReadingDelta.FormsOfJob(database, trial.JobId) is not { } forms)
        {
            why = $"Trial {trial.JobId} kept no evidence: it was cleared, or never ran. Run the Trial again to bring its details back.";
            return null;
        }
        var key = new SIL.Motif.Worker.Jobs.JobRepository(database).Get(trial.JobId)?.ProjectKey ?? ProjectWorkspaceKey.Compute(project);
        using var tokens = BaselineCauseSource.Open(database, key, names: false);
        var kinds = new Dictionary<string, List<ReportWord>>(StringComparer.Ordinal);
        foreach (var form in forms)
        {
            var kind = BaselineSet.Compare(Readings(form.BeforeReadings), Readings(form.AfterReadings)).ChangeKind;
            if (!kinds.TryGetValue(kind, out var list)) kinds[kind] = list = [];
            list.Add(new ReportWord(form.Word, tokens.Tokens(form.Word), kind, form.BeforeCount, form.AfterCount));
        }

        IReadOnlyList<ReportWord> Section(params string[] names) => [.. names.SelectMany(name => kinds.GetValueOrDefault(name) ?? [])
            .OrderByDescending(word => word.Tokens).ThenBy(word => word.Form, StringComparer.Ordinal)];

        var byKind = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kind in ChangedKinds) if (kinds.TryGetValue(kind, out var list)) byKind[kind] = list.Count;
        return new ReportWords(Section(BaselineSet.Gained), Section(BaselineSet.Lost), Section(ChangedKinds), byKind,
            kinds.GetValueOrDefault(BaselineSet.Same)?.Count ?? 0,
            (kinds.GetValueOrDefault(BaselineSet.Unknown)?.Count ?? 0) + (kinds.GetValueOrDefault(BaselineSet.Unpaired)?.Count ?? 0));
    }

    // The single work-per-word number, from the words the Trial and its Baseline both measured.
    private static ReportParserWork? ParserWork(TrialRecord trial, out string? why)
    {
        why = null;
        var both = trial.WordResults.Where(row => row.ParserWork is not null && row.BaselineWorkUnits is not null).ToArray();
        if (both.Length == 0)
        {
            why = "The Trial and its Baseline do not both hold parser work for the same words.";
            return null;
        }
        IReadOnlyList<ReportWork> Top(Func<AssessmentWordResult, long> work) => [.. both.Select(row => new ReportWork(row.Word, work(row)))
            .OrderByDescending(word => word.Work).ThenBy(word => word.Form, StringComparer.Ordinal)];
        var before = Top(row => row.BaselineWorkUnits!.Value);
        var after = Top(row => row.ParserWork!.Value);
        return new ReportParserWork(before.Sum(word => word.Work), after.Sum(word => word.Work), before, after);
    }

    // Warnings the Trial's grammar check holds that the Baseline's does not, and the reverse.
    private static ReportWarnings? Warnings(MotifDatabase database, TrialRecord trial, out string? why)
    {
        why = null;
        var checks = new SIL.Motif.Commands.Store.GrammarCheckRepository(database);
        var token = System.Text.Json.JsonSerializer.Serialize(trial.Baseline, SIL.Motif.Contract.MotifJson.CreateOptions());
        var before = checks.GetLatest(token);
        var after = checks.GetLatest(token, trial.ProposalId, trial.IntentDigest);
        if (before is null || after is null)
        {
            why = before is null ? "The Baseline has no stored grammar check." : "The Trial stored no grammar check.";
            return null;
        }
        var was = before.Findings.Select(finding => finding.Text).ToHashSet(StringComparer.Ordinal);
        var now = after.Findings.Select(finding => finding.Text).ToHashSet(StringComparer.Ordinal);
        return new ReportWarnings(now.Count, [.. now.Except(was).Order(StringComparer.Ordinal)], [.. was.Except(now).Order(StringComparer.Ordinal)]);
    }

    internal static WordReadings Readings(IReadOnlyList<SIL.Motif.Contract.HandAnalysis.ReadingSignature> signatures) =>
        new(ReadingStates.Parsed, [.. signatures.Select(signature => new WordReading(
            [.. signature.Morphemes.Select(morpheme => new ReadingMorph(morpheme.AllomorphId ?? "", morpheme.MsaId ?? "", "", 0, 0,
                morpheme.InflectionTypeId, morpheme.EntryId))],
            signature.Id, signature.Id))]);

    private static JsonObject Parsimony(MotifDatabase database)
    {
        var latest = new SIL.Motif.Worker.Store.ReportRepository(database).GetLatest("parsimony");
        var shown = latest is null ? null : ParsimonyCommands.ReadReport(latest);
        return shown is { Succeeded: true }
            ? new JsonObject { ["state"] = "measured", ["reportId"] = shown.Value!.ReportId, ["findings"] = shown.Value.Findings.Count }
            : new JsonObject { ["state"] = "not-measured" };
    }
}
