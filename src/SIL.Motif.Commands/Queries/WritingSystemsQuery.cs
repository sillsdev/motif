using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

public static class WritingSystemsQuery
{
    public static CommandOutcome<WritingSystemsResponse> Query(WritingSystemsRequest request) =>
        ProjectStoreCommand.ReadExisting(request.ProjectPath,
            CommandOutcome<WritingSystemsResponse>.Success(new(false, [])),
            (database, project) =>
        {
            var evidence = new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
            var defaultTag = evidence?.Summary.WritingSystems
                .FirstOrDefault(ws => ws.Kind == WritingSystemKind.Vernacular && ws.IsDefault)?.Id;
            var warning = evidence is null ? null : CorpusWritingSystemWarning.Text(defaultTag,
                evidence.Summary.OtherWritingSystemOccurrencesByTag);
            return CommandOutcome<WritingSystemsResponse>.Success(new(evidence is not null,
                evidence?.Summary.WritingSystems ?? [])
                { Baseline = evidence?.Baseline.Token, Warnings = warning is null ? null : [warning] });
        });
}
