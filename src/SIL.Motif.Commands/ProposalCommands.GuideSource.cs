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

/// <summary>What staging a citation decided; <see cref="DraftName"/> is null when the section already cites the source there.</summary>
internal sealed record StagedGuideLink(string Section, string Abbreviation, string Source, string Title, string? DraftName, int Operations,
    string? OperationId = null);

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
    /// Stages the citation line in a section's Discussion: one new last paragraph, <c>Source: &lt;link&gt;, at: &lt;locator&gt;</c>.
    /// The section and the source are read as the Draft will leave the project, so a source staged just before counts.
    /// When the Draft already edits the section's Discussion, the line is added to that edit's text and the new
    /// operation replaces it, as <c>guide edit</c> replaces an earlier edit.
    /// </summary>
    internal static CommandOutcome<StagedGuideLink> StageGuideLink(string projectPath, string section, string source, string? at, string? namedDraft, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StagedGuideLink? staged = null;
        const string field = "CmPossibility.Discussion";
        // An unresolved section replaces nothing, and the step below says why it was refused.
        var resolved = GdrEditCommands.Resolve(projectPath, section, namedDraft);
        CanonicalId? target = resolved.Succeeded ? CanonicalId.Parse(resolved.Value!.Base.Record.Id) : null;
        OperationEnvelope? held = null;
        var alreadyHeld = false;
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = namedDraft ?? PendingChanges.DraftName;
            try
            {
                var projectName = Path.GetFileNameWithoutExtension(projectPath);
                // A section saved since the Baseline is only in the project itself; its id finds the Draft's earlier edit.
                target ??= ProjectReadCache.ReadSaved(project, (_, saved) =>
                    GdrSectionLookup.FindSection(saved, section) is { } live ? CanonicalId.FromGuid(live.Guid) : (CanonicalId?)null);
                var steps = new List<ComposeStep>
                {
                    new(null, "LinkGuideSource", (cache, _) =>
                    {
                        var found = GdrSectionLookup.FindSection(cache, target?.Value ?? section) ??
                            throw new GuideSourceRefusal(RefusalCodes.GdrNotFound, FailureReason.NotFound, $"No Grammar Guide section is named '{section}'.");
                        var chosen = GdrSourceReader.Find(GdrSourceReader.Scan(cache), source, out var ambiguous);
                        if (chosen is null)
                            throw ambiguous
                                ? new GuideSourceRefusal(RefusalCodes.GuideSourceAmbiguous, FailureReason.Refused,
                                    $"Several sources are titled '{source}'. Name one by its id from 'guide source list'.")
                                : new GuideSourceRefusal(RefusalCodes.GuideSourceNotFound, FailureReason.NotFound,
                                    $"No source has the id or title '{source}'. List them with 'guide source list'; a source must be staged first with 'guide source add'.");
                        var abbreviation = GdrSectionSupport.NumberOf(cache, found);
                        var sectionId = CanonicalId.FromGuid(found.Guid);
                        var draft = held is null ? null : TextParagraphsPayload.Parse(OperationSlotRegistry.After(held));
                        var stored = found.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>()
                            .ToDictionary(p => CanonicalId.FromGuid(p.Guid).Value, StringComparer.Ordinal) ?? [];
                        var citations = draft is null ? GdrSourceReader.Citations(cache)
                            : GdrSourceReader.CitationsIn(cache, found.Guid, draft.Order.Select((key, index) =>
                                draft.Changed.FirstOrDefault(change => change.Index == index) is { } change
                                    ? (string.Concat(change.Runs.Select(run => run.Text)), change.Runs.Select(run => run.ObjData).ToArray())
                                    : GdrSourceReader.Line(stored.GetValueOrDefault(key!)?.Contents)));
                        if (citations.Any(c => c.Section == found.Guid && c.Source == chosen.Id &&
                                string.Equals(c.At, at, StringComparison.Ordinal)))
                        {
                            staged = new StagedGuideLink(sectionId.Value, abbreviation, CanonicalId.FromGuid(chosen.Id).Value, chosen.Title, null, 0);
                            // Composing nothing would drop the edit being replaced, so stop before the save.
                            if (held is not null)
                            {
                                alreadyHeld = true;
                                throw new GuideSourceRefusal(RefusalCodes.GuideSourceExists, FailureReason.Refused, "The Draft already cites it.");
                            }
                            return (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>());
                        }
                        var item = cache.ServiceLocator.ObjectRepository.GetObject(chosen.Id);
                        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
                        var runs = new List<TextRun>
                        {
                            new("Source: ", analysis),
                            new(chosen.Title, analysis, ObjData: GdrReader.ItemLinkData(cache, projectName, item)),
                        };
                        if (at is { Length: > 0 }) runs.Add(new TextRun(", at: " + at, analysis));
                        // The Draft's edit is stated against the same starting text, so the line goes on its end.
                        var order = draft?.Order ?? found.DiscussionOA?.ParagraphsOS.OfType<IStTxtPara>()
                            .Select(p => (string?)CanonicalId.FromGuid(p.Guid).Value).ToArray() ?? [];
                        var payload = new TextParagraphsPayload(field, [.. order, null],
                            [.. draft?.Changed ?? [], new TextParagraphChange(order.Count, null, null, runs)], draft?.Removed ?? [],
                            draft?.Expected ?? new Dictionary<string, TextParagraphExpected>(StringComparer.Ordinal));
                        var intent = new SetTextParagraphsIntent(sectionId, payload);
                        staged = new StagedGuideLink(sectionId.Value, abbreviation, CanonicalId.FromGuid(chosen.Id).Value, chosen.Title, "", 1);
                        return (SetTextParagraphsComposer.Authored(intent), SetTextParagraphsComposer.Build(cache, intent));
                    }, ReplacePrevious: (_, operation) =>
                    {
                        if (target is not { } owner || !IsFieldEdit(operation, owner, field)) return false;
                        held = operation;
                        return true;
                    }, Authored: JsonSerializer.SerializeToElement(new { target = target?.Value, field, source, at }), Independent: true),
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
        if (!outcome.Succeeded)
            return alreadyHeld ? CommandOutcome<StagedGuideLink>.Success(staged!) : CommandOutcome<StagedGuideLink>.Refused(outcome.Refusal!);
        var all = outcome.Value!;
        var count = all.Sum(item => item.Operations.Count);
        return CommandOutcome<StagedGuideLink>.Success(staged! with
        {
            DraftName = staged!.DraftName is null ? null : all.LastOrDefault()?.DraftName ?? namedDraft ?? PendingChanges.DraftName,
            Operations = count,
            OperationId = all.SelectMany(item => item.Operations).FirstOrDefault()?.OperationId,
        });
    }

    private sealed class GuideSourceRefusal(string code, FailureReason reason, string message)
        : ProposalRefusalException(code, reason, message, new Dictionary<string, string>());
}
