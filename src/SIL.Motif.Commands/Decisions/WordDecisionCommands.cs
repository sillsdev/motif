using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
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

    private sealed record Composed(IReadOnlyList<(WordDecisionLine Line, MotifDecisionAnswer Answer)> Answers,
        IReadOnlyList<string> Notices, IReadOnlyList<OperationEnvelope> Operations, Refusal? Refusal = null);

    /// <summary>Reads the file, says what each row comes to, and with a Draft stages what is new.</summary>
    public static CommandOutcome<ImportWordDecisionsResponse> Import(ImportWordDecisionsRequest request, Actor actor) =>
        Import(request, actor, null);

    // The observer lets a test bound the work of an import's paragraph lookups.
    internal static CommandOutcome<ImportWordDecisionsResponse> Import(ImportWordDecisionsRequest request, Actor actor,
        Action<AppliedParagraphs>? observe)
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
            CommandOutcome<Dictionary<CanonicalId, AppliedParagraph>>.Success(new(CanonicalId.ByGuid)),
            (database, _) => CommandOutcome<Dictionary<CanonicalId, AppliedParagraph>>.Success(WrittenBy(database)));
        if (!written.Succeeded) return CommandOutcome<ImportWordDecisionsResponse>.Refused(written.Refusal!);

        if (request.ReportPath is { } asked && Unwritable(asked, request.FwDataPath, actor) is { } unwritable)
            return CommandOutcome<ImportWordDecisionsResponse>.Refused(unwritable);

        using var main = new ComposingScratch(request.FwDataPath);
        using var spare = new ComposingScratch(request.FwDataPath);
        var listed = main.After([], cache => SourceList.Read(cache).Where(source => source.Id.Length > 0).ToArray());
        var sources = listed.Where(source => source.Status != SourceStatus.Removed).Select(source => source.Id).ToArray();
        // An id applied under a Source since removed is still taken.
        var everySource = listed.Select(source => source.Id).ToArray();
        var applied = new AppliedParagraphs(written.Value!);
        if (request.Source is { } named && !sources.Contains(named, StringComparer.Ordinal))
            return CommandOutcome<ImportWordDecisionsResponse>.Refused(new Refusal(RefusalCodes.SourceNotFound,
                FailureReason.NotFound, NotListed(named)));

        var refused = new List<(WordDecisionLine Line, string State, string Why)>();
        var taken = new List<WordDecisionLine>();
        var first = new Dictionary<(string, string), WordDecisionLine>();
        var repeats = new List<(WordDecisionLine Line, WordDecisionLine First)>();
        var reused = ReusedKeys(lines);
        foreach (var line in lines)
        {
            if (line.NotADecision) refused.Add((line, "not-a-decision", "not a decision"));
            else if (line.Decision is not { } decision) refused.Add((line, "refused", line.Problem!));
            else if (reused.TryGetValue(line.Line, out var other))
                refused.Add((line, "refused", $"its id is also on line {other}, for another word, decision or decider"));
            else if ((line.Source ?? request.Source) is not { } source)
                refused.Add((line, "refused", "it names no Source; add \"source\" or pass --source"));
            else if (!sources.Contains(source, StringComparer.Ordinal)) refused.Add((line, "refused", NotListed(source)));
            else if (applied.OtherOwner(decision, everySource) is { } owner)
                refused.Add((line, "refused",
                    $"its id '{decision.Key}' already belongs to {owner}; give this decision a new id"));
            else if (!decision.ByAgent && actor.IsAgent)
                refused.Add((line, "held", "a person's decision; a person imports it"));
            else if (first.TryGetValue((source, decision.Key), out var earlier)) repeats.Add((line, earlier));
            else
            {
                first[(source, decision.Key)] = line;
                // Only a row that names its own Source, and no picked place, is recorded once per Source.
                taken.Add(line with { Decision = decision with
                    { Source = source, AnySource = line.Source is null || decision.SentencePicked } });
            }
        }

        var (composed, unknown) = main.After([], cache =>
            (spare.After([], scratch => Compose(cache, scratch, taken, applied)), Unrecorded(cache, applied)));
        if (composed.Refusal is { } outside)
            return CommandOutcome<ImportWordDecisionsResponse>.Refused(outside);
        var operations = composed.Operations.Count;
        var rows = Rows(composed, refused, repeats);
        if (request.Strict && rows.Count(row => row.State == "refused" || row.State == "held") is > 0 and var bad)
            return CommandOutcome<ImportWordDecisionsResponse>.Refused(new Refusal(RefusalCodes.WordDecisionRowsRefused,
                FailureReason.Refused, $"{bad} rows are refused or held, so --strict staged nothing. Run without " +
                    "--draft to list them."));

        // Without a Draft the composition is checked against an empty one, read-only, and promises what --draft takes.
        if (operations > 0)
        {
            var outcome = Stage(request.FwDataPath, request.Draft, taken, applied, actor);
            if (!outcome.Succeeded) return CommandOutcome<ImportWordDecisionsResponse>.Refused(outcome.Refusal!);
            composed = outcome.Value!;
            operations = composed.Operations.Count;
            rows = Rows(composed, refused, repeats);
        }
        observe?.Invoke(applied);
        var staged = operations > 0 ? request.Draft : null;
        // Counted on the saved project: a Draft's own paragraphs are in no applied Proposal either.
        IReadOnlyList<string> notices = unknown == 0 ? composed.Notices :
        [
            .. composed.Notices,
            $"{unknown:N0} decision paragraphs in the project come from no Proposal Motif's store holds, so a " +
                "paragraph a person removed by hand could be written again.",
        ];

        var report = (OutReceipt?)null;
        if (request.ReportPath is { } reportPath)
        {
            var text = new StringBuilder();
            foreach (var row in rows) text.AppendLine(JsonSerializer.Serialize(row, ReportOptions));
            var (receipt, refusal) = OutFileGuard.WriteText(reportPath, false, text.ToString(), rows.Count,
                request.FwDataPath, actor);
            if (refusal is not null) return CommandOutcome<ImportWordDecisionsResponse>.Refused(refusal);
            report = receipt;
        }

        int Count(string state) => rows.Count(row => row.State == state);
        var told = rows.Where(row => row.State is not ("written" or "already-there") || row.Why is not null)
            .ToArray();
        return CommandOutcome<ImportWordDecisionsResponse>.Success(new(
            new(Count("written"), Count("already-there"), Count("held"), Count("gone"), Count("person-decided"),
                Count("newer-stands"), Count("refused"), Count("not-a-decision"),
                rows.Count(row => row.Why == MotifDecisionComposer.AnotherSourceDiffers)),
            [.. told.Take(RowsShown)], Math.Max(0, told.Length - RowsShown),
            notices, staged, operations, report));
    }

    private static readonly JsonSerializerOptions ReportOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string NotListed(string source) =>
        $"'{source}' is not a Source in this project's list. A text kept back for testing must not be registered as a " +
        "Source or used for decisions.";

    // The rows an explicit id cannot tell apart, each with another line that has its id.
    private static Dictionary<int, int> ReusedKeys(IReadOnlyList<WordDecisionLine> lines)
    {
        var reused = new Dictionary<int, int>();
        foreach (var group in lines.Where(line => line.Decision is not null).GroupBy(line => line.Decision!.Key,
                     StringComparer.Ordinal))
        {
            var about = group.GroupBy(line => (DecisionStanding.Clean(line.Decision!.Word), line.Decision.Decision,
                line.Decision.ByAgent, line.Decision.IntendedForm,
                line.Decision.Reading is { } reading ? DecisionStanding.Morphs(reading) : null)).ToArray();
            if (about.Length < 2) continue;
            foreach (var one in about)
                foreach (var line in one)
                    reused[line.Line] = about.First(other => !other.Key.Equals(one.Key)).First().Line;
        }
        return reused;
    }

    // Refused before anything is staged; an import never replaces a file, so it cannot overwrite its input.
    private static Refusal? Unwritable(string path, string project, Actor actor)
    {
        if (File.Exists(path) || Directory.Exists(path) ||
            !Directory.Exists(Path.GetDirectoryName(MachineScope.FullPath(path))))
            return new Refusal(RefusalCodes.WordDecisionReportUnwritable, FailureReason.InvalidArgument,
                "The report file cannot be written at the path given, or a file is already there.",
                new Dictionary<string, string> { ["file"] = Path.GetFileName(path) });
        return OutFileGuard.Prepare(path, false, project, actor).Refusal;
    }

    private static Composed Compose(LcmCache cache, LcmCache scratch, IReadOnlyList<WordDecisionLine> lines,
        AppliedParagraphs applied)
    {
        var plan = MotifDecisionComposer.Build(cache, scratch, new MotifDecisionIntent("",
            cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id,
            lines.Select(line => line.Decision!).ToArray(), WrittenBefore: applied.Written, NotesBefore: applied.Notes));
        if (plan.OutsideGenre is { } text)
            return new([], plan.Notices, [], new Refusal(RefusalCodes.TextMotifGenreMissing, FailureReason.Refused,
                $"Decisions Text {text.Value} is no longer in the Genre \"{MotifGenre.Name}\", so nothing was staged. " +
                $"Restore it with the operation {LangProjectTextsGenreOperationKinds.Restore} on that Text, or in " +
                "FieldWorks, then import again.", new Dictionary<string, string> { ["text"] = text.Value }));
        var answers = lines.Select((line, at) => (line, StandsAsWritten(cache, line, plan.Answers[at], applied)))
            .ToArray();
        return new(answers, plan.Notices, plan.Operations);
    }

    private static int Unrecorded(LcmCache cache, AppliedParagraphs applied)
    {
        var known = applied.Written.Select(item => item.Paragraph.ToGuid()).ToHashSet();
        var prefix = MotifGenre.DecisionsTitle("", 1);
        return cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances()
            .Where(text => (MotifGenre.Holds(text) || MotifGenre.Lost(text)) &&
                (text.Name.BestVernacularAnalysisAlternative.Text ?? "").StartsWith(prefix, StringComparison.Ordinal))
            .Sum(text => text.ContentsOA?.ParagraphsOS.Count(paragraph => !known.Contains(paragraph.Guid)) ?? 0);
    }

    // A paragraph still as Motif applied it was not changed by a person; the row's sentence, place or reason was.
    private static MotifDecisionAnswer StandsAsWritten(LcmCache cache, WordDecisionLine line,
        MotifDecisionAnswer answer, AppliedParagraphs applied)
    {
        if (answer.State != MotifDecisionState.Held ||
            answer.Why?.EndsWith(MotifDecisionComposer.TagDiffers, StringComparison.Ordinal) == true) return answer;
        if (applied.Of(line.Decision!.Source!, line.Decision.Key) is not { } found) return answer;
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        return repository.TryGetObject(found.Paragraph.Text.ToGuid(), out var held) && held is IText text &&
            ExistingParagraph.Difference(cache, text.ContentsOA, found.Id, found.Paragraph.Content,
                cache.DefaultAnalWs) is null
            ? answer with
            {
                State = MotifDecisionState.AlreadyThere,
                Why = "its sentence, place or reason differs from what was written",
            }
            : answer;
    }

    private static List<WordDecisionRow> Rows(Composed composed,
        IReadOnlyList<(WordDecisionLine Line, string State, string Why)> refused,
        IReadOnlyList<(WordDecisionLine Line, WordDecisionLine First)> repeats)
    {
        var rows = composed.Answers.Select(item => new WordDecisionRow(item.Line.Line,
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

    // Into the Draft named; without one, into an unsaved empty Draft that is only checked, writing nothing.
    private static CommandOutcome<Composed> Stage(string projectPath, string? draft,
        IReadOnlyList<WordDecisionLine> lines, AppliedParagraphs applied, Actor actor)
    {
        if (draft is not null)
            return ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, Into);
        var noStore = new Composed([], [], []);
        var read = ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<Composed>.Success(noStore), Into);
        return read.Succeeded && ReferenceEquals(read.Value, noStore)
            ? ProjectStoreCommand.RunOperation(projectPath,
                () => Into(null, ProjectStoreCommand.Locate(projectPath)))
            : read;

        CommandOutcome<Composed> Into(MotifDatabase? database, ProjectLocator project)
        {
            using var spare = new ComposingScratch(projectPath);
            Composed? composed = null;
            var authored = JsonSerializer.SerializeToElement(new { rows = lines.Count });
            ProposalCommands.ComposeStep[] steps =
            [
                new(null, ComposerVerbNames.WordDecisionComposer, (cache, _) =>
                {
                    composed = spare.After([], scratch => Compose(cache, scratch, lines, applied));
                    return (authored, composed.Operations);
                }, Authored: authored),
                // The empty step makes the batch validate the last operation against the scratch project.
                new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), [])),
            ];
            var outcome = ProposalCommands.ComposeStepsIntoDraft(database, project, draft ?? "", steps, actor,
                unsaved: draft is null);
            return outcome.Succeeded && composed!.Refusal is null
                ? CommandOutcome<Composed>.Success(composed)
                : CommandOutcome<Composed>.Refused(outcome.Refusal ?? composed!.Refusal!);
        }
    }

    // The paragraphs applied Proposals added, so one a person has since removed is not added again.
    private static Dictionary<CanonicalId, AppliedParagraph> WrittenBy(MotifDatabase database)
    {
        var written = new Dictionary<CanonicalId, AppliedParagraph>(CanonicalId.ByGuid);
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
