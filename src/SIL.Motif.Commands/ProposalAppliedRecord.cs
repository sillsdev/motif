using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.Receipts;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>One Receipt's Apply record.</summary>
/// <param name="By">Who applied it, as the Receipt holds it.</param>
/// <param name="Utc">When it was applied.</param>
/// <param name="Mode">person, autonomous or unknown.</param>
/// <param name="Tried">Whether a Trial had been queued before the Apply.</param>
/// <param name="Trial">The Trial as it stood at the Apply, or null when the Receipt holds none.</param>
/// <param name="Forced">What --force went past, or null when the Apply was not forced.</param>
internal sealed record AppliedLogRead(string By, string Utc, string Mode, bool Tried, AppliedTrial? Trial,
    AppliedForce? Forced);

/// <summary>
/// Reads back what Apply saved for a Proposal: the Receipt's observed effects and Trial facts. Nothing here is
/// recomputed, so the record stays true after the project moves on.
/// </summary>
internal static class ProposalAppliedRecord
{
    /// <summary>The record for an applied Proposal, or null when it has no Receipt (a legacy or hand-set status).</summary>
    internal static AppliedRecordView? Read(MotifDatabase database, string proposalId)
    {
        string? json;
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT ReceiptJson FROM Receipts WHERE ProposalId = $id;";
            command.Parameters.AddWithValue("$id", proposalId);
            json = command.ExecuteScalar() as string;
        }
        if (json is null) return null;
        AppliedRecordView? view;
        try { view = ReadReceipt(json); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
        if (view is null) return null;

        return view;
    }

    /// <summary>
    /// Who applied each named Proposal, when, in which mode and on which Trial, from its Receipt; one with no readable
    /// Receipt is absent.
    /// </summary>
    internal static IReadOnlyDictionary<string, AppliedLogRead> ReadAppliedLog(MotifDatabase database,
        Func<string, bool> wanted)
    {
        var found = new Dictionary<string, AppliedLogRead>(StringComparer.Ordinal);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, ReceiptJson FROM Receipts;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!wanted(reader.GetString(0))) continue;
            try
            {
                using var document = JsonDocument.Parse(reader.GetString(1));
                var entry = document.RootElement.GetProperty("AppliedLogEntry");
                var root = document.RootElement;
                found[reader.GetString(0)] = new AppliedLogRead(entry.GetProperty("User").GetString()!,
                    entry.GetProperty("TimestampUtc").GetString()!, ReadMode(entry), root.TryGetProperty("firstTrialUtc", out _),
                    root.TryGetProperty("trial", out var trial) ? trial.Deserialize<AppliedTrial>() : null, ForceOf(root));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
            }
        }
        return found;
    }

    /// <summary>What an applied Proposal's Trial reads answer, or null when the Proposal is not applied.</summary>
    internal static AppliedTrialResult? ReadTrial(MotifDatabase database, string proposalId)
    {
        string? receiptId = null, appliedUtc = null;
        KeptTrial? kept = null;
        AppliedForce? forced = null;
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT p.Status, r.ReceiptId, r.ReceiptJson FROM Proposals p
                LEFT JOIN Receipts r ON r.ProposalId = p.ProposalId
                WHERE p.ProposalId = $id ORDER BY r.RecordedUtc DESC LIMIT 1;
                """;
            command.Parameters.AddWithValue("$id", proposalId);
            using var reader = command.ExecuteReader();
            if (!reader.Read() || ProposalLifecycle.Parse(reader.GetString(0)) != ProposalStatus.Applied) return null;
            if (!reader.IsDBNull(1))
            {
                receiptId = reader.GetString(1);
                try
                {
                    using var document = JsonDocument.Parse(reader.GetString(2));
                    var root = document.RootElement;
                    appliedUtc = root.GetProperty("AppliedLogEntry").GetProperty("TimestampUtc").GetString();
                    forced = ForceOf(root);
                    if (root.TryGetProperty("trial", out var json) && json.Deserialize<AppliedTrial>() is { } trial)
                        kept = new KeptTrial(trial.JobId, trial.Standing.ToString(), trial.Reason?.ToString(), trial.Gate,
                            trial.CompletedUtc);
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                }
            }
        }
        var note = kept is null
            ? "The Proposal was applied. Its Receipt keeps no Trial facts, and an applied Proposal's Trial rows are released."
            : "The Proposal was applied; these are the Trial facts its Receipt kept.";
        return new AppliedTrialResult(proposalId, appliedUtc, receiptId, kept, note,
            [new ReadTarget(TargetKind.Tool, "Read the Receipt", null, "motif_proposals", new ReadArguments(Proposal: proposalId))])
            { Forced = forced };
    }

    /// <summary>The refusal of a read that needs Trial rows an applied Proposal no longer answers from.</summary>
    internal static Refusal NoTrialRows(string projectPath, AppliedTrialResult applied) =>
        ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<Refusal>.Success(NoTrialRows(applied)),
            (database, _) => CommandOutcome<Refusal>.Success(NoTrialRows(database, applied))).Value!;

    /// <summary>Returns the refusal for an applied Proposal with a Receipt when the project file lacks its applied-log entry, or null.</summary>
    internal static Refusal? MissingFromProject(MotifDatabase database, AppliedTrialResult applied)
    {
        if (applied.ReceiptId is null || !CanonicalId.TryParse(applied.ProposalId, out var canonical)) return null;
        return AppliedLogFileCheck.TryContainsProposal(database.Project.FullFwDataPath, canonical.ToGuid()) == false
            ? ProposalApplyRunner.AppliedNotInProjectRefusal(applied.ProposalId)
            : null;
    }

    /// <summary>The refusal of a read that needs Trial rows an applied Proposal no longer answers from.</summary>
    internal static Refusal NoTrialRows(MotifDatabase database, AppliedTrialResult applied)
    {
        if (MissingFromProject(database, applied) is { } missing) return missing;
        string? retainedJobId = null;
        string? retainedAssessmentId = null;
        using (var connection = database.OpenConnection())
        {
            using (var reportCommand = connection.CreateCommand())
            {
                reportCommand.CommandText = """
                    SELECT TrialJobId FROM ReviewReports
                    WHERE ProposalId = $id AND DetailAvailable = 1
                    ORDER BY CreatedUtc DESC LIMIT 1;
                    """;
                reportCommand.Parameters.AddWithValue("$id", applied.ProposalId);
                retainedJobId = reportCommand.ExecuteScalar() as string;
            }
            if (retainedJobId is null)
            {
                using var assessmentCommand = connection.CreateCommand();
                assessmentCommand.CommandText = """
                    SELECT AssessmentId FROM Assessments
                    WHERE ProposalId = $id AND Kind = $kind
                    ORDER BY SavedUtc DESC LIMIT 1;
                    """;
                assessmentCommand.Parameters.AddWithValue("$id", applied.ProposalId);
                assessmentCommand.Parameters.AddWithValue("$kind", AssessmentKinds.Correctness);
                retainedAssessmentId = assessmentCommand.ExecuteScalar() as string;
            }
        }
        return NoTrialRows(applied, retainedJobId, retainedAssessmentId);
    }

    /// <summary>The refusal of a read that needs Trial rows an applied Proposal no longer answers from.</summary>
    internal static Refusal NoTrialRows(
        AppliedTrialResult applied,
        string? retainedJobId = null,
        string? retainedAssessmentId = null)
    {
        var appliedAt = applied.AppliedUtc is null ? "" : " at " + applied.AppliedUtc;
        if (!string.IsNullOrWhiteSpace(retainedJobId))
            return new(RefusalCodes.ProposalAlreadyApplied, FailureReason.Refused,
                $"Proposal {applied.ProposalId} was applied{appliedAt}. Its last Trial report is still retained; read its rows with: " +
                $"motif proposal trial --project <fwdata> {applied.ProposalId} --job {retainedJobId} --select rows --out <file>.");

        var batchHint = "motif query words --project <fwdata> --in <corpus> --at baseline --select form,+parse --no-parse --out <file> (or --at file:<fwdata> before Baseline recapture)";
        var wordHint = string.IsNullOrWhiteSpace(retainedAssessmentId)
            ? ""
            : $" Single word: motif report --project <fwdata> --assessment {retainedAssessmentId} --kind correctness --word <word>.";
        return new(RefusalCodes.ProposalAlreadyApplied, FailureReason.Refused,
            $"Proposal {applied.ProposalId} was applied{appliedAt}, so its Trial report rows were released. " +
            $"Batch readings: {batchHint}.{wordHint} Receipt: motif show --project <fwdata> {applied.ProposalId}.");
    }

    /// <summary>The composers each applied Proposal's Receipt recorded; a Receipt from before composers were kept has none.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<AppliedComposerView>> ReadComposers(MotifDatabase database)
    {
        var found = new Dictionary<string, IReadOnlyList<AppliedComposerView>>(StringComparer.Ordinal);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProposalId, ReceiptJson FROM Receipts;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                using var document = JsonDocument.Parse(reader.GetString(1));
                found[reader.GetString(0)] = ComposersOf(document.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                found[reader.GetString(0)] = [];
            }
        }
        return found;
    }

    private static IReadOnlyList<AppliedComposerView> ComposersOf(JsonElement receipt)
    {
        if (!receipt.TryGetProperty("Composers", out var composers) || composers.ValueKind != JsonValueKind.Array) return [];
        string[] Strings(JsonElement element) => element.ValueKind != JsonValueKind.Array ? [] :
            element.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray();
        return composers.EnumerateArray().Select(item => new AppliedComposerView(item.GetProperty("Composer").GetString()!,
            Strings(item.GetProperty("ChangeIds")), Strings(item.GetProperty("ObjectIds")))).ToArray();
    }

    // The Receipt is read as JSON, not as a Receipt: its ids are written as objects the typed read cannot restore.
    private static AppliedRecordView ReadReceipt(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var entry = root.GetProperty("AppliedLogEntry");
        var effects = root.GetProperty("ActualEffects").EnumerateArray().Select(effect => new AppliedEffectView(
            effect.GetProperty("CanonicalId").GetProperty("Value").GetString()!, effect.GetProperty("Field").GetString()!,
            Alternatives(effect.GetProperty("Before")), Alternatives(effect.GetProperty("After")))).ToArray();
        return new AppliedRecordView(entry.GetProperty("TimestampUtc").GetString()!,
            ReadMode(entry),
            entry.GetProperty("Description").GetString()!, entry.GetProperty("User").GetString()!,
            root.GetProperty("IntentDigest").GetString()!, effects, []) { Composers = ComposersOf(root), Forced = ForceOf(root) };
    }

    private static AppliedForce? ForceOf(JsonElement receipt) =>
        receipt.TryGetProperty("forced", out var forced) ? forced.Deserialize<AppliedForce>() : null;

    private static string ReadMode(JsonElement entry) =>
        entry.TryGetProperty("Mode", out var mode) && mode.ValueKind == JsonValueKind.String &&
        mode.GetString() is { Length: > 0 } value
            ? value
            : SIL.Motif.Contract.Requests.ApplyModes.Unknown;

    private static Dictionary<string, string> Alternatives(JsonElement element) =>
        element.EnumerateObject().ToDictionary(item => item.Name, item => item.Value.GetString() ?? "", StringComparer.Ordinal);
}
