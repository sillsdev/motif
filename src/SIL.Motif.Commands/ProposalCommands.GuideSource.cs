using System.Globalization;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>What staging a source decided.</summary>
internal sealed record StagedGuideSource(string Id, bool ListCreated, bool KindCreated, string DraftName, int Operations);

/// <summary>One row's citation; <see cref="Changed"/> is false when the section already cites the source there.</summary>
internal sealed record StagedGuideLink(int Row, string Section, string Abbreviation, string Source, string Title, string? At, bool Changed);

/// <summary>What staging citations decided; <see cref="DraftName"/> is null when no row added a line.</summary>
internal sealed record StagedGuideLinks(IReadOnlyList<StagedGuideLink> Rows, string? DraftName, int Operations, string? OperationId);

public static partial class ProposalCommands
{
    /// <summary>
    /// Stages one <c>guide/source/create</c> in one Draft save. The step reads the project as the Draft will leave it, so a
    /// source already staged counts as existing and a refusal is raised before anything is saved.
    /// </summary>
    internal static CommandOutcome<StagedGuideSource> StageGuideSource(string projectPath, GuideSourceKind kind, string title,
        IReadOnlyDictionary<string, string> fields, string? namedDraft, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        string? id = null;
        var (listCreated, kindCreated) = (false, false);
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = namedDraft ?? PendingChanges.DraftName;
            try
            {
                var steps = new List<ComposeStep>
                {
                    new(null, "AddGuideSource", (cache, _) =>
                    {
                        if (GdrSourceReader.Scan(cache).FirstOrDefault(source => source.Kind?.Id == kind.Id &&
                                string.Equals(source.Title, title, StringComparison.OrdinalIgnoreCase)) is { } held)
                            throw new GuideSourceRefusal(RefusalCodes.GuideSourceExists, FailureReason.Refused,
                                $"The {kind.Label} list already holds '{title}' ({CanonicalId.FromGuid(held.Id).Value}); cite that source with 'guide source link'.");
                        var list = GdrSectionSupport.FindSourcesList(cache);
                        listCreated = list is null;
                        kindCreated = list is null || !list.PossibilitiesOS.Any(item => GdrSectionSupport.HasName(item.Name, kind.Label));
                        var now = DateTimeOffset.UtcNow;
                        var block = new GuideSourceBlock(IssueAuthor.From(actor, null).By,
                            actor.IsAgent ? GuidePatternBlock.AgentClass : GuidePatternBlock.PersonClass,
                            new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero), fields);
                        var entity = CanonicalId.Mint();
                        id = entity.Value;
                        var payload = new
                        {
                            kind = kind.Id, kindEntity = CanonicalId.Mint().Value, listEntity = CanonicalId.Mint().Value, title,
                            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs), lines = block.Lines(),
                        };
                        return (JsonSerializer.SerializeToElement(new { target = entity.Value, kind = kind.Id, title }), new[]
                        {
                            new OperationEnvelope(CanonicalId.Mint(), GuideSourceOperationKinds.Create, entityId: entity,
                                target: CanonicalId.FromGuid(cache.LangProject.Guid), after: JsonSerializer.SerializeToElement(payload)),
                        });
                    }),
                    new(null, "Validate", (_, _) => (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>())),
                };
                if (namedDraft is null) draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), actor);
                return ComposeStepsIntoDraft(database, project, draftName, steps, actor);
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(DraftInvalidFrom(exception, ("draftName", draftName)));
            }
        });
        if (!outcome.Succeeded) return CommandOutcome<StagedGuideSource>.Refused(outcome.Refusal!);
        var all = outcome.Value!;
        return CommandOutcome<StagedGuideSource>.Success(new StagedGuideSource(id ?? "", listCreated, kindCreated,
            all.LastOrDefault()?.DraftName ?? namedDraft ?? PendingChanges.DraftName, all.Sum(item => item.Operations.Count)));
    }

    /// <summary>
    /// Stages one citation line per row in its section's Discussion, a new last paragraph
    /// <c>Source: &lt;link&gt;, at: &lt;locator&gt;</c>, in one Draft save: all the rows or none.
    /// Sections and sources are read as the Draft will leave the project, so a source staged just before counts.
    /// When the Draft already edits a section's Discussion, its lines are added to that edit's text and the new
    /// operation replaces it, as <c>guide edit</c> replaces an earlier edit.
    /// </summary>
    /// <param name="projectPath">The recorded project path.</param>
    /// <param name="rows">The citations, in the order their lines are added.</param>
    /// <param name="namedDraft">The Draft to stage into; null for the pending changes.</param>
    /// <param name="actor">Who is staging.</param>
    /// <param name="numbered">Whether a refusal names the row's line, as a batch file's refusal does.</param>
    /// <param name="bad">A later line already known to be unusable; an earlier line's refusal is named before it, and nothing is staged.</param>
    internal static CommandOutcome<StagedGuideLinks> StageGuideLinks(string projectPath, IReadOnlyList<GuideSourceLinkRow> rows,
        string? namedDraft, Actor actor, bool numbered, (int Row, Refusal Refusal)? bad = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        const string field = "CmPossibility.Discussion";
        var staged = new SortedDictionary<int, StagedGuideLink>();
        var failures = new SortedDictionary<int, Refusal>();
        if (bad is { } known) failures[known.Row] = known.Refusal;
        var nothingNew = false;
        // An unresolved section replaces nothing, and its step says why it was refused.
        var targets = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
        var sections = rows.Select(row => row.Section).Distinct(StringComparer.Ordinal).ToArray();
        // One section can often be answered from its kept reading, which costs no load of the Baseline.
        if (sections.Length == 1)
        {
            var one = GdrEditCommands.Resolve(projectPath, sections[0], namedDraft);
            if (one.Succeeded) targets[sections[0]] = CanonicalId.Parse(one.Value!.Base.Record.Id);
        }
        else if (Queries.GdrQuery.ResolveBatchSections(projectPath, sections, namedDraft) is { Succeeded: true } resolved)
            foreach (var (id, section) in resolved.Value!.Found) targets[id] = CanonicalId.Parse(section.Base.Record.Id);
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = namedDraft ?? PendingChanges.DraftName;
            try
            {
                var projectName = Path.GetFileNameWithoutExtension(projectPath);
                // A section saved since the Baseline is only in the project itself; its id finds the Draft's earlier edit.
                var unresolved = rows.Select(row => row.Section).Where(id => !targets.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray();
                if (unresolved.Length > 0)
                    ProjectReadCache.ReadSaved(project, (_, saved) =>
                    {
                        foreach (var id in unresolved)
                        {
                            try
                            {
                                if (GdrSectionLookup.FindSection(saved, id) is { } live) targets[id] = CanonicalId.FromGuid(live.Guid);
                            }
                            catch (GdrRefusalException) { }
                        }
                        return true;
                    });
                var steps = new List<ComposeStep>();
                IReadOnlyList<GdrSource>? sources = null;
                foreach (var group in rows.GroupBy(row => targets.TryGetValue(row.Section, out var id) ? id.Value : row.Section, StringComparer.Ordinal))
                {
                    var members = group.ToArray();
                    CanonicalId? target = targets.TryGetValue(members[0].Section, out var known) ? known : null;
                    OperationEnvelope? held = null;
                    steps.Add(new ComposeStep(null, "LinkGuideSource", (cache, _) =>
                    {
                        var nothing = JsonSerializer.SerializeToElement(new { });
                        ICmPossibility? found;
                        Refusal? sectionRefusal = null;
                        try { found = GdrSectionLookup.FindSection(cache, target?.Value ?? members[0].Section); }
                        catch (GdrRefusalException refused)
                        {
                            found = null;
                            sectionRefusal = refused.Refusal;
                        }
                        if (found is null)
                        {
                            foreach (var row in members)
                                failures[row.Row] = sectionRefusal ?? new Refusal(RefusalCodes.GdrNotFound, FailureReason.NotFound,
                                    $"No Grammar Guide section is named '{row.Section}'.");
                            return (nothing, Array.Empty<OperationEnvelope>());
                        }
                        var abbreviation = GdrSectionSupport.NumberOf(cache, found);
                        var sectionId = CanonicalId.FromGuid(found.Guid);
                        var draft = held is null ? null : TextParagraphsPayload.Parse(OperationSlotRegistry.After(held));
                        var stored = found.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>()
                            .ToDictionary(p => CanonicalId.FromGuid(p.Guid).Value, StringComparer.Ordinal) ?? [];
                        // Only this section's lines: reading every citation again for each section grows with the whole Guide.
                        var lines = draft is null
                            ? found.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>().Select(p => GdrSourceReader.Line(p.Contents)) ?? []
                            : draft.Order.Select((key, index) => draft.Changed.FirstOrDefault(change => change.Index == index) is { } change
                                ? (string.Concat(change.Runs.Select(run => run.Text)), change.Runs.Select(run => run.ObjData).ToArray())
                                : GdrSourceReader.Line(stored.GetValueOrDefault(key!)?.Contents));
                        var cited = GdrSourceReader.CitationsIn(cache, found.Guid, lines).Select(c => (c.Source, c.At)).ToHashSet();
                        // The Draft's edit is stated against the same starting text, so each line goes on its end.
                        var order = (draft?.Order ?? found.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>()
                            .Select(p => (string?)CanonicalId.FromGuid(p.Guid).Value).ToArray() ?? []).ToList();
                        var changed = (draft?.Changed ?? []).ToList();
                        sources ??= GdrSourceReader.Scan(cache);
                        var added = 0;
                        foreach (var row in members)
                        {
                            var chosen = GdrSourceReader.Find(sources, row.Source, out var ambiguous);
                            if (chosen is null)
                            {
                                failures[row.Row] = ambiguous
                                    ? new Refusal(RefusalCodes.GuideSourceAmbiguous, FailureReason.Refused,
                                        $"Several sources are titled '{row.Source}'. Name one by its id from 'guide source list'.")
                                    : new Refusal(RefusalCodes.GuideSourceNotFound, FailureReason.NotFound,
                                        $"No source has the id or title '{row.Source}'. List them with 'guide source list'; a source must be staged first with 'guide source add'.");
                                continue;
                            }
                            var isNew = cited.Add((chosen.Id, row.At));
                            staged[row.Row] = new StagedGuideLink(row.Row, sectionId.Value, abbreviation,
                                CanonicalId.FromGuid(chosen.Id).Value, chosen.Title, row.At, isNew);
                            if (!isNew) continue;
                            var item = cache.ServiceLocator.ObjectRepository.GetObject(chosen.Id);
                            var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
                            var runs = new List<TextRun>
                            {
                                new("Source: ", analysis),
                                new(chosen.Title, analysis, ObjData: GdrReader.ItemLinkData(cache, projectName, item)),
                            };
                            if (row.At is { Length: > 0 }) runs.Add(new TextRun(", at: " + row.At, analysis));
                            changed.Add(new TextParagraphChange(order.Count, null, null, runs));
                            order.Add(null);
                            added++;
                        }
                        // Composing nothing would drop the edit being replaced, so it goes back as it was.
                        if (added == 0) return (nothing, held is null ? Array.Empty<OperationEnvelope>() : [held]);
                        var payload = new TextParagraphsPayload(field, order, changed, draft?.Removed ?? [],
                            draft?.Expected ?? new Dictionary<string, TextParagraphExpected>(StringComparer.Ordinal));
                        var intent = new SetTextParagraphsIntent(sectionId, payload);
                        return (SetTextParagraphsComposer.Authored(intent), SetTextParagraphsComposer.Build(cache, intent));
                    }, ReplacePrevious: (_, operation) =>
                    {
                        if (target is not { } owner || !IsFieldEdit(operation, owner, field)) return false;
                        held = operation;
                        return true;
                    }, Authored: JsonSerializer.SerializeToElement(new
                    {
                        target = target?.Value, field, links = members.Select(row => new { source = row.Source, at = row.At }),
                    }), Independent: true));
                }
                // Refusals are collected so the earliest line is named, and a call with nothing new saves nothing.
                steps.Add(new ComposeStep(null, "Validate", (_, _) =>
                {
                    if (failures.Count > 0)
                    {
                        var (row, refusal) = failures.First();
                        throw numbered
                            ? new GuideSourceRefusal(refusal.Code, refusal.Reason, $"Line {row}: {refusal.Message} Nothing was staged.",
                                new Dictionary<string, string> { ["row"] = row.ToString(CultureInfo.InvariantCulture) })
                            : new GuideSourceRefusal(refusal.Code, refusal.Reason, refusal.Message);
                    }
                    if (staged.Values.All(link => !link.Changed))
                    {
                        nothingNew = true;
                        throw new GuideSourceRefusal(RefusalCodes.GuideSourceExists, FailureReason.Refused, "The Draft already cites it.");
                    }
                    return (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>());
                }));
                if (namedDraft is null) draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database), actor);
                return ComposeStepsIntoDraft(database, project, draftName, steps, actor);
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(DraftInvalidFrom(exception, ("draftName", draftName)));
            }
        });
        if (nothingNew)
            return CommandOutcome<StagedGuideLinks>.Success(new StagedGuideLinks(staged.Values.ToArray(), null, 0, null));
        if (!outcome.Succeeded) return CommandOutcome<StagedGuideLinks>.Refused(outcome.Refusal!);
        var all = outcome.Value!;
        return CommandOutcome<StagedGuideLinks>.Success(new StagedGuideLinks(staged.Values.ToArray(),
            all.LastOrDefault()?.DraftName ?? namedDraft ?? PendingChanges.DraftName,
            // An edit kept as it was is composed again, but its section was not written by this call.
            staged.Values.Where(link => link.Changed).Select(link => link.Section).Distinct(StringComparer.Ordinal).Count(),
            all.SelectMany(item => item.Operations).FirstOrDefault()?.OperationId));
    }

    private sealed class GuideSourceRefusal(string code, FailureReason reason, string message,
        IReadOnlyDictionary<string, string>? facts = null)
        : ProposalRefusalException(code, reason, message, facts ?? new Dictionary<string, string>());
}
