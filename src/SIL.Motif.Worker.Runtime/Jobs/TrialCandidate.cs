using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.DryRun;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// The project a command already built from a Proposal, left in the Trial's own folder so that the runner need not build it
/// again. The manifest is there until a runner takes it; a folder that still has one belongs to a Trial that never ran.
/// </summary>
internal sealed record TrialCandidate(BaselineToken Baseline, string IntentDigest, IReadOnlyList<string> Prerequisites,
    TrialBuild Build, string FileDigest, string PublishedDryRun, IReadOnlyList<JsonElement> EntryMerges)
{
    private const string Manifest = ".motif-candidate.json";

    internal static bool IsUnused(string root) => File.Exists(Path.Combine(root, Manifest));

    /// <summary>The effects that record which entries an entry merge absorbed; the published Dry Run leaves them out.</summary>
    internal static IReadOnlyList<JsonElement> EntryMergesOf(DryRunModel dryRun) => dryRun.ExpectedEffects
        .Where(effect => effect.Recorded is { ValueKind: JsonValueKind.Object } recorded && recorded.TryGetProperty("entry", out _))
        .Select(effect => effect.Recorded!.Value.Clone()).ToArray();

    internal static void Write(string root, BaselineToken baseline, string intentDigest, IReadOnlyList<string> prerequisites,
        TrialBuild build, string projectFile, DryRunModel dryRun)
    {
        var candidate = new TrialCandidate(baseline, intentDigest, prerequisites, build, Digest(projectFile),
            DryRunJobHandler.BuildPublishedDryRunJson(dryRun), EntryMergesOf(dryRun));
        File.WriteAllText(Path.Combine(root, Manifest), JsonSerializer.Serialize(candidate, MotifJson.CreateOptions()));
    }

    /// <summary>
    /// Consumes the manifest and returns the candidate only when its file is provably the one this job would build;
    /// null tells the caller to discard the folder and build.
    /// </summary>
    internal static TrialCandidate? Take(string root, BaselineToken baseline, string intentDigest,
        IEnumerable<string> prerequisites, TrialBuild runner)
    {
        var manifest = Path.Combine(root, Manifest);
        try
        {
            if (!File.Exists(manifest)) return null;
            var candidate = JsonSerializer.Deserialize<TrialCandidate>(File.ReadAllText(manifest), MotifJson.CreateOptions());
            // Deleted first, so a later attempt never trusts a copy this one may have changed.
            File.Delete(manifest);
            return candidate is not null && candidate.Baseline == baseline && candidate.IntentDigest == intentDigest &&
                candidate.Prerequisites.SequenceEqual(prerequisites) && candidate.Build.IsSameMotifAs(runner) &&
                candidate.Build.PanglossVersion == runner.PanglossVersion &&
                TrialScratchPath.ProjectFile(root) is { } file && candidate.FileDigest == Digest(file)
                    ? candidate : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Opens the candidate itself, to read it; it is already built and is not saved again.</summary>
    internal static DryRunScratch Open(string jobId, string baselineFwDataPath)
    {
        var copy = TrialScratchPath.ProjectCopyForJob(jobId) ??
            throw new InvalidOperationException($"Trial {jobId} has no candidate project to open.");
        return DryRunScratch.Adopt(new ScratchCacheFactory().OpenCopy(copy, baselineFwDataPath), $"candidate at {copy}");
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
