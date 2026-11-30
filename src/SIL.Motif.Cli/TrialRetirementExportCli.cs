using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Cli;

/// <summary>
/// Writes every retirement row of a saved Trial to one JSON Lines file, so a gate reads the whole multiset in one
/// process call instead of one call per cursor page. The rows are those the cursor pages return, in the same order.
/// </summary>
internal static class TrialRetirementExportCli
{
    internal static CommandResult Run(string project, ReviewReadRequest request, string outPath, string? parserPath, bool asJson)
    {
        var read = TrialReviewReads.ReadStoredWhole(project, request, parserPath);
        if (!read.Succeeded) return ProposalCommandRenderer.Render(read, asJson);
        if (read.Value is not AvailableTrialResult { Report: { } report } ||
            report.Losses is not { RetirementAttestation: { } attestation } losses)
            return ProposalCommandRenderer.Render(CommandOutcome<TrialRetirementExportSummary>.Refused(new Refusal(
                RefusalCodes.TrialRetirementNone, FailureReason.Refused,
                "The saved Trial holds no retirement rows: no word was waived with --expect-loss.")), asJson);
        var rows = losses.NewlyLostReadings.Where(row => row.Signature is null)
            .Concat(losses.NewlyLostReadings.Where(row => row.Signature is not null)).ToArray();
        string? temporary = null;
        var moved = false;
        try
        {
            var fullPath = Path.GetFullPath(outPath);
            temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long bytes = 0;
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                foreach (var row in rows)
                {
                    var line = JsonSerializer.SerializeToUtf8Bytes(row, ReviewJson.Options);
                    file.Write(line);
                    file.WriteByte((byte)'\n');
                    hash.AppendData(line);
                    hash.AppendData("\n"u8);
                    bytes += line.Length + 1;
                }
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, fullPath, overwrite: true);
            moved = true;
            return ProposalCommandRenderer.Render(CommandOutcome<TrialRetirementExportSummary>.Success(
                new TrialRetirementExportSummary(fullPath, rows.Length, rows.Count(row => row.Signature is not null), bytes,
                    Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), report.ReportId, report.ReportDigest,
                    attestation.Complete, attestation.WaivedWords, attestation.Limitations)), asJson);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ProposalCommandRenderer.Render(CommandOutcome<TrialRetirementExportSummary>.Refused(new Refusal(
                RefusalCodes.TrialRetirementOutUnwritable, FailureReason.InvalidArgument,
                $"--out '{outPath}' could not be written: {exception.Message}")), asJson);
        }
        finally
        {
            if (!moved && temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
