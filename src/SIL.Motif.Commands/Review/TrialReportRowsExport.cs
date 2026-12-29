using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Writes every row a Trial gate reads from a saved report to one JSON Lines file in a single call: the retirement rows
/// the cursor pages return, then the rows of each loss flag the wordforms section lists. Loss rows are read a page at a
/// time and written as they arrive, so only one page of them is held; retirement rows already travel in the loaded report.
/// Stopped rows, one per stopped case in case-key order, are streamed from the retained cases so the report line need not carry them. Last come the witness rows: every case of the Trial's retained export (each carries its <c>explicitInput</c>), read a page
/// at a time in the export's frozen order.
/// </summary>
public static class TrialReportRowsExport
{
    private static readonly ReviewFlagId[] LossFlags = [ReviewFlagId.NewWordFailures, ReviewFlagId.ConfirmedReadingsLost];

    /// <summary>Writes the file at <paramref name="outPath"/> and returns what it holds, or a refusal that leaves no file.</summary>
    public static CommandOutcome<TrialReportRowsSummary> Write(string projectPath, ReviewReadRequest request, string outPath, Actor actor,
        string? parserPath = null) => Write(projectPath, request, outPath, actor, interceptPage: null, parserPath);

    /// <summary>Writes the report line, the row lines or both, then the check line when one is given.</summary>
    public static CommandOutcome<TrialReportRowsSummary> Write(string projectPath, ReviewReadRequest request, string outPath,
        TrialRowsSelection selection, Actor actor, string? parserPath = null, bool force = false) =>
        Write(projectPath, request, outPath, actor, interceptPage: null, parserPath, interceptWitnessPage: null, selection, force);

    internal static CommandOutcome<TrialReportRowsSummary> Write(string projectPath, ReviewReadRequest request, string outPath, Actor actor,
        Func<ReviewReadRequest, CommandOutcome<TrialReviewResult>, CommandOutcome<TrialReviewResult>>? interceptPage,
        string? parserPath = null, Func<TrialWitnessPage, TrialWitnessPage?>? interceptWitnessPage = null,
        TrialRowsSelection? selection = null, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(actor);
        selection ??= new TrialRowsSelection();
        var absent = CommandOutcome<TrialReportRowsSummary>.Refused(NotFound(TrialReviewReads.Absent(request)));
        return ProjectStoreCommand.ReadExisting(projectPath, absent, (database, project) =>
        {
            var key = ProjectWorkspaceKey.Compute(project);
            var commands = new TrialReviewCommands(database, parserPath);
            var read = TrialReviewReads.ReadReport(database, parserPath, request with { ProjectKey = key });
            if (!read.Succeeded) return CommandOutcome<TrialReportRowsSummary>.Refused(read.Refusal!);
            if (read.Value is not AvailableTrialResult { Report: { } report })
                return CommandOutcome<TrialReportRowsSummary>.Refused(NotFound(read));
            var losses = report.Losses;
            string? temporary = null;
            var moved = false;
            try
            {
                var (fullPath, begun, begin) = OutFileGuard.Begin(outPath, force, projectPath, actor, createFolder: false);
                if (begin is not null) return CommandOutcome<TrialReportRowsSummary>.Refused(begin);
                temporary = begun;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long bytes = 0;
                var lines = 0;
                var lists = new List<TrialLossList>();
                var witnesses = 0;
                var stoppedRows = 0;
                var comparisonComplete = false;
                Refusal? pageRefusal = null;
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    void RawLine(string kind, string json)
                    {
                        var line = System.Text.Encoding.UTF8.GetBytes("{\"kind\":\"" + kind + "\",\"row\":" + json + "}");
                        file.Write(line);
                        file.WriteByte((byte)'\n');
                        hash.AppendData(line);
                        hash.AppendData("\n"u8);
                        bytes += line.Length + 1;
                        lines++;
                    }

                    void Line(string kind, string? flag, object row)
                    {
                        var line = JsonSerializer.SerializeToUtf8Bytes(flag is null
                            ? new { kind, row } : (object)new { kind, flag, row }, ReviewJson.Options);
                        file.Write(line);
                        file.WriteByte((byte)'\n');
                        hash.AppendData(line);
                        hash.AppendData("\n"u8);
                        bytes += line.Length + 1;
                        lines++;
                    }

                    if (selection.Report)
                    {
                        var whole = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(read.Value, ReviewJson.Options))!.ToJsonString();
                        RawLine("report", whole);
                    }
                    if (selection.Rows && losses?.RetirementAttestation is not null)
                    {
                        var retirement = (losses.NewlyLostReadings ?? []).OrderBy(row => row.Signature is not null).ToArray();
                        foreach (var row in retirement) Line("retirement", null, row);
                    }
                    // No stopped cases means no detail is needed for them.
                    if ((selection.Rows || selection.Stopped) && (report.StoppedWordsTotal ?? report.StoppedWords?.Count ?? 0) > 0)
                    {
                        try
                        {
                            foreach (var stopped in new ReviewReportRepository(database).StreamStoppedCases(key, new ReviewReportId(report.ReportId)))
                            {
                                Line("stopped", null, stopped);
                                stoppedRows++;
                            }
                        }
                        catch (ReviewDetailUnavailableException exception)
                        {
                            var facts = new Dictionary<string, string> { ["reason"] = exception.Reason };
                            if (exception.SummaryUri is not null) facts["summaryUri"] = exception.SummaryUri;
                            pageRefusal = new Refusal(RefusalCodes.ReviewDetailUnavailable, FailureReason.Refused,
                                (exception.Explanation ?? "Report detail is no longer retained.") + " Rerun the Trial to get it back.", facts);
                        }
                    }
                    foreach (var flag in pageRefusal is null && selection.Rows ? LossFlags : [])
                    {
                        var written = 0;
                        long? total = null;
                        var availability = "unavailable";
                        string? cursor = null;
                        do
                        {
                            var pageRequest = new ReviewReadRequest(key, request.ProposalId, ReportId: report.ReportId,
                                Detail: DetailLevel.Full, Section: "wordforms", Flag: flag, Cursor: cursor, Limit: 200);
                            var page = commands.Read(pageRequest);
                            if (interceptPage is not null) page = interceptPage(pageRequest, page);
                            if (!page.Succeeded || page.Value is not AvailableTrialResult { Report.Page: { } items })
                            {
                                pageRefusal = NotFound(page);
                                break;
                            }
                            total = items.TotalMatching;
                            availability = Wire(items.ListAvailability);
                            var wordRows = items.Items.OfType<SIL.Motif.Contract.Review.WordRow>().ToArray();
                            if (items.ListAvailability != ListAvailability.Complete || total is null || wordRows.Length != items.Items.Count)
                            {
                                pageRefusal = Incomplete(flag, availability, written + wordRows.Length, total, report.ReportId);
                                break;
                            }
                            foreach (var row in wordRows)
                            {
                                Line("loss", Wire(flag), row);
                                written++;
                            }
                            cursor = items.NextCursor;
                        } while (cursor is not null);
                        if (pageRefusal is null && written != total)
                            pageRefusal = Incomplete(flag, availability, written, total, report.ReportId);
                        if (pageRefusal is not null) break;
                        lists.Add(new TrialLossList(Wire(flag), total, written, availability));
                    }
                    if (pageRefusal is null && selection.Rows)
                    {
                        var jobId = report.Pins.TrialJobId;
                        TrialWitnessReader? witnessReader = null;
                        try
                        {
                            witnessReader = TrialWitnessReader.TryOpen(database, jobId, report.ReportId, report.ReportDigest);
                        }
                        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or
                            AssessmentExpiredException or KeyNotFoundException)
                        {
                            witnessReader = null;
                        }
                        if (witnessReader is null)
                        {
                            pageRefusal = IncompleteWitnesses(witnesses, null, jobId, report.ReportId);
                        }
                        else
                        {
                            int? offset = 0;
                            var total = 0;
                            TrialWitnessPage? pinned = null;
                            while (offset is { } start)
                            {
                                TrialWitnessPage? page;
                                try { page = witnessReader.ReadPage(start, 200); }
                                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or
                                    AssessmentExpiredException or KeyNotFoundException)
                                {
                                    page = null;
                                }
                                if (page is not null && interceptWitnessPage is not null) page = interceptWitnessPage(page);
                                if (page is null)
                                {
                                    pageRefusal = IncompleteWitnesses(witnesses, pinned?.TotalSubmitted, jobId, report.ReportId);
                                    break;
                                }
                                pinned ??= page;
                                if (page.EvidenceDigest != pinned.EvidenceDigest || page.ReportId != report.ReportId ||
                                    page.ReportDigest != report.ReportDigest || page.TotalSubmitted != pinned.TotalSubmitted)
                                {
                                    pageRefusal = IncompleteWitnesses(witnesses, pinned.TotalSubmitted, jobId, report.ReportId);
                                    break;
                                }
                                comparisonComplete = pinned.ComparisonComplete;
                                total = pinned.TotalSubmitted;
                                if (page.Words.Count != Math.Min(200, total - start))
                                {
                                    pageRefusal = IncompleteWitnesses(witnesses, total, jobId, report.ReportId);
                                    break;
                                }
                                foreach (var word in page.Words)
                                {
                                    Line("witness", null, word);
                                    witnesses++;
                                }
                                offset = page.NextCursor is null ? null : start + page.Words.Count;
                            }
                            if (pageRefusal is null && witnesses != total)
                                pageRefusal = IncompleteWitnesses(witnesses, total, jobId, report.ReportId);
                        }
                    }
                    if (pageRefusal is null && selection.CheckRow is not null) RawLine("check", selection.CheckRow);
                    file.Flush(flushToDisk: true);
                }
                if (pageRefusal is not null) return CommandOutcome<TrialReportRowsSummary>.Refused(pageRefusal);
                moved = true;
                if (OutFileGuard.Commit(fullPath, temporary, force, projectPath, actor) is { } committed) return CommandOutcome<TrialReportRowsSummary>.Refused(committed);
                var attestation = losses?.RetirementAttestation;
                var newlyLost = losses?.NewlyLostReadings ?? [];
                return CommandOutcome<TrialReportRowsSummary>.Success(new TrialReportRowsSummary(fullPath, lines,
                    attestation is null ? 0 : newlyLost.Count, attestation is null ? 0 : newlyLost.Count(row => row.Signature is not null),
                    bytes, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), report.ReportId, report.ReportDigest,
                    attestation is not null, attestation?.Complete ?? false, attestation?.WaivedWords ?? [],
                    attestation?.Limitations ?? [], report.Pins.TrialJobId, witnesses, comparisonComplete, lists, stoppedRows));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return CommandOutcome<TrialReportRowsSummary>.Refused(new Refusal(RefusalCodes.TrialRowsOutUnwritable,
                    FailureReason.InvalidArgument, $"--out '{outPath}' could not be written: {exception.Message}"));
            }
            finally
            {
                if (!moved && temporary is not null)
                {
                    try { File.Delete(temporary); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
            }

        });
    }

    private static Refusal Incomplete(ReviewFlagId flag, string availability, int written, long? total, string reportId) =>
        new(RefusalCodes.TrialLossListIncomplete, FailureReason.Refused,
            $"The saved Trial cannot list every row of loss flag '{Wire(flag)}' (listAvailability {availability}, {written} of " +
            $"{total?.ToString() ?? "an unknown number"} rows), so no file was written and no stub rows are ever written. " +
            $"Rerun the Trial (report {reportId}) so every loss row is retained, then write the rows again with: " +
            $"motif proposal trial --project <fwdata> <proposalId> --out <file.jsonl>.");

    private static Refusal IncompleteWitnesses(int written, int? total, string jobId, string reportId) =>
        new(RefusalCodes.TrialWitnessListIncomplete, FailureReason.Refused,
            $"The retained evidence of Trial {jobId} cannot list every case ({written} of {total?.ToString() ?? "an unknown number"} read; " +
            $"retained inputs or assessments are missing, short or unreadable), so no file was written and no stub rows are ever written. " +
            $"Rerun the Trial (report {reportId}) so its evidence is retained, then write the rows again with: " +
            $"motif proposal trial --project <fwdata> <proposalId> --job {jobId} --out <file.jsonl>.");

    private static string Wire<T>(T value) => JsonSerializer.Serialize(value, ReviewJson.Options).Trim('"');

    private static Refusal NotFound(CommandOutcome<TrialReviewResult> outcome) =>
        outcome.Refusal ?? (outcome.Value is AppliedTrialResult applied ? ProposalAppliedRecord.NoTrialRows(applied) : null) ?? new Refusal(RefusalCodes.DifferenceNoTrial, FailureReason.NotFound,
            "The Proposal has no saved Trial report to read rows from.");
}

/// <summary>Which lines <c>--out</c> writes: the whole report as line 1, the row lines, the stopped lines, and a last check line.</summary>
/// <param name="Report">Write the report line.</param>
/// <param name="Rows">Write the retirement, stopped, loss and witness lines.</param>
/// <param name="CheckRow">The check result as compact JSON, written as the last line, or null.</param>
/// <param name="Stopped">Write the stopped lines even when <paramref name="Rows"/> is false.</param>
public sealed record TrialRowsSelection(bool Report = true, bool Rows = true, string? CheckRow = null, bool Stopped = false);
