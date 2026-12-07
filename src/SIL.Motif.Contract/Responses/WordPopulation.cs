using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The words one Assess or Trial measured, named so two runs can be compared: what the population is called,
/// how many words it holds, and where those words came from. Assess and Trial both build it here.
/// </summary>
/// <param name="Name">A short label such as <c>all wordforms</c>, <c>default Selection</c> or <c>working set</c>.</param>
/// <param name="Count">The distinct words measured; null while a Trial has not yet measured them, never a guess.</param>
/// <param name="Source">Where the words came from, in the words a lane would use to reproduce the population.</param>
public sealed record WordPopulation(string Name, int? Count, string Source)
{
    /// <summary><c>measured</c> once the words were measured, <c>pending</c> while a queued or running Trial has not resolved them.</summary>
    public string State => Count is null ? "pending" : "measured";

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
    /// <param name="excludedTexts">The Texts the saved Selection keeps out, named in the source; null or empty for none.</param>
    public static WordPopulation ForAssess(string? namedSelection, int count, IReadOnlyList<SelectionProvenanceEntry> provenance,
        IReadOnlyList<System.Guid>? excludedTexts = null)
    {
        var sources = provenance.Select(entry => entry.Source == "all-wordforms"
            ? WordformInventorySource + $": {entry.Count:N0}"
            : $"{entry.Source}: {entry.Count:N0}").ToArray();
        var name = namedSelection is not null ? "default Selection '" + namedSelection + "'"
            : provenance is [{ Source: "all-wordforms" }] ? "all wordforms"
            : provenance.Count == 1 ? provenance[0].Source.Replace('-', ' ') : "composed Selection";
        return new WordPopulation(name, count,
            (sources.Length == 0 ? "no source" : string.Join("; ", sources)) + ExcludedPart(excludedTexts));
    }

    /// <summary>The words that name the Texts a Selection keeps out; empty when none are excluded.</summary>
    public static string ExcludedPart(IReadOnlyList<System.Guid>? excludedTexts) =>
        excludedTexts is not { Count: > 0 } ? ""
            : $"; excluding {excludedTexts.Count:N0} " + (excludedTexts.Count == 1 ? "Text" : "Texts") + ": " +
              string.Join(",", excludedTexts.Select(id => id.ToString("D")));

    /// <summary>
    /// The distinct words a finished Trial measured across all its ParseTime Assessments, so review partitions are
    /// covered; null when the Trial has not finished or has no such Assessment.
    /// </summary>
    public static int? MeasuredUnion(bool completed, IEnumerable<IReadOnlyList<string>> selections)
    {
        var parts = selections.ToArray();
        return completed && parts.Length > 0
            ? parts.SelectMany(words => words).Distinct(System.StringComparer.Ordinal).Count() : null;
    }

    /// <summary>The population a Trial measured, from its recorded scope and sample kind.</summary>
    /// <param name="scope">How the Trial's words were chosen.</param>
    /// <param name="workingSet">True when no review word set was added to the caller's words.</param>
    /// <param name="count">The distinct words the Trial's Assessments measured, or null while it has not finished.</param>
    /// <param name="declared">The distinct words the author declared with --expect-loss or --expect-gold-doubled; each is always measured.</param>
    /// <param name="excludedTexts">The Texts the saved default Selection keeps out, named when the scope is the default Selection.</param>
    public static WordPopulation ForTrial(TrialWordScope scope, bool workingSet, int? count, int declared = 0,
        IReadOnlyList<System.Guid>? excludedTexts = null)
    {
        var part = declared > 0 ? $"; declared ({declared:N0}): the words named by --expect-loss and --expect-gold-doubled, always measured" : "";
        return scope switch
        {
            TrialWordScope.AllWords => new WordPopulation("all wordforms", count, WordformInventorySource + part),
            TrialWordScope.DefaultSelection => new WordPopulation(declared > 0 ? $"default Selection + declared ({declared:N0})" : "default Selection", count, "the saved default Selection" + ExcludedPart(excludedTexts) + part),
            _ when workingSet => new WordPopulation("working set", count, "the listed or touched words only" + part),
            _ => new WordPopulation("Trial sample", count,
                "the listed or touched words plus the project's configured review word sets" + part),
        };
    }
}
