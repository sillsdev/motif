using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>Reads the forms the current Baseline's own parse used, for the Dry Run checks that need them.</summary>
internal static class BaselineParseUseReader
{
    /// <summary>
    /// The parse of the project's current Baseline when the Dry Run runs against it; otherwise a plain reason there is none.
    /// </summary>
    internal static BaselineParseUse Read(MotifDatabase database, BaselineRepository baselines, string workspaceKey, string fwDataPath)
    {
        var current = baselines.GetCurrent(workspaceKey);
        if (current is null || !string.Equals(current.FwDataPath, fwDataPath, StringComparison.Ordinal))
            return BaselineParseUse.None("This Dry Run does not run against the project's current Baseline, so there is no Baseline parse to read.");
        var tokenJson = JsonSerializer.Serialize(current.Token, MotifJson.CreateOptions());
        var assessment = new AssessmentRepository(database).ReadLatestBaselineAssessment(AssessmentKind.ParseTime.ToStoredKind(), tokenJson);
        if (assessment?.Words is not { Count: > 0 } words)
            return BaselineParseUse.None("The project has no Baseline parse yet (no words parsed against the current Baseline); run a Parse of the Default Selection first.");
        return From(words);
    }

    /// <summary>The form ids of each reading of each parsed word; a word with no stored morphology is left out.</summary>
    internal static BaselineParseUse From(IEnumerable<AssessedWord> words)
    {
        var all = words.ToArray();
        var usable = all.Where(word => word.Morphology is not null).ToArray();
        if (usable.Length == 0)
            return BaselineParseUse.None("None of the Baseline's measured words carries stored readings; run a Parse of the Default Selection again.");
        return BaselineParseUse.Of([.. usable.Select(word => new BaselineParsedWord(word.Word,
            [.. word.Morphology!.Analyses.Select(analysis => new BaselineParsedReading(
                [.. analysis.Morphs.Select(morph => Id(morph.Form)).OfType<CanonicalId>()]))]))], all.Length - usable.Length);
    }

    private static CanonicalId? Id(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (CanonicalId.TryParse(text, out var id)) return id;
        return Guid.TryParse(text, out var guid) ? CanonicalId.FromGuid(guid) : null;
    }
}
