using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.TextEditing.Markdown;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    private const string GdrDiscussionFieldName = "CmPossibility.Discussion";

    /// <summary>
    /// Checks the resulting Discussion paragraphs of <paramref name="editedSections"/> for links whose target object
    /// is missing from the Baseline after accounting for creates and deletes in <paramref name="existingOperations"/>.
    /// </summary>
    internal static IReadOnlyList<string> GuideLinkWarningsForEdits(
        string projectPath,
        IReadOnlyList<(GdrShowResponse Shown, GdrMarkdownEdits Edits)> editedSections,
        IReadOnlyList<OperationEnvelope> existingOperations)
    {
        var targets = new List<(string Label, IReadOnlyList<(string? Style, string Text, IEnumerable<string?> ObjData)> Paragraphs)>();
        var hasLinks = false;
        foreach (var (shown, edits) in editedSections)
        {
            if (edits.Paragraphs is null) continue;
            var paragraphs = ReconstructParagraphs(shown, edits.Paragraphs);
            if (!hasLinks) hasLinks = paragraphs.Any(HasObjectLink);
            targets.Add((SectionLabel(shown), paragraphs));
        }
        if (!hasLinks || targets.Count == 0) return [];

        var warnings = ProjectStoreCommand.ReadExisting(projectPath,
            CommandOutcome<List<string>>.Success([]),
            (database, project) =>
            {
                var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                if (baseline is null || !File.Exists(baseline.FwDataPath))
                    return CommandOutcome<List<string>>.Success([]);
                return CommandOutcome<List<string>>.Success(
                    CheckTargetsAgainstOperations(baseline, targets, existingOperations));
            });
        return warnings.Succeeded ? warnings.Value! : [];
    }

    /// <summary>
    /// Checks a finalized Proposal's Grammar Guide edits (and any Baseline Guide links broken by deletions in the same
    /// Proposal) for <see cref="GdrSyncCodes.CitesMissingObject"/> findings.
    /// </summary>
    internal static IReadOnlyList<string> GuideLinkWarningsForProposal(
        MotifDatabase database,
        ProjectLocator project,
        IReadOnlyList<OperationEnvelope> operations)
    {
        var lastDiscussionByTarget = new Dictionary<Guid, (CanonicalId Target, TextParagraphsPayload Payload)>();
        foreach (var operation in operations)
        {
            if (operation.Target is { } target && IsDiscussionEdit(operation, out var payload))
                lastDiscussionByTarget[target.ToGuid()] = (target, payload);
        }
        var hasDelete = operations.Any(IsDeleteOperation);
        if (lastDiscussionByTarget.Count == 0 && !hasDelete) return [];

        var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
        if (baseline is null || !File.Exists(baseline.FwDataPath)) return [];

        if (hasDelete)
            return CheckProposalWithDeletes(baseline, operations, lastDiscussionByTarget.Keys.ToHashSet());

        var created = CreatedGuids(operations);
        var createdLabels = CreatedSectionLabels(operations);
        var found = new List<string>();
        using var reader = BaselineReadCache.Open(baseline.FwDataPath);
        var repository = reader.Cache.ServiceLocator.ObjectRepository;
        foreach (var (target, payload) in lastDiscussionByTarget.Values)
        {
            var shown = GdrReader.Show(reader.Cache, target.Value);
            var label = shown is not null ? SectionLabel(shown)
                : createdLabels.TryGetValue(target.ToGuid(), out var stagedLabel) ? stagedLabel : target.Value;
            var paragraphs = ReconstructParagraphs(shown, payload);
            foreach (var finding in GdrSyncChecker.MissingObjectFindings(label, paragraphs,
                guid => created.Contains(guid) || repository.TryGetObject(guid, out _)))
            {
                found.Add(GdrSyncChecker.FormatMissingObjectWarning(finding));
            }
        }
        return found;
    }

    private static List<string> CheckTargetsAgainstOperations(
        BaselineRecord baseline,
        IReadOnlyList<(string Label, IReadOnlyList<(string? Style, string Text, IEnumerable<string?> ObjData)> Paragraphs)> targets,
        IReadOnlyList<OperationEnvelope> operations)
    {
        var created = CreatedGuids(operations);
        var hasDelete = operations.Any(IsDeleteOperation);
        if (hasDelete)
        {
            try
            {
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                var handler = reader.Cache.ServiceLocator.GetInstance<IActionHandler>();
                using (var unit = new NonUndoableUnitOfWorkHelper(handler))
                {
                    unit.RollBack = false;
                    using var writes = DeferredWrites.Begin(reader.Cache);
                    ApplyToScratch(reader.Cache, operations);
                    writes.Complete();
                }
                var repository = reader.Cache.ServiceLocator.ObjectRepository;
                var results = new List<string>();
                foreach (var (label, paragraphs) in targets)
                {
                    foreach (var finding in GdrSyncChecker.MissingObjectFindings(label, paragraphs,
                        guid => repository.TryGetObject(guid, out _)))
                    {
                        results.Add(GdrSyncChecker.FormatMissingObjectWarning(finding));
                    }
                }
                return results;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fallback when an unrelated Draft operation cannot replay.
                var deleted = DeletedTargetGuids(operations);
                var fallback = CheckTargetsFast(baseline, targets, created, deleted);
                fallback.Add($"Grammar Guide links were checked without replaying deletes (cascaded deletions were not checked): {ex.Message}");
                return fallback;
            }
        }
        return CheckTargetsFast(baseline, targets, created, []);
    }

    private static List<string> CheckTargetsFast(
        BaselineRecord baseline,
        IReadOnlyList<(string Label, IReadOnlyList<(string? Style, string Text, IEnumerable<string?> ObjData)> Paragraphs)> targets,
        HashSet<Guid> created,
        HashSet<Guid> deleted)
    {
        using var reader = BaselineReadCache.Open(baseline.FwDataPath);
        var repository = reader.Cache.ServiceLocator.ObjectRepository;
        var results = new List<string>();
        foreach (var (label, paragraphs) in targets)
        {
            foreach (var finding in GdrSyncChecker.MissingObjectFindings(label, paragraphs,
                guid => !deleted.Contains(guid) && (created.Contains(guid) || repository.TryGetObject(guid, out _))))
            {
                results.Add(GdrSyncChecker.FormatMissingObjectWarning(finding));
            }
        }
        return results;
    }

    private static List<string> CheckProposalWithDeletes(
        BaselineRecord baseline,
        IReadOnlyList<OperationEnvelope> operations,
        HashSet<Guid> editedSectionIds)
    {
        using var reader = BaselineReadCache.Open(baseline.FwDataPath);
        var baseRepo = reader.Cache.ServiceLocator.ObjectRepository;
        var baselineObjectIds = GdrReader.ReadStructure(reader.Cache)
            .SelectMany(record => record.Paragraphs)
            .SelectMany(paragraph => ExtractObjectLinks(paragraph.Contents))
            .Where(guid => baseRepo.TryGetObject(guid, out _))
            .ToHashSet();
        if (editedSectionIds.Count == 0 && baselineObjectIds.Count == 0) return [];

        var handler = reader.Cache.ServiceLocator.GetInstance<IActionHandler>();
        using (var unit = new NonUndoableUnitOfWorkHelper(handler))
        {
            unit.RollBack = false;
            using var writes = DeferredWrites.Begin(reader.Cache);
            ApplyToScratch(reader.Cache, operations);
            writes.Complete();
        }
        var repository = reader.Cache.ServiceLocator.ObjectRepository;
        var results = new List<string>();
        foreach (var record in GdrReader.ReadStructure(reader.Cache))
        {
            var isEdited = editedSectionIds.Contains(record.Guid);
            var paragraphs = record.Paragraphs.Select(p =>
                ((string?)p.StyleName, p.Contents.Text ?? "", ObjDataOf(p.Contents)));
            Func<Guid, bool> exists = isEdited
                ? guid => repository.TryGetObject(guid, out _)
                : guid => !baselineObjectIds.Contains(guid) || repository.TryGetObject(guid, out _);
            foreach (var finding in GdrSyncChecker.MissingObjectFindings(record.Label, paragraphs, exists))
                results.Add(GdrSyncChecker.FormatMissingObjectWarning(finding));
        }
        return results;
    }

    private static string SectionLabel(GdrShowResponse shown) =>
        string.IsNullOrEmpty(shown.Record.Abbreviation) ? shown.Record.Title : shown.Record.Abbreviation;

    private static IEnumerable<string?> ObjDataOf(ITsString contents)
    {
        for (var run = 0; run < contents.RunCount; run++)
            yield return contents.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData);
    }

    private static IEnumerable<Guid> ExtractObjectLinks(ITsString contents)
    {
        foreach (var data in ObjDataOf(contents))
        {
            if (!string.IsNullOrEmpty(data) && DefaultObjectMapper.Instance.Describe(data) is { Guid: { } guid } link &&
                link.Kind != MarkdownObjectKind.Picture)
                yield return guid;
        }
    }

    private static bool HasObjectLink((string? Style, string Text, IEnumerable<string?> ObjData) paragraph) =>
        paragraph.ObjData.Any(data =>
            !string.IsNullOrEmpty(data) && DefaultObjectMapper.Instance.Describe(data) is { Guid: not null } link &&
            link.Kind != MarkdownObjectKind.Picture);

    private static IReadOnlyList<(string? Style, string Text, IEnumerable<string?> ObjData)> ReconstructParagraphs(
        GdrShowResponse? shown, TextParagraphsPayload payload)
    {
        var byKey = shown?.Discussion
            .Where(paragraph => paragraph.Key is not null)
            .ToDictionary(paragraph => paragraph.Key!, paragraph => paragraph, StringComparer.Ordinal)
            ?? new Dictionary<string, GdrParagraph>(StringComparer.Ordinal);
        var changedByIndex = payload.Changed.ToDictionary(change => change.Index);
        var result = new List<(string? Style, string Text, IEnumerable<string?> ObjData)>(payload.Order.Count);
        for (var i = 0; i < payload.Order.Count; i++)
        {
            if (changedByIndex.TryGetValue(i, out var change))
            {
                result.Add((change.Style, string.Concat(change.Runs.Select(run => run.Text)),
                    change.Runs.Select(run => run.ObjData)));
            }
            else if (payload.Order[i] is { } key && byKey.TryGetValue(key, out var existing))
            {
                result.Add((existing.Style, string.Concat(existing.Runs.Select(run => run.Text)),
                    existing.Runs.Select(run => run.ObjData)));
            }
            else
            {
                result.Add((null, "", []));
            }
        }
        return result;
    }

    private static bool IsDiscussionEdit(OperationEnvelope operation, out TextParagraphsPayload payload)
    {
        payload = null!;
        if (operation.Kind != TextParagraphsOperationKinds.Set || operation.After is not { } after)
            return false;
        if (!string.Equals(TextParagraphsPayload.FieldOf(after), GdrDiscussionFieldName, StringComparison.Ordinal))
            return false;
        payload = TextParagraphsPayload.Parse(after);
        return true;
    }

    private static bool IsDeleteOperation(OperationEnvelope operation) =>
        operation.Kind.Contains("/delete", StringComparison.OrdinalIgnoreCase)
        || operation.Kind is AlternateFormRemoveOperationKinds.Remove
            or LexEntryRemoveOperationKinds.Remove
            or LexSenseRemoveOperationKinds.Remove;

    private static HashSet<Guid> CreatedGuids(IReadOnlyList<OperationEnvelope> operations)
    {
        var created = new HashSet<Guid>();
        foreach (var operation in operations)
        {
            if (operation.EntityId is { } entity) created.Add(entity.ToGuid());
            if (operation.StorageIdOverride is { } storageOverride) created.Add(storageOverride.ToGuid());
        }
        return created;
    }

    private static Dictionary<Guid, string> CreatedSectionLabels(IReadOnlyList<OperationEnvelope> operations)
    {
        var labels = new Dictionary<Guid, string>();
        foreach (var operation in operations)
        {
            if (operation.Kind == GdrSectionOperationKinds.Create && operation.EntityId is { } entity &&
                operation.After is { } after && after.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } label)
                labels[entity.ToGuid()] = label;
        }
        return labels;
    }

    private static HashSet<Guid> DeletedTargetGuids(IReadOnlyList<OperationEnvelope> operations)
    {
        var deleted = new HashSet<Guid>();
        foreach (var operation in operations)
        {
            if (!IsDeleteOperation(operation)) continue;
            if (operation.Kind == AlternateFormRemoveOperationKinds.Remove && operation.After is { } formAfter)
            {
                try { deleted.Add(AlternateFormRemovePayload.Parse(formAfter).Form.ToGuid()); }
                catch (Exception) { }
                continue;
            }
            if (operation.Kind == AlternateFormRetirementOperationKinds.DeleteAlternateForm && operation.After is { } deleteFormsAfter)
            {
                try
                {
                    foreach (var form in AlternateFormDeletePayload.Parse(deleteFormsAfter).Forms)
                        deleted.Add(form.ToGuid());
                }
                catch (Exception) { }
                continue;
            }
            if (operation.Target is { } target) deleted.Add(target.ToGuid());
            if (operation.Kind == LexSenseDeleteOperationKinds.DeleteSense && operation.After is { } senseAfter)
            {
                try
                {
                    if (LexSenseDeletePayload.Parse(senseAfter).Msa is { } msa) deleted.Add(msa.ToGuid());
                }
                catch (Exception) { }
            }
            else if (operation.Kind == LexSenseRemoveOperationKinds.Remove && operation.After is { } removeSenseAfter)
            {
                try
                {
                    foreach (var msa in LexSenseRemovePayload.Parse(removeSenseAfter).Msas)
                        deleted.Add(msa.ToGuid());
                }
                catch (Exception) { }
            }
        }
        return deleted;
    }
}
