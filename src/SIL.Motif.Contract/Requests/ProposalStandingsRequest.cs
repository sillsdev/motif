namespace SIL.Motif.Contract.Requests;

/// <summary>Lists every Proposal with its latest Trial's numbers beside today's.</summary>
/// <param name="ProjectPath">The FieldWorks project file.</param>
/// <param name="IncludeSetAside">Whether closed (applied, rejected, superseded, withdrawn) Proposals are listed too.</param>
/// <param name="Status">Lists only Proposals in this stored status (draft, proposed, deferred, applied, rejected, superseded or withdrawn), open or closed.</param>
/// <param name="Applied">Lists only applied Proposals, each with the composers that made its changes and the objects each changed.</param>
/// <param name="Label">Lists only Proposals carrying this Backlog label.</param>
/// <param name="Composer">Lists only applied Proposals one composer verb made changes in (<c>unknown</c> for changes no composer recorded); implies <paramref name="Applied"/>.</param>
public sealed record ProposalStandingsRequest(string ProjectPath, bool IncludeSetAside = false, string? Status = null,
    bool Applied = false, string? Composer = null, string? Label = null);
