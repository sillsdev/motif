using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Projection;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>One evidence write: the sub-item to remove, the batch to create under a section, or both (a clear that keeps other words).</summary>
/// <param name="Remove">The evidence sub-item to delete, or null.</param>
/// <param name="Create">The new evidence sub-item to write, or null.</param>
internal sealed record EvidenceWrite(Guid? Remove, EvidenceBatchToCreate? Create);

/// <summary>The Draft the evidence operations went into and how many there are.</summary>
internal sealed record StagedEvidence(string DraftName, int Operations);

/// <summary>A new evidence sub-item: its identity, its owning section and its block.</summary>
internal sealed record EvidenceBatchToCreate(CanonicalId Item, Guid Section, GuideEvidenceBlock Block);

public static partial class ProposalCommands
{
    private const string EvidenceDiscussionField = "CmPossibility.Discussion";

    /// <summary>
    /// Stages the evidence writes in one Draft save: for each, the old item removed and the new one created, then its block
    /// written as paragraphs with <c>silfw://</c> links to its words and sections. Returns the Draft name and operation count.
    /// </summary>
    internal static CommandOutcome<StagedEvidence> StageEvidence(string projectPath, IReadOnlyList<EvidenceWrite> writes, string? namedDraft)
    {
        var projectName = Path.GetFileNameWithoutExtension(projectPath);
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var draftName = namedDraft ?? PendingChanges.DraftName;
            try
            {
                var steps = new List<ComposeStep>();
                foreach (var write in writes)
                {
                    if (write.Remove is { } removed)
                        steps.Add(new ComposeStep(null, "DeleteEvidence", (_, _) =>
                            (JsonSerializer.SerializeToElement(new { target = CanonicalId.FromGuid(removed).Value }), new[]
                            {
                                new OperationEnvelope(CanonicalId.Mint(), GuideEvidenceOperationKinds.Delete, target: CanonicalId.FromGuid(removed),
                                    after: JsonSerializer.SerializeToElement(new { })),
                            })));
                    if (write.Create is not { } create) continue;
                    steps.Add(new ComposeStep(null, "CreateEvidence", (cache, _) =>
                    {
                        var languageProject = CanonicalId.FromGuid(cache.LangProject.Guid);
                        var payload = new { parent = CanonicalId.FromGuid(create.Section).Value,
                            name = $"Evidence: {create.Block.Role}, {create.Block.Rows.Count} word(s)",
                            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs) };
                        return (JsonSerializer.SerializeToElement(new { target = create.Item.Value, section = payload.parent }), new[]
                        {
                            new OperationEnvelope(CanonicalId.Mint(), GuideEvidenceOperationKinds.Create, entityId: create.Item, target: languageProject,
                                after: JsonSerializer.SerializeToElement(payload)),
                        });
                    }));
                    steps.Add(new ComposeStep(null, SetTextParagraphsComposer.Name, (cache, _) =>
                    {
                        var intent = new SetTextParagraphsIntent(create.Item, EvidenceParagraphs(cache, projectName, create.Block));
                        return (SetTextParagraphsComposer.Authored(intent), SetTextParagraphsComposer.Build(cache, intent));
                    }));
                }
                steps.Add(new ComposeStep(null, "Validate", (_, _) =>
                    (JsonSerializer.SerializeToElement(new { }), Array.Empty<OperationEnvelope>())));
                if (namedDraft is null) draftName = PendingChanges.EnsurePendingDraft(database, new ProposalRepository(database));
                return ComposeStepsIntoDraft(database, project, draftName, steps);
            }
            catch (Exception exception) when (SqliteConnections.IsBusy(exception))
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(projectPath));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(DraftInvalid(exception.Message, ("draftName", draftName)));
            }
        });
        if (!outcome.Succeeded) return CommandOutcome<StagedEvidence>.Refused(outcome.Refusal!);
        var all = outcome.Value!;
        return CommandOutcome<StagedEvidence>.Success(new StagedEvidence(
            all.LastOrDefault()?.DraftName ?? namedDraft ?? PendingChanges.DraftName, all.Sum(item => item.Operations.Count)));
    }

    // One paragraph per block line; a word and each cited section carry the silfw link FieldWorks stores.
    private static TextParagraphsPayload EvidenceParagraphs(LcmCache cache, string projectName, GuideEvidenceBlock block)
    {
        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var lines = block.Lines();
        var rowAt = 0;
        var changed = new List<TextParagraphChange>();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var runs = new List<TextRun>();
            if (line.StartsWith("word: ", StringComparison.Ordinal) && rowAt < block.Rows.Count)
            {
                var row = block.Rows[rowAt++];
                var form = row.Form.Normalize(System.Text.NormalizationForm.FormC);
                var rest = line[("word: ".Length + form.Length)..];
                runs.Add(new TextRun("word: ", analysis));
                runs.Add(new TextRun(form, vernacular, ObjData: row.WordId is { } word ? GdrReader.WordformLinkData(projectName, word) : null));
                runs.Add(new TextRun(rest, analysis));
            }
            else if (line.StartsWith("guides: ", StringComparison.Ordinal))
            {
                runs.Add(new TextRun("guides: ", analysis));
                for (var g = 0; g < block.Guides.Count; g++)
                {
                    if (g > 0) runs.Add(new TextRun(", ", analysis));
                    var id = CanonicalId.FromGuid(block.Guides[g]).Value;
                    runs.Add(new TextRun(block.Guides[g].ToString("D"), analysis, ObjData: GdrReader.LinkData(projectName, id)));
                }
            }
            else runs.Add(new TextRun(line, analysis));
            changed.Add(new TextParagraphChange(index, null, null, runs));
        }
        return new TextParagraphsPayload(EvidenceDiscussionField, lines.Select(_ => (string?)null).ToArray(), changed, [],
            new Dictionary<string, TextParagraphExpected>(StringComparer.Ordinal));
    }
}
