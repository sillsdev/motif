using System.Text.Json;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Tests.Worker;

// A build discards its grammar facts and ephemeral evidence; tests that inspect them keep a copy.
internal static class RetainedFacts
{
    public static EvidenceBundleChecks Checks(Action<string>? factsIntegrity = null, string? captureDir = null) =>
        Retaining(EvidenceBundleChecks.Create(factsIntegrity), captureDir);

    public static EvidenceBundleChecks Retaining(EvidenceBundleChecks checks, string? captureDir = null) => checks with
    {
        BeforeFactsDiscard = (facts, staging) =>
        {
            var destination = captureDir ?? staging;
            Directory.CreateDirectory(destination);
            File.Copy(facts, Path.Combine(destination, "grammar-facts.sqlite"), overwrite: true);
            if (captureDir is not null)
            {
                var evidence = Path.Combine(staging, "evidence.sqlite");
                if (File.Exists(evidence))
                    File.Copy(evidence, Path.Combine(destination, "evidence.sqlite"), overwrite: true);
            }
        },
    };

    public static ParsimonyJobHandler Handler(MotifDatabase database, BaselineRepository baselines, string projectKey,
        ProjectLocator project, RunnerOptions options, IPanGlossInvoker invoker,
        Action<string>? factsIntegrity = null, string? captureDir = null) =>
        new(database, baselines, projectKey, project, options, invoker,
            Checks(factsIntegrity, captureDir), FileDigestCache.Shared);

    public static ParsimonyCandidateEvidenceBuilder Builder(MotifDatabase database, string projectKey,
        ProjectLocator project, RunnerOptions options, IPanGlossInvoker invoker, ProjectLaneRegistry lanes,
        Action<string>? factsIntegrity = null) =>
        new(database, projectKey, project, options, invoker, lanes, Checks(factsIntegrity), FileDigestCache.Shared);

    public static ParsimonyBundleRecord LoadCaptured(MotifDatabase database, string resultJson, string captureDir)
    {
        using var result = JsonDocument.Parse(resultJson);
        var reportId = result.RootElement.TryGetProperty("reportId", out var single) &&
                single.ValueKind == JsonValueKind.String
            ? single.GetString()!
            : result.RootElement.GetProperty("reportIds")[0].GetString()!;
        var report = new ReportRepository(database).Get(reportId)!;
        var response = JsonSerializer.Deserialize<ParsimonyReportResponse>(report.ReportJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var inputs = response.Inputs;
        return new ParsimonyBundleRecord(inputs.BundleId,
            EvidenceBundlePipeline.TokenJson(inputs.BaselineToken), captureDir,
            Path.Combine(captureDir, "grammar-facts.sqlite"),
            Path.Combine(captureDir, "evidence.sqlite"),
            inputs.ModelFingerprint, inputs.GrammarFacts.SchemaVersion, inputs.GrammarFacts.Sha256,
            inputs.Evidence.SchemaVersion, inputs.Evidence.Sha256, report.CreatedUtc ?? "",
            "", EvidenceBundlePipeline.RemoveDigestPrefix(inputs.BaselineToken.BundleDigest), "",
            "available", null, "", inputs.InputKind, inputs.Candidate);
    }
}

/// <summary>Test-only carrier for captured ephemeral Parsimony artifacts and their metadata.</summary>
public sealed record ParsimonyBundleRecord(
    string BundleId,
    string BaselineTokenJson,
    string EvidenceDirectory,
    string GrammarFactsPath,
    string EvidencePath,
    string ModelFingerprint,
    int GrammarFactsSchemaVersion,
    string GrammarFactsSha256,
    int EvidenceSchemaVersion,
    string EvidenceSha256,
    string CreatedUtc,
    string ProjectKey = "",
    string BaselineDigest = "",
    string MaterialKey = "",
    string State = "available",
    string? UnavailableReason = null,
    string BaselineRootDirectory = "",
    string InputKind = "baseline",
    string? CandidateIdentity = null);
