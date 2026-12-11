using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>
/// The <c>origin</c> column of entries: the applied Proposal, its composer and its applied Receipt time that last changed
/// each entry, joined from the project's Receipts. Created counts as changed, so a new entry names the Proposal that made it.
/// </summary>
internal sealed class EntryOrigins
{
    private readonly Dictionary<Guid, (string ProposalId, string Composer, string AppliedUtc)> _byEntry;

    private EntryOrigins(Dictionary<Guid, (string, string, string)> byEntry) => _byEntry = byEntry;

    /// <summary>The name of the column.</summary>
    internal const string Column = "origin";

    /// <summary>Reads every Receipt of the project and maps each object it changed to the entry that owns it, latest Apply last.</summary>
    internal static CommandOutcome<EntryOrigins> Read(string projectPath, LcmCache cache) =>
        ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<EntryOrigins>.Refused(new Refusal(
                RefusalCodes.QueryStateUnavailable, FailureReason.NotFound,
                "The project has no Motif store, so no applied Receipts can say where entries came from. " +
                "Apply a Proposal to the project first, or leave origin out of --select.")), (database, _) =>
        {
            var composers = ProposalAppliedRecord.ReadComposers(database);
            var applied = ProposalAppliedRecord.ReadAppliedLog(database, composers.ContainsKey);
            var repository = cache.ServiceLocator.ObjectRepository;
            var byEntry = new Dictionary<Guid, (string, string, string)>();
            foreach (var (proposalId, log) in applied.OrderBy(pair => pair.Value.Utc, StringComparer.Ordinal).ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var made = composers[proposalId];
                if (made.Count == 0) made = [new SIL.Motif.Contract.Responses.AppliedComposerView(SIL.Motif.Contract.Model.OperationComposers.Unknown, [], [])];
                foreach (var composer in made)
                    foreach (var objectId in composer.ObjectIds)
                    {
                        if (!CanonicalId.TryParse(objectId, out var id) || !repository.TryGetObject(id.ToGuid(), out var owner)) continue;
                        while (owner is not null and not ILexEntry) owner = owner.Owner;
                        if (owner is ILexEntry entry) byEntry[entry.Guid] = (proposalId, composer.Composer, log.Utc);
                    }
            }
            return CommandOutcome<EntryOrigins>.Success(new EntryOrigins(byEntry));
        });

    /// <summary>The rows with an <c>origin</c> value: one {proposal, composer, applied} object, or none for an entry no applied Proposal touched.</summary>
    internal IEnumerable<SubjectRow> WithColumn(IEnumerable<SubjectRow> rows)
    {
        foreach (var row in rows)
        {
            var found = CanonicalId.TryParse(row.Id.Split('>')[0], out var id) && _byEntry.TryGetValue(id.ToGuid(), out var origin);
            var values = new Dictionary<string, JsonNode?>(row.Values, StringComparer.Ordinal);
            var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            foreach (var (name, _) in row.Values) flats[name] = row.Flat(name);
            if (found)
            {
                var (proposalId, composer, utc) = _byEntry[id.ToGuid()];
                values[Column] = new JsonArray(new JsonObject
                {
                    ["id"] = proposalId, ["name"] = proposalId + " " + composer, ["proposal"] = proposalId,
                    ["composer"] = composer, ["applied"] = utc,
                });
                flats[Column] = [proposalId, composer];
            }
            else
            {
                values[Column] = new JsonArray();
                flats[Column] = [];
            }
            yield return new SubjectRow(row.Id, values, flats);
        }
    }
}
