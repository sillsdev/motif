using System.Text;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.TextEditing.Project;

namespace SIL.Motif.Commands.Records;

/// <summary>
/// The <c>record export</c> command: writes the saved project's records as the record files <c>import</c> reads, and
/// counts every value a file leaves out. It never changes the project. The CLI and the MCP tool both call this and return
/// its <see cref="RecordExportResponse"/>.
/// </summary>
public static class RecordExportCommand
{
    private const string DefaultKind = "lexicon/entry";
    private const int ReasonLength = 200;
    private const int NamedTargets = 10;

    /// <summary>Runs the export described by <paramref name="request"/>.</summary>
    public static CommandOutcome<RecordExportResponse> Run(RecordExportRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        Guid? record = null;
        if (request.RecordId is not null)
        {
            if (!Guid.TryParse(request.RecordId, out var parsed))
                return Refused(RefusalCodes.RecordExportInvalidRequest, FailureReason.InvalidArgument,
                    "The record id must be a GUID.");
            record = parsed;
        }
        if (record is not null == request.All)
            return Refused(RefusalCodes.RecordExportInvalidRequest, FailureReason.InvalidArgument,
                "Name one record with --record <guid>, or every record of the kind with --all, not both and not neither.");
        if (string.IsNullOrWhiteSpace(request.OutPath))
            return Refused(RefusalCodes.RecordExportInvalidRequest, FailureReason.InvalidArgument, "An output path is required.");

        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<RecordExportResponse>.Refused(located.Refusal!);
        return ProjectStoreCommand.RunOperation(request.ProjectPath, () =>
            ProjectReadCache.ReadSaved(located.Value!, (_, cache) => Export(cache, request, record, actor)));
    }

    private static CommandOutcome<RecordExportResponse> Export(LcmCache cache, RecordExportRequest request, Guid? record, Actor actor)
    {
        var kindName = request.Kind ?? DefaultKind;
        ProjectRecordSchemaResult? schema = null;
        foreach (var overlay in RecordImportCommand.Overlays)
        {
            var candidate = ProjectRecordSchema.Generate(cache, overlay());
            var found = request.Kind is not null || record is null
                ? candidate.Schema.Kind(kindName)
                : KindOf(cache, candidate, record.Value);
            if (found is null) continue;
            schema = candidate;
            kindName = found.Name;
            break;
        }
        if (schema is null)
            return Refused(RefusalCodes.RecordExportNotFound, FailureReason.NotFound,
                record is null || request.Kind is not null ? "No record kind is named '" + kindName + "'." : "The project has no record of that id that a record kind covers.",
                ("kind", kindName));

        var exporter = new ProjectRecordExporter(cache, schema);
        IReadOnlyList<ProjectRecordExport> exports;
        try
        {
            exports = record is { } guid
                ? [exporter.Export(kindName, guid)]
                : exporter.ExportAll(kindName);
        }
        catch (ArgumentException exception)
        {
            return Refused(RefusalCodes.RecordExportNotFound, FailureReason.NotFound, Clip(exception.Message), ("kind", kindName));
        }
        catch (NotSupportedException exception)
        {
            return Refused(RefusalCodes.RecordExportInvalidRequest, FailureReason.InvalidArgument, Clip(exception.Message), ("kind", kindName));
        }

        var written = exports.Where(export => export.Text is not null).ToList();
        var targets = record is null
            ? written.Select(export => (Export: export, Path: Path.Combine(request.OutPath, export.Guid.ToString("D") + ".md"))).ToList()
            : written.Select(export => (Export: export, Path: request.OutPath)).ToList();
        if (record is null && OutFileGuard.CheckDirectory(request.OutPath, request.ProjectPath, actor) is { } confined)
            return CommandOutcome<RecordExportResponse>.Refused(confined);
        if (BlockedTargets(targets.Select(target => target.Path).ToList(), request.Force, request.ProjectPath, actor) is { } blocked)
            return blocked;
        if (LeftoverBackups(targets.Select(target => target.Path).ToList(), record is null) is { } leftover)
            return leftover;
        IReadOnlyList<string>? leftWarnings = null;
        try
        {
            var (refusal, warnings) = WriteAll(targets.Select(target => (target.Path, target.Export.Text!)).ToList(), request.Force, request.ProjectPath, actor);
            if (refusal is not null) return CommandOutcome<RecordExportResponse>.Refused(refusal);
            leftWarnings = warnings;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return Refused(RefusalCodes.RecordExportOutputUnwritable, FailureReason.InvalidArgument,
                "The record file could not be written: " + exception.GetType().Name + ".",
                ("file", System.IO.Path.GetFileName(request.OutPath)));
        }

        var groups = exports.SelectMany(export => export.Unexported)
            .GroupBy(value => (value.Class, value.Field, Reason: Clip(value.Reason)))
            .OrderBy(group => group.Key.Class, StringComparer.Ordinal).ThenBy(group => group.Key.Field, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Reason, StringComparer.Ordinal)
            .Select(group => new RecordExportUnexported(group.Key.Class, group.Key.Field, group.Key.Reason, group.Count()))
            .ToList();
        return CommandOutcome<RecordExportResponse>.Success(new(kindName, exports.Count, written.Count, exports.Count - written.Count,
            groups.Sum(group => group.Count), groups, request.OutPath,
            "Edit the file, then run import --file to plan it. If the project changes first, export again and redo the edits.",
            leftWarnings is { Count: > 0 } ? leftWarnings : null));
    }

    /// <summary>Asks the guard about every target before any is written, and names each blocking one.</summary>
    private static CommandOutcome<RecordExportResponse>? BlockedTargets(IReadOnlyList<string> paths, bool force, string project, Actor actor)
    {
        var blocked = paths.Select(path => (Path: path, Check: OutFileGuard.PrepareWithCause(path, force, project, actor)))
            .Where(target => target.Check.Refusal is not null).ToList();
        if (blocked.Count == 0) return null;
        var first = blocked[0].Check;
        var existing = blocked.Count(target => target.Check.ExistsWithoutForce);
        var names = blocked.Select(target => System.IO.Path.GetFileName(target.Path)).Take(NamedTargets).ToList();
        var message = first.ExistsWithoutForce && existing == blocked.Count
            ? "A file is already at the output path, so nothing was written. Pass force to replace it."
            : "The guard refuses " + blocked.Count + " of " + paths.Count + " files (" + existing + " exist without force), so nothing was written: " + first.Refusal!.Message;
        return Refused(first.ExistsWithoutForce ? RefusalCodes.RecordExportOutputUnwritable : first.Refusal!.Code,
            first.ExistsWithoutForce ? FailureReason.InvalidArgument : first.Refusal!.Reason, message,
            ("file", names[0]), ("blocked", string.Join(";", names)), ("blockedCount", blocked.Count.ToString()));
    }

    private static readonly Regex BackupName = new(@"^(?<base>.+)\.[0-9a-f]{32}\.bak$", RegexOptions.Compiled);

    /// <summary>The leftover-backup answer while a set-aside original is still beside a target, or null.</summary>
    private static CommandOutcome<RecordExportResponse>? LeftoverBackups(IReadOnlyList<string> paths, bool all)
    {
        var names = new HashSet<string>(paths.Select(path => System.IO.Path.GetFileName(path)), StringComparer.Ordinal);
        var found = new List<string>();
        foreach (var folder in paths.Select(path => System.IO.Path.GetDirectoryName(MachineScope.FullPath(path))!).Distinct())
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.bak"))
            {
                var match = BackupName.Match(System.IO.Path.GetFileName(file));
                if (match.Success && (names.Contains(match.Groups["base"].Value) || all && match.Groups["base"].Value.EndsWith(".md", StringComparison.Ordinal)))
                    found.Add(System.IO.Path.GetFileName(file));
            }
        }
        if (found.Count == 0) return null;
        found.Sort(StringComparer.Ordinal);
        var shown = found.Take(NamedTargets).ToList();
        return Refused(RefusalCodes.RecordExportLeftoverBackup, FailureReason.Refused,
            "An earlier export stopped before it finished and left " + found.Count + " set-aside original file(s) beside the targets, so nothing was written. "
            + "Each '<name>.<id>.bak' holds the file as it was: rename it back to '<name>' if the target is missing or wrong, or delete it if the target is right, then export again.",
            ("file", shown[0]), ("leftover", string.Join(";", shown)), ("leftoverCount", found.Count.ToString()));
    }

    /// <summary>
    /// Writes every file through the one <c>--out</c> write path: temporaries first, then moves. Each file a move replaces is set aside beside
    /// its target and the ledgers are kept, so a move that fails puts every original and ledger back. Once every move has succeeded the export
    /// has succeeded: set-aside files that cannot be deleted are returned as warnings, never undone.
    /// </summary>
    internal static (Refusal? Refusal, IReadOnlyList<string> Warnings) WriteAll(IReadOnlyList<(string Path, string Text)> files, bool force, string project,
        Actor actor, Func<string, string, bool, string, Actor, Refusal?>? commit = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        commit ??= OutFileGuard.Commit;
        var started = new List<(string Full, string Temp)>();
        var moved = new List<string>();
        var setAside = new List<(string Full, string Backup)>();
        var ledgers = new Dictionary<string, byte[]?>();
        try
        {
            foreach (var (path, text) in files)
            {
                var (full, temp, refusal) = OutFileGuard.Begin(path, force, project, actor);
                if (refusal is not null) return (refusal, []);
                started.Add((full, temp));
                File.WriteAllBytes(temp, new UTF8Encoding(false).GetBytes(text));
            }
            foreach (var (full, _) in started)
            {
                var ledger = OutFileGuard.LedgerPath(full);
                if (!ledgers.ContainsKey(ledger)) ledgers[ledger] = File.Exists(ledger) ? File.ReadAllBytes(ledger) : null;
            }
            try
            {
                foreach (var (full, temp) in started)
                {
                    if (File.Exists(full))
                    {
                        var backup = full + "." + Guid.NewGuid().ToString("N") + ".bak";
                        File.Move(full, backup);
                        setAside.Add((full, backup));
                    }
                    if (commit(full, temp, force, project, actor) is { } refusal) return (Undone(refusal, moved, setAside, ledgers), []);
                    moved.Add(full);
                }
            }
            catch (Exception exception)
            {
                var stranded = Restore(moved, setAside, ledgers);
                if (stranded.Count == 0) throw;
                return (Stranded(stranded, exception.GetType().Name + ": " + exception.Message), []);
            }
        }
        finally
        {
            foreach (var (_, temp) in started) OutFileGuard.Abandon(temp);
        }
        var warnings = new List<string>();
        foreach (var (_, backup) in setAside)
        {
            try { File.Delete(backup); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                warnings.Add("The export succeeded, but the set-aside original '" + backup + "' could not be deleted; delete it by hand.");
            }
        }
        return (null, warnings);
    }

    private static Refusal Undone(Refusal refusal, List<string> moved, List<(string Full, string Backup)> setAside, Dictionary<string, byte[]?> ledgers)
    {
        var stranded = Restore(moved, setAside, ledgers);
        return stranded.Count == 0 ? refusal : Stranded(stranded, refusal.Message);
    }

    private static Refusal Stranded(IReadOnlyList<string> stranded, string cause) =>
        new(RefusalCodes.RecordExportOutputUnwritable, FailureReason.InvalidArgument,
            "The export failed (" + Clip(cause) + ") and could not put everything back: " + string.Join(" ", stranded.Take(NamedTargets)),
            new Dictionary<string, string> { ["strandedCount"] = stranded.Count.ToString() });

    /// <summary>Undoes a failed write step by step and returns what it could not put back.</summary>
    private static List<string> Restore(IEnumerable<string> moved, IEnumerable<(string Full, string Backup)> setAside, Dictionary<string, byte[]?> ledgers)
    {
        var stranded = new List<string>();
        foreach (var full in moved)
        {
            try { File.Delete(full); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { stranded.Add("The new file '" + full + "' could not be removed."); }
        }
        foreach (var (full, backup) in setAside)
        {
            try { if (File.Exists(backup)) File.Move(backup, full, overwrite: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { stranded.Add("The original of '" + full + "' is left at '" + backup + "'."); }
        }
        foreach (var (ledger, bytes) in ledgers)
        {
            try
            {
                if (bytes is null) { File.Delete(ledger); continue; }
                var staging = ledger + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { File.WriteAllBytes(staging, bytes); File.Move(staging, ledger, overwrite: true); }
                finally { OutFileGuard.Abandon(staging); }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { stranded.Add("The ledger '" + ledger + "' could not be restored."); }
        }
        return stranded;
    }

    /// <summary>The first schema kind rooted at the object's class, or null if none.</summary>
    private static SIL.TextEditing.Markdown.Records.RecordKind? KindOf(LcmCache cache, ProjectRecordSchemaResult schema, Guid record) =>
        cache.ServiceLocator.ObjectRepository.TryGetObject(record, out var obj)
            ? schema.Schema.Kinds.FirstOrDefault(kind => kind.Roots.Any(root => root.Name == obj.ClassName))
            : null;

    private static string Clip(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= ReasonLength ? line : line[..(ReasonLength - 1)] + "…";
    }

    private static CommandOutcome<RecordExportResponse> Refused(string code, FailureReason reason, string message,
        params (string Name, string Value)[] facts) =>
        CommandOutcome<RecordExportResponse>.Refused(new Refusal(code, reason, message,
            facts.ToDictionary(fact => fact.Name, fact => fact.Value)));
}
