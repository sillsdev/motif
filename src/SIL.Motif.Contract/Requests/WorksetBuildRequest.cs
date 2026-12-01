namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Builds the working set one hypothesis is tested on: its cluster, controls, siblings and a sample of words that already
/// parse, capped so a Trial or Assessment stays small. It reads and never writes the project or its Motif store.
/// </summary>
/// <param name="ProjectPath">The known project whose hypothesis ledger and Texts supply the words.</param>
/// <param name="HypothesisId">The hypothesis in the ledger, such as H-3.</param>
/// <param name="Max">The most words in the set, from 1 to 5000; the default is 500. The cluster and controls are never dropped, so they can exceed it, and the response then says so.</param>
/// <param name="Sanity">How many words that already parse to add as a sanity sample, from 0 to 1000; the default is 100.</param>
/// <param name="Seed">The seed that picks the sanity sample; the default is a stable hash of the hypothesis id, so one hypothesis gives one set.</param>
public sealed record WorksetBuildRequest(string ProjectPath, string HypothesisId, int? Max = null, int? Sanity = null,
    long? Seed = null);
