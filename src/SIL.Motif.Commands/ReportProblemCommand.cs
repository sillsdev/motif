using System.Runtime.InteropServices;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;

namespace SIL.Motif.Commands;

/// <summary>
/// Builds a local, redacted diagnostic bundle without sending or publishing anything automatically.
/// </summary>
public static class ReportProblemCommand
{
    private const int MaxLogLines = 20;

    /// <summary>Builds a redacted diagnostic bundle for the optional project or the local machine.</summary>
    public static CommandOutcome<ReportProblemResponse> BuildPreview(ReportProblemRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        bool? flexOpen = null;
        bool? externalChange = null;
        string? cacheState = null;
        int? pendingUndoCount = null;
        bool? reconciliationNeeded = null;
        string? projectPath = null;
        var projectLabel = "<none>";
        var redactedLogs = new List<string>();

        if (!string.IsNullOrWhiteSpace(request.ProjectPath))
        {
            var status = StatusCommand.Read(new StatusRequest(request.ProjectPath));
            if (!status.Succeeded)
                return CommandOutcome<ReportProblemResponse>.Refused(status.Refusal!);

            var value = status.Value!;
            projectPath = value.ProjectPath;
            projectLabel = ProblemRedactor.ProjectPlaceholder;
            flexOpen = value.FlexOpen;
            externalChange = value.ExternalChangeDetected;
            cacheState = value.CacheState;
            pendingUndoCount = value.PendingUndoCount;
            reconciliationNeeded = value.ReconciliationNeeded;

            redactedLogs.AddRange(ReadTailRedacted(ProjectDiagnosticLog.PathFor(projectPath), projectPath));
        }
        else
        {
            var machineLog = ProjectDiagnosticLog.MachinePathFor(MotifDataPaths.ResolveWorkerRoot());
            redactedLogs.AddRange(ReadTailRedacted(machineLog, null));
        }

        var response = new ReportProblemResponse(
            Preview: true,
            Sent: false,
            MotifVersion: MotifProductVersion.CurrentText,
            Runtime: RuntimeInformation.FrameworkDescription,
            OperatingSystem: RuntimeInformation.OSDescription,
            ProjectLabel: projectLabel,
            FlexOpen: flexOpen,
            ExternalChangeDetected: externalChange,
            CacheState: cacheState,
            PendingUndoCount: pendingUndoCount,
            ReconciliationNeeded: reconciliationNeeded,
            RedactedLogLines: redactedLogs,
            StrippedCategories: ProblemRedactor.StrippedCategories,
            Summary: "Local redacted diagnostic bundle only. Nothing was sent.");

        return CommandOutcome<ReportProblemResponse>.Success(response);
    }

    private static IReadOnlyList<string> ReadTailRedacted(string logPath, string? projectPath)
    {
        if (!File.Exists(logPath)) return [];
        try
        {
            var lines = File.ReadLines(logPath).TakeLast(MaxLogLines);
            var redacted = new List<string>();
            foreach (var line in lines)
            {
                var scrubbed = ProblemRedactor.RedactLogLine(line, projectPath);
                if (!string.IsNullOrWhiteSpace(scrubbed))
                    redacted.Add(scrubbed);
            }
            return redacted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
