using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Decisions;

/// <summary><c>word-decision import</c>: the rows of a decisions file, written into a Draft.</summary>
public static partial class WordDecisionCommands
{
    private const int RowsShown = 50;
    private const string ComposerName = "word-decisions";

    private sealed record Applied(CanonicalId Text, WrittenContent Content);

    private sealed record Composed(IReadOnlyList<(WordDecisionLine Line, MotifDecisionAnswer Answer)> Answers,
        IReadOnlyList<string> Notices, IReadOnlyList<OperationEnvelope> Operations);

    /// <summary>Reads the file, says what each row comes to, and with a Draft stages what is new.</summary>
    public static CommandOutcome<ImportWordDecisionsResponse> Import(ImportWordDecisionsRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (ReadFileGuard.Check(request.FilePath, request.FwDataPath, actor, argument: "file_path") is { } guarded)
            return CommandOutcome<ImportWordDecisionsResponse>.Refused(guarded);
        var (lines, problem, tooLarge) = WordDecisionFile.Read(request.FilePath);
        if (lines is null)
            return CommandOutcome<ImportWordDecisionsResponse>.Refused(tooLarge
                ? new Refusal(RefusalCodes.WordDecisionFileTooLarge, FailureReason.InvalidArgument, problem!)
                : new Refusal(RefusalCodes.WordDecisionFileInvalid, FailureReason.InvalidArgument, problem!));

        var written = ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<Dictionary<CanonicalId, Applied>>.Success(new(CanonicalId.ByGuid)),
            (database, _) => CommandOutcome<Dictionary<CanonicalId, Applied>>.Success(WrittenBy(database)));
        if (!written.Succeeded) return CommandOutcome<ImportWordDecisionsResponse>.Refused(written.Refusal!);

        using var main = new ComposingScratch(request.FwDataPath);
        using var spare = new ComposingScratch(request.FwDataPath);
        var sources = main.After([], cache => SourceList.Read(cache)
            .Where(source => source.Status != SourceStatus.Removed && source.Id.Length > 0)
            .Select(source => source.Id).ToArray());
        if (request.Source is { } named && !sources.Contains(named, StringComparer.Ordinal))
            return CommandOutcome<ImportWordDecisionsResponse>.Refused(new Refusal(RefusalCodes.SourceNotFound,
                FailureReason.NotFound, NotListed(named)));

        var refused = new List<(WordDecisionLine Line, string State, string Why)>();
        var batches = new Dictionary<string, List<WordDecisionLine>>(StringComparer.Ordinal);
        var first = new Dictionary<(string, string), WordDecisionLine>();
        var repeats = new List<(WordDecisionLine Line, WordDecisionLine First)>();
        foreach (var line in lines)
        {
            if (line.NotADecision) refused.Add((line, "not-a-decision", "not a decision"));
            else if (line.Decision is not { } decision) refused.Add((line, "refused", line.Problem!));
            else if ((line.Source ?? request.Source) is not { } source)
                refused.Add((line, "refused", "it names no Source; add \"source\" or pass --source"));
            else if (!sources.Contains(source, StringComparer.Ordinal)) refused.Add((line, "refused", NotListed(source)));
            else if (!decision.ByAgent && actor.IsAgent)
                refused.Add((line, "held", "a person's decision; a person imports it"));
            else if (first.TryGetValue((source, decision.Key), out var earlier)) repeats.Add((line, earlier));
            else
            {
                first[(source, decision.Key)] = line;
                if (!batches.TryGetValue(source, out var batch)) batches[source] = batch = [];
                batch.Add(line);
            }
        }

        // A person's decisions are written first, so an agent's cannot stand against one in another Source.
        var ordered = batches.OrderBy(batch => batch.Value.All(line => line.Decision!.ByAgent))
            .ThenBy(batch => batch.Key, StringComparer.Ordinal).ToArray();
        var everyRow = ordered.SelectMany(batch => batch.Value).Select(line => line.Decision!).ToArray();
        Composed Compose(LcmCache cache, LcmCache scratch, KeyValuePair<string, List<WordDecisionLine>> batch) =>
            ComposeSource(cache, scratch, batch.Key, batch.Value, everyRow, written.Value!);

        var composed = new List<Composed>();
        foreach (var batch in ordered)
        {
            var before = composed.SelectMany(item => item.Operations).ToArray();
            composed.Add(main.After(before, cache => spare.After(before, scratch => Compose(cache, scratch, batch))));
        }

        var operations = composed.Sum(item => item.Operations.Count);
        var rows = Rows(composed, refused, repeats);
        var report = (OutReceipt?)null;
        if (request.ReportPath is { } reportPath)
        {
            var text = new StringBuilder();
            foreach (var row in rows) text.AppendLine(JsonSerializer.Serialize(row, ReportOptions));
            var (receipt, refusal) = OutFileGuard.WriteText(reportPath, true, text.ToString(), rows.Count,
                request.FwDataPath, actor);
            if (refusal is not null) return CommandOutcome<ImportWordDecisionsResponse>.Refused(refusal);
            report = receipt;
        }

        if (request.Strict && rows.Count(row => row.State == "refused" || row.State == "held") is > 0 and var bad)
            return CommandOutcome<ImportWordDecisionsResponse>.Refused(new Refusal(RefusalCodes.WordDecisionRowsRefused,
                FailureReason.Refused, $"{bad} rows are refused or held, so --strict staged nothing. Run without " +
                    "--draft to list them."));

        string? staged = null;
        if (request.Draft is { } draft && operations > 0)
        {
            var outcome = Stage(request.FwDataPath, draft, ordered, Compose, actor);
            if (!outcome.Succeeded) return CommandOutcome<ImportWordDecisionsResponse>.Refused(outcome.Refusal!);
            composed = outcome.Value!;
            operations = composed.Sum(item => item.Operations.Count);
            rows = Rows(composed, refused, repeats);
            staged = draft;
        }

        int Count(string state) => rows.Count(row => row.State == state);
        var told = rows.Where(row => row.State != "written" && (row.State != "already-there" || row.Why is not null))
            .ToArray();
        return CommandOutcome<ImportWordDecisionsResponse>.Success(new(
            new(Count("written"), Count("already-there"), Count("held"), Count("gone"), Count("person-decided"),
                Count("newer-stands"), Count("refused"), Count("not-a-decision")),
            [.. told.Take(RowsShown)], Math.Max(0, told.Length - RowsShown),
            [.. composed.SelectMany(item => item.Notices).Distinct(StringComparer.Ordinal)], staged, operations, report));
    }

    private static readonly JsonSerializerOptions ReportOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string NotListed(string source) =>
        $"'{source}' is not a Source in this project's list. A text kept back for testing must not be registered as a " +
        "Source or used for decisions.";

    private static Composed ComposeSource(LcmCache cache, LcmCache scratch, string source,
        IReadOnlyList<WordDecisionLine> lines, IReadOnlyList<MotifDecision> everyRow,
        IReadOnlyDictionary<CanonicalId, Applied> applied)
    {
        var plan = MotifDecisionComposer.Build(cache, scratch, new MotifDecisionIntent(source,
            cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id,
            lines.Select(line => line.Decision!).ToArray(),
            WrittenBefore: applied.Select(item => new MotifWritten(item.Value.Text, item.Key)).ToArray(),
            Elsewhere: everyRow));
        var answers = lines.Select((line, at) => (line, StandsAsWritten(cache, source, line, plan.Answers[at], applied)))
            .ToArray();
        return new(answers, plan.Notices, plan.Operations);
    }

    // A paragraph still as Motif applied it was not changed by a person; the row's sentence, place or reason was.
    private static MotifDecisionAnswer StandsAsWritten(LcmCache cache, string source, WordDecisionLine line,
        MotifDecisionAnswer answer, IReadOnlyDictionary<CanonicalId, Applied> applied)
    {
        if (answer.State != MotifDecisionState.Held || answer.Why == "its tag differs") return answer;
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        foreach (var (paragraph, written) in applied)
        {
            if (!repository.TryGetObject(written.Text.ToGuid(), out var found) || found is not IText text ||
                !CanonicalId.ByGuid.Equals(paragraph,
                    Runner.Composers.MotifTextComposer.ParagraphIdentity(written.Text, line.Decision!.Key)))
                continue;
            return ExistingParagraph.Difference(cache, text.ContentsOA, paragraph, written.Content, cache.DefaultAnalWs)
                is null
                ? answer with
                {
                    State = MotifDecisionState.AlreadyThere,
                    Why = "its sentence, place or reason differs from what was written",
                }
                : answer;
        }
        return answer;
    }

    private static List<WordDecisionRow> Rows(IReadOnlyList<Composed> composed,
        IReadOnlyList<(WordDecisionLine Line, string State, string Why)> refused,
        IReadOnlyList<(WordDecisionLine Line, WordDecisionLine First)> repeats)
    {
        var rows = composed.SelectMany(item => item.Answers).Select(item => new WordDecisionRow(item.Line.Line,
            item.Line.Word, StateName(item.Answer.State), item.Answer.Why, item.Answer.Key)).ToList();
        rows.AddRange(refused.Select(item => new WordDecisionRow(item.Line.Line, item.Line.Word, item.State, item.Why,
            item.Line.Decision?.Key)));
        rows.AddRange(repeats.Select(item => new WordDecisionRow(item.Line.Line, item.Line.Word, "already-there",
            item.Line.Decision! with { Key = "" } == item.First.Decision! with { Key = "" }
                ? null : $"its sentence, place or reason differs from line {item.First.Line}",
            item.Line.Decision!.Key)));
        return [.. rows.OrderBy(row => row.Line)];
    }

    private static string StateName(MotifDecisionState state) => state switch
    {
        MotifDecisionState.Written => "written",
        MotifDecisionState.AlreadyThere => "already-there",
        MotifDecisionState.Held => "held",
        MotifDecisionState.Gone => "gone",
        MotifDecisionState.PersonDecided => "person-decided",
        MotifDecisionState.Outdated => "newer-stands",
        _ => "refused",
    };

    // One step a Source, so each is composed on top of the ones before it.
    private static CommandOutcome<List<Composed>> Stage(string projectPath, string draft,
        IReadOnlyList<KeyValuePair<string, List<WordDecisionLine>>> batches,
        Func<LcmCache, LcmCache, KeyValuePair<string, List<WordDecisionLine>>, Composed> compose, Actor actor) =>
        ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            using var spare = new ComposingScratch(projectPath);
            var composed = new Composed?[batches.Count];
            var steps = batches.Select((batch, at) =>
            {
                var authored = JsonSerializer.SerializeToElement(new { source = batch.Key, rows = batch.Value.Count });
                return new ProposalCommands.ComposeStep(null, ComposerName, (cache, _) =>
                {
                    var before = composed.Take(at).SelectMany(item => item!.Operations).ToArray();
                    composed[at] = spare.After(before, scratch => compose(cache, scratch, batch));
                    return (authored, composed[at]!.Operations);
                }, Authored: authored);
            }).ToList();
            // The empty step makes the batch validate the last operation against the scratch project.
            steps.Add(new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), [])));
            var outcome = ProposalCommands.ComposeStepsIntoDraft(database, project, draft, steps, actor);
            return outcome.Succeeded
                ? CommandOutcome<List<Composed>>.Success([.. composed.Select(item => item!)])
                : CommandOutcome<List<Composed>>.Refused(outcome.Refusal!);
        });

    // The paragraphs applied Proposals added, so one a person has since removed is not added again.
    private static Dictionary<CanonicalId, Applied> WrittenBy(MotifDatabase database)
    {
        var written = new Dictionary<CanonicalId, Applied>(CanonicalId.ByGuid);
        foreach (var record in new ProposalRepository(database).List(new ProposalListFilter(ProposalLifecycle.ToWire(ProposalStatus.Applied), IncludeArchived: true)))
        {
            Proposal proposal;
            try { proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record)); }
            catch (ContractParseException) { continue; }
            foreach (var operation in proposal.Operations)
            {
                var textId = operation.Kind == LangProjectTextsOperationKinds.Create ? operation.EntityId
                    : operation.Kind == LangProjectTextsAppendOperationKinds.Append ? operation.Target : null;
                if (textId is not { } text || operation.After is not { } after ||
                    !after.TryGetProperty("genre", out _)) continue;
                // Segment notes are only read with the writing system they are in.
                var read = new Dictionary<string, JsonElement> { ["paragraphs"] = after.GetProperty("paragraphs") };
                if (after.TryGetProperty("analysisWs", out var analysisWs)) read["analysisWs"] = analysisWs;
                var payload = TextAppendPayload.Parse(JsonSerializer.SerializeToElement(read));
                foreach (var paragraph in payload.Paragraphs)
                    written[paragraph.Id] = new(text, new WrittenContent(paragraph.Text!, [], [],
                        paragraph.Segments.SelectMany(segment => segment.Notes).Select(note => note.Text).ToArray()));
            }
        }
        return written;
    }
}
