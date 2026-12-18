using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    /// <summary>
    /// The refusal for an MCP caller touching a Draft or Proposal someone else created, naming the creator; <see langword="null"/>
    /// when the call is the CLI's or the work is the caller's own. A Proposal made before creators were recorded reads as unknown, which is someone else's.
    /// </summary>
    internal static Refusal? RefusalIfNotYours(ProposalRepository repository, CanonicalId proposalId, string name, Actor actor)
    {
        if (actor.McpCaller is null) return null;
        var creator = repository.CreatorOf(proposalId);
        if (actor.MayChange(creator)) return null;
        var who = creator ?? "unknown";
        return new Refusal(RefusalCodes.ProposalNotYours, FailureReason.Refused,
            $"'{name}' was created by {who}, not by this caller. Only its creator may do this over MCP; ask the person to run it from the CLI.",
            Fact(("proposalId", proposalId.Value), ("name", name), ("creator", who)));
    }

    /// <summary>As <see cref="RefusalIfNotYours(ProposalRepository, CanonicalId, string, Actor)"/>, reading the store itself; cheap when the caller is not MCP.</summary>
    internal static Refusal? RefusalIfNotYours(string fwDataPath, string productVersion, CanonicalId proposalId, string name, Actor actor)
    {
        if (actor.McpCaller is null) return null;
        Refusal? found = null;
        var read = ProjectStoreCommand.Run(fwDataPath, productVersion, (database, _) =>
        {
            found = RefusalIfNotYours(new ProposalRepository(database), proposalId, name, actor);
            return CommandOutcome<string>.Success(proposalId.Value);
        });
        return read.Succeeded ? found : read.Refusal;
    }
}
