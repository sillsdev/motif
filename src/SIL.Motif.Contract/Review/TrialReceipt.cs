namespace SIL.Motif.Contract.Review;

/// <summary>
/// What a green Trial held to the author's expectations says about one Proposal revision, one Baseline and one build of
/// the gate. Apply honours it only while all three are still current, as the lane gate's receipt is bound to the live
/// revision and the gate script's sha.
/// </summary>
/// <param name="SchemaVersion">The version of this shape.</param>
/// <param name="ProposalId">The Proposal the Trial measured.</param>
/// <param name="IntentDigest">The Proposal revision the Trial measured and Apply must still find current.</param>
/// <param name="BaselineSemanticDigest">The Baseline the Trial measured and Apply must still find current.</param>
/// <param name="TrialJobId">The Trial whose retained evidence was held to the expectations.</param>
/// <param name="GateCodeDigest">The build of the expectation rules that judged it.</param>
/// <param name="ExpectationsDigest">A digest of the manifests and caps that were held, so a reviewer can tell receipts apart.</param>
/// <param name="State">Always <see cref="ReadingExpectationStates.Green"/>: a receipt is written only for a green Trial.</param>
/// <param name="Measured">The forms the Trial measured.</param>
/// <param name="Doubled">The doubled words the Trial showed, within the caps.</param>
/// <param name="EntryMerged">The Reading copies the Trial dropped because an entry merge only renamed them.</param>
/// <param name="EntryMergedDigest">The sha256 of the remapped file's rows, so a gate can account for every dropped Reading; of no rows when none was dropped.</param>
/// <param name="GateSetsDigest">
/// A digest of the gate the Trial was held to: the declared sets with their roles and words, and the sampled siblings, as
/// resolved when the receipt was written; a receipt whose gate resolves differently now is stale.
/// </param>
/// <param name="Sets">Each declared gold, negative or control set and its state; green, since a receipt is written only for a green Trial.</param>
/// <param name="WaivedLosses">The intended losses that waived a gold word.</param>
/// <param name="WaivedGoldDoubled">The gold words that gained a Reading and were waived, each as the word, a tab and the reason.</param>
/// <param name="ExpectedCapped">The words the Trial declared as expected to stop on a parser budget (work or memory limit); empty when none.</param>
/// <param name="DeclaredSets">The declared gate sets frozen with the Trial, copied from its report inputs: each set's kind, word count and sha256, and one digest over them. Null when the Trial froze no declared gate.</param>
/// <param name="ReceiptDigest">A digest of every other member, so an edited receipt is refused.</param>
public sealed record TrialReceipt(int SchemaVersion, string ProposalId, string IntentDigest, string BaselineSemanticDigest,
    string TrialJobId, string GateCodeDigest, string ExpectationsDigest, string State, long Measured, long Doubled,
    string GateSetsDigest, IReadOnlyList<TrialReceiptSet> Sets, IReadOnlyList<string> WaivedLosses, IReadOnlyList<string> WaivedGoldDoubled, IReadOnlyList<string> ExpectedCapped, DeclaredWordSets? DeclaredSets,
    long EntryMerged, string EntryMergedDigest, string ReceiptDigest)
{
    /// <summary>The current version of this shape; 7 added <see cref="Affected"/> and <see cref="Canary"/>.</summary>
    public const int Version = 7;

    /// <summary>The Motif and PanGloss builds that made the Trial.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialBuild? Build { get; init; }

    /// <summary>
    /// The Affected Set the Trial froze, as <c>trial --json</c> reports it: universe, size, digest, <c>gateWords</c>, the screen
    /// fallbacks and the whole-corpus reason, so a gate reads them from the receipt. Null for a Trial that measured a list of its own.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialAffected? Affected { get; init; }

    /// <summary>The canary the Trial drew from outside its Affected Set: size, seed and method; null when it drew none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SIL.Motif.Contract.Responses.TrialCanary? Canary { get; init; }
}

/// <summary>One declared gate set a receipt vouches for.</summary>
/// <param name="Id">The set's id.</param>
/// <param name="Role">Its declared role.</param>
/// <param name="Words">How many words it names.</param>
/// <param name="State">Its state when the receipt was written.</param>
public sealed record TrialReceiptSet(string Id, string Role, long Words, string State);

/// <summary>Where a receipt was written, reported on the delta that earned it.</summary>
/// <param name="Path">The receipt file.</param>
/// <param name="ReceiptDigest">Its digest, which <c>apply</c> checks.</param>
/// <param name="GateCodeDigest">The gate build it is bound to.</param>
public sealed record TrialReceiptSummary(string Path, string ReceiptDigest, string GateCodeDigest);
