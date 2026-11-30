using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// Writes every row a Trial gate reads from a saved report to one JSON Lines file in a single call: the retirement rows
/// the cursor pages return, then the rows of each loss flag the wordforms section lists. Loss rows are read a page at a
/// time and written as they arrive, so only one page of them is held; retirement rows already travel in the loaded report.
/// </summary>
public static class TrialReportRowsExport
{
    private static readonly ReviewFlagId[] LossFlags = [ReviewFlagId.NewWordFailures, ReviewFlagId.ConfirmedReadingsLost];

    /// <summary>Writes the file at <paramref name="outPath"/> and returns what it holds, or a refusal that leaves no file.</summary>
    public static CommandOutcome<TrialReportRowsSummary> Write(string projectPath, ReviewReadRequest request, string outPath,
        string? parserPath = null)
    {
        var absent = CommandOutcome<TrialReportRowsSummary>.Refused(NotFound(TrialReviewReads.Absent(request)));
        return ProjectStoreCommand.ReadExisting(projectPath, absent, (database, project) =>
        {
            var key = ProjectWorkspaceKey.Compute(project);
            var commands = new TrialReviewCommands(database, parserPath);
            var read = commands.Read(request with { ProjectKey = key });
            if (!read.Succeeded) return CommandOutcome<TrialReportRowsSummary>.Refused(read.Refusal!);
            if (read.Value is not AvailableTrialResult { Report: { } report })
                return CommandOutcome<TrialReportRowsSummary>.Refused(NotFound(read));
            var losses = report.Losses;
            string? temporary = null;
            var moved = false;
            try
            {
                var fullPath = Path.GetFullPath(outPath);
                temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long bytes = 0;
                var lines = 0;
                var lists = new List<TrialLossList>();
                Refusal? pageRefusal = null;
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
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

                    var retirement = (losses?.NewlyLostReadings ?? [])
                        .Where(row => row.Signature is null).Concat((losses?.NewlyLostReadings ?? []).Where(row => row.Signature is not null)).ToArray();
                    if (losses?.RetirementAttestation is not null)
                        foreach (var row in retirement) Line("retirement", null, row);
                    foreach (var flag in LossFlags)
                    {
                        var written = 0;
                        long? total = null;
                        var availability = "unavailable";
                        string? cursor = null;
                        do
                        {
                            var page = commands.Read(new ReviewReadRequest(key, request.ProposalId, ReportId: report.ReportId,
                                Detail: DetailLevel.Full, Section: "wordforms", Flag: flag, Cursor: cursor, Limit: 200));
                            if (!page.Succeeded || page.Value is not AvailableTrialResult { Report.Page: { } items })
                            {
                                pageRefusal = NotFound(page);
                                break;
                            }
                            total = items.TotalMatching;
                            availability = Wire(items.ListAvailability);
                            foreach (var row in items.Items.OfType<SIL.Motif.Contract.Review.WordRow>())
                            {
                                Line("loss", Wire(flag), row);
                                written++;
                            }
                            cursor = items.NextCursor;
                        } while (cursor is not null);
                        if (pageRefusal is not null) break;
                        lists.Add(new TrialLossList(Wire(flag), total, written, availability));
                    }
                    file.Flush(flushToDisk: true);
                }
                if (pageRefusal is not null) return CommandOutcome<TrialReportRowsSummary>.Refused(pageRefusal);
                File.Move(temporary, fullPath, overwrite: true);
                moved = true;
                var attestation = losses?.RetirementAttestation;
                return CommandOutcome<TrialReportRowsSummary>.Success(new TrialReportRowsSummary(fullPath, lines,
                    attestation is null ? 0 : losses!.NewlyLostReadings.Count, attestation is null ? 0 : losses!.NewlyLostReadings.Count(row => row.Signature is not null),
                    bytes, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), report.ReportId, report.ReportDigest,
                    attestation is not null, attestation?.Complete ?? false, attestation?.WaivedWords ?? [],
                    attestation?.Limitations ?? [], lists));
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

    private static string Wire<T>(T value) => JsonSerializer.Serialize(value, ReviewJson.Options).Trim('"');

    private static Refusal NotFound(CommandOutcome<TrialReviewResult> outcome) =>
        outcome.Refusal ?? new Refusal(RefusalCodes.DifferenceNoTrial, FailureReason.NotFound,
            "The Proposal has no saved Trial report to read rows from.");
}
