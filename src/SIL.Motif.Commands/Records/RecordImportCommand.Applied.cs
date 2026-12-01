using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Receipts;
using SIL.TextEditing.Project;

namespace SIL.Motif.Commands.Records;

public static partial class RecordImportCommand
{
    private const string AlreadyAppliedReason = "already applied";

    private static string Sha(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>A single-file Draft's record of its file, shaped like a folder's manifest entries.</summary>
    private static JsonElement RecordedEntry(string path, string text, Planned found)
    {
        var entry = new JsonObject { ["sha256"] = Sha(text), ["path"] = path, ["operations"] = found.Lowering.Operations.Count };
        if (found.Plan.Kind is { } kind) entry["kind"] = kind;
        if (found.Plan.RecordGuid is { } record) entry["record"] = CanonicalId.FromGuid(record).Value;
        if (found.Plan.BaseVerdict == ProjectRecordBaseVerdict.Fresh) entry["status"] = UpdatedStatus;
        var refused = found.Lowering.Refusals.Count + found.Lowering.PlanRefusals.Count;
        if (refused > 0) entry["refusedChanges"] = refused;
        return JsonSerializer.SerializeToElement(new JsonObject { ["entries"] = new JsonArray(entry) });
    }

    /// <summary>
    /// The edited files of a record-import Proposal, each with its record's digest read from the saved project, for the Receipt.
    /// Called after the Apply was saved, on a cache that reads the saved project as an import will, so the digests match.
    /// </summary>
    internal static IReadOnlyList<AppliedRecordFile>? PostApplyFiles(LcmCache saved, Proposal envelope)
    {
        if (envelope.Extensions is not { ValueKind: JsonValueKind.Object } extensions ||
            !extensions.TryGetProperty("composers", out var composers) || composers.ValueKind != JsonValueKind.Array) return null;
        var files = new List<AppliedRecordFile>();
        var schemas = new SchemaSet(saved);
        foreach (var composer in composers.EnumerateArray())
        {
            if (composer.ValueKind != JsonValueKind.Object || !composer.TryGetProperty("composer", out var name) ||
                name.GetString() != "RecordImport" || !composer.TryGetProperty("input", out var input) ||
                !input.TryGetProperty("recordImport", out var summary) || summary.ValueKind != JsonValueKind.Object ||
                !summary.TryGetProperty("entries", out var entries) ||
                entries.ValueKind != JsonValueKind.Array || !RanOnlyItsOwnOperations(composer, input, envelope)) continue;
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.TryGetProperty("code", out _) || entry.TryGetProperty("refusedChanges", out _) ||
                    Text(entry, "status") != UpdatedStatus || Text(entry, "sha256") is not { } sha ||
                    Text(entry, "kind") is not { } kind || Text(entry, "record") is not { } record ||
                    !CanonicalId.TryParse(record, out var id) || schemas.For(kind) is not { } tools) continue;
                try
                {
                    if (new ProjectRecordExporter(saved, tools.Schema).Export(kind, id.ToGuid()).Base is { } post)
                        files.Add(new AppliedRecordFile(sha, record, post));
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    // A record that cannot be exported records nothing, so its file stays stale.
                }
            }
        }
        return files.Count == 0 ? null : files;
    }

    /// <summary>
    /// True when every operation the Proposal runs is one this import staged, unedited: the Draft was not given other
    /// operations and none of the import's was removed or amended, so each file's edits are exactly what the file said.
    /// </summary>
    private static bool RanOnlyItsOwnOperations(JsonElement composer, JsonElement input, Proposal envelope)
    {
        if (Text(input, "operationsDigest") is not { } digest ||
            !composer.TryGetProperty("operationIds", out var ids) || ids.ValueKind != JsonValueKind.Array) return false;
        var own = ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!).ToHashSet(StringComparer.Ordinal);
        return envelope.Operations.Count == own.Count &&
            envelope.Operations.All(operation => own.Contains(operation.OperationId.Value)) &&
            ProposalCommands.OperationsDigest(envelope.Operations) == digest;
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    /// <summary>The record digests applied Receipts hold, by file text hash.</summary>
    private sealed class AppliedFiles
    {
        private readonly Dictionary<string, HashSet<(string Record, string Post)>> _byHash = new(StringComparer.Ordinal);

        public static AppliedFiles Load(string projectPath, IReadOnlySet<string> wanted)
        {
            var index = new AppliedFiles();
            // A store that cannot be read leaves the index empty, so the file stays stale.
            ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<string>.Success(""), (database, _) =>
            {
                foreach (var json in new SIL.Motif.Worker.Store.ProposalRepository(database).ListReceiptsWithRecordFiles())
                    index.Add(json, wanted);
                return CommandOutcome<string>.Success("");
            });
            return index;
        }

        private void Add(string json, IReadOnlySet<string> wanted)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Array) return;
                foreach (var file in document.RootElement.EnumerateArray())
                {
                    if (Text(file, "sha256") is not { } sha || !wanted.Contains(sha) ||
                        Text(file, "record") is not { } record || Text(file, "post") is not { } post) continue;
                    if (!_byHash.TryGetValue(sha, out var set)) _byHash[sha] = set = [];
                    set.Add((record, post));
                }
            }
            catch (JsonException)
            {
                // A Receipt that does not read back records nothing.
            }
        }

        public bool Holds(string sha, Guid record, string current) =>
            _byHash.TryGetValue(sha, out var set) && set.Contains((CanonicalId.FromGuid(record).Value, current));
    }

    private static bool IsStaleUpdate(DirFile file) =>
        file.Status == RefusedStatus && file.Input.Sha is { Length: > 0 } && file.Planned?.Plan is
        { BaseVerdict: ProjectRecordBaseVerdict.Stale, RecordGuid: not null, Export.Base: not null };

    /// <summary>Reads a stale file as unchanged when an applied Proposal already made its edits.</summary>
    private static void MarkAlreadyApplied(string projectPath, BatchPlan plan)
    {
        var stale = plan.Files.Where(IsStaleUpdate).ToList();
        if (stale.Count == 0) return;
        var index = AppliedFiles.Load(projectPath, stale.Select(file => file.Input.Sha!).ToHashSet(StringComparer.Ordinal));
        foreach (var file in stale)
        {
            var record = file.Planned!.Plan;
            if (!index.Holds(file.Input.Sha!, record.RecordGuid!.Value, record.Export!.Base!)) continue;
            file.Status = UnchangedStatus;
            file.Verdict = UnchangedStatus;
            file.Code = null;
            file.Reason = AlreadyAppliedReason;
        }
    }

    private static bool AlreadyApplied(string projectPath, string text, ProjectRecordPlan plan) =>
        plan is { BaseVerdict: ProjectRecordBaseVerdict.Stale, RecordGuid: { } record, Export.Base: { } current } &&
        AppliedFiles.Load(projectPath, new HashSet<string>([Sha(text)], StringComparer.Ordinal)).Holds(Sha(text), record, current);
}
