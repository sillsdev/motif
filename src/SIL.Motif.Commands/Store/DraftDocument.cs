using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Model;

namespace SIL.Motif.Commands.Store;

/// <summary>
/// The rendering and serialisation shape of a Draft's in-progress content (the paired project
/// database's <c>Proposals.DraftJson</c> column): a mutable local draft the CLI builds incrementally
/// across invocations (<c>new -&gt; add-set-gloss -&gt; label -&gt; comment -&gt; finalize</c>). Never
/// synced to another project; cleared by <c>finalize</c>.
/// </summary>
public sealed class DraftDocument : IJsonOnDeserialized
{
    /// <summary>
    /// A stored Draft with no operations is an empty Draft, whatever its <see cref="ContractVersions"/> holds: an older
    /// build left the group of a removed change behind. Applied here, where every read of a Draft passes, so show,
    /// staging and Apply agree. A Draft with operations keeps the strict check.
    /// </summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Operations.Count == 0) ContractVersions.Clear();
    }

    /// <summary>Minted at <c>new</c> time and frozen thereafter (ADR 0012).</summary>
    public string ProposalId { get; set; } = "";

    public Dictionary<string, string> ContractVersions { get; set; } = new();

    public List<string> Requires { get; set; } = new();

    /// <summary>Draft-only review metadata; moves to the manifest at <c>finalize</c>, not the object.</summary>
    public string? Label { get; set; }

    public List<DraftOperation> Operations { get; set; } = new();

    /// <summary>
    /// One entry per Layer-1 composer call that contributed operations to this draft — the composer's
    /// name and its exact authored input, folded into the committed Proposal's <c>extensions</c> at
    /// <c>finalize</c> (ADR 0013 decision 1). Non-hashed: it round-trips as provenance for a reviewer,
    /// never as an input the intent digest depends on.
    /// </summary>
    public List<JsonElement> ComposerProvenance { get; set; } = new();

    /// <summary>
    /// One entry per <c>promote-gloss</c> call that contributed an operation to this draft — the
    /// corpus a promoted value was evidenced by, folded into the committed Proposal's <c>extensions</c>
    /// at <c>finalize</c> (ADR 0023 decision 1). Non-hashed: a licence obligation a promoted stem
    /// carries must survive for a reader, but must never make the same authored content hash
    /// differently depending on which corpus a reviewer cited it against.
    /// </summary>
    public List<JsonElement> PromotionProvenance { get; set; } = new();
}

/// <summary>One authored operation inside a draft.</summary>
public sealed class DraftOperation
{
    public string OperationId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Target { get; set; }

    /// <summary>
    /// The canonical id of a newly proposed entity, for creating operations (e.g.
    /// <c>createLexemeForm</c>). <c>null</c> for operations that do not mint a new entity.
    /// Round-tripped through <c>reopen</c>/<c>finalize</c> so a later operation that <c>target</c>s
    /// this id keeps resolving to "created earlier in this Proposal" — and so the removal
    /// analysis (<see cref="SIL.Motif.Commands.OperationDependencyGraph"/>) can find it.
    /// </summary>
    public string? EntityId { get; set; }

    public DraftPlacement? Placement { get; set; }

    /// <summary>The authored override of the operation's storage identity, preserved across finalize and reopen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StorageIdOverride { get; set; }

    /// <summary>
    /// Explicit intra-Proposal ordering dependencies: operation ids (within this same draft) this
    /// operation requires to have already run. See <see cref="SIL.Motif.Contract.Model.OperationDependency"/>
    /// and the removal/split consequence enumeration this feeds.
    /// </summary>
    public List<string> DependsOn { get; set; } = new();

    /// <summary>
    /// The <c>after</c> payload, one <see cref="JsonElement"/> per property so a boolean or numeric
    /// value round-trips as itself rather than as its stringified text — a composer-produced operation
    /// (e.g. <c>setIsAbstract</c>'s <c>{"value":true}</c>) carries a payload this shape, not only the
    /// string-valued ones the hand-authored CLI verbs build.
    /// </summary>
    public Dictionary<string, JsonElement> After { get; set; } = new();

    /// <summary>Non-semantic metadata carried with the operation across finalize and reopen.</summary>
    public JsonElement? Extensions { get; set; }

    /// <summary>
    /// The operation's contract <c>provenance</c> entries, review metadata outside the intent digest, carried across
    /// finalize and reopen. A <see cref="OperationCitation"/> is one of them.
    /// </summary>
    public List<JsonElement> Provenance { get; set; } = new();

    /// <summary>
    /// Records the source the request that authored this operation cited, or removes the citation when it cited
    /// none: an operation's citation is always the one its latest author supplied.
    /// </summary>
    public void Cite(OperationCitation? citation) =>
        Provenance = OperationCitation.Replace(Provenance, citation).ToList();

    /// <summary>Records the Guide sections the latest author of this operation cited and who that author was.</summary>
    public void CiteGuides(OperationGuideRefs? refs) =>
        Provenance = OperationGuideRefs.Replace(Provenance, refs).ToList();
}

/// <summary>Identity-relative neighbours preserved across Draft serialization and finalization.</summary>
public sealed record DraftPlacement(string? After, string? Before);
