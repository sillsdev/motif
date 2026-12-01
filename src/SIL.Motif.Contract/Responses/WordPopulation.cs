using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The words one Assess or Trial measured, named so two runs can be compared: what the population is called,
/// how many words it holds, and where those words came from. Assess and Trial both build it here.
/// </summary>
/// <param name="Name">A short label such as <c>all wordforms</c>, <c>default Selection</c> or <c>working set</c>.</param>
/// <param name="Count">The distinct words measured.</param>
/// <param name="Source">Where the words came from, in the words a lane would use to reproduce the population.</param>
public sealed record WordPopulation(string Name, int Count, string Source)
{
    /// <summary>The source text of the project's wordform inventory, which both verbs resolve through one query.</summary>
    public const string WordformInventorySource =
        "the project's wordform inventory (every wordform with a vernacular spelling, not only those in Texts)";

    /// <summary>The refusal text when no default Selection exists, naming the verb that sets one and the alternative flags.</summary>
    /// <param name="alternatives">The flags of the refusing verb that name the words for one run.</param>
    public static string NoDefaultSelectionMessage(string alternatives) =>
        "No default Selection is saved for this project. Save one with `motif selection set-default`, " +
        "or name the words for this run: " + alternatives + ".";

    /// <summary>The population an Assess measured, from the Selection's composed sources.</summary>
    /// <param name="namedSelection">The saved default Selection's name when the run used it, otherwise null.</param>
    /// <param name="count">The distinct words in the composed Selection.</param>
    /// <param name="provenance">One entry per source the composer drew on.</param>
    public static WordPopulation ForAssess(string? namedSelection, int count, IReadOnlyList<SelectionProvenanceEntry> provenance)
    {
        var sources = provenance.Select(entry => entry.Source == "all-wordforms"
            ? WordformInventorySource + $": {entry.Count:N0}"
            : $"{entry.Source}: {entry.Count:N0}").ToArray();
        var name = namedSelection is not null ? "default Selection '" + namedSelection + "'"
            : provenance is [{ Source: "all-wordforms" }] ? "all wordforms"
            : provenance.Count == 1 ? provenance[0].Source.Replace('-', ' ') : "composed Selection";
        return new WordPopulation(name, count, sources.Length == 0 ? "no source" : string.Join("; ", sources));
    }

    /// <summary>The population a Trial measured, from its recorded scope and sample kind.</summary>
    /// <param name="scope">How the Trial's words were chosen.</param>
    /// <param name="workingSet">True when no review word set was added to the caller's words.</param>
    /// <param name="count">The distinct words measured.</param>
    public static WordPopulation ForTrial(TrialWordScope scope, bool workingSet, int count) => scope switch
    {
        TrialWordScope.AllWords => new WordPopulation("all wordforms", count, WordformInventorySource),
        TrialWordScope.DefaultSelection => new WordPopulation("default Selection", count, "the saved default Selection"),
        _ when workingSet => new WordPopulation("working set", count, "the listed or touched words only"),
        _ => new WordPopulation("Trial sample", count,
            "the listed or touched words plus the project's configured review word sets"),
    };
}
