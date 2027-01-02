using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Parsimony;

public sealed class ParsimonySummaryRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(TestTempDirectory.RunRoot, "ParsimonySummary", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // A ruling is matched by finding and evidence digest, so either drifting would bring back settled findings.
    [RealParserTheory]
    [InlineData("synthetic-bantu", 6, "83c04b31ec2a33bf46d592d9f95c71f3e738ca6f9b1f9c1538ff1b16f07fc333")]
    [InlineData("synthetic-turkic", 4, "ab7c620dfb9cabaf7e1d4889944bb776c57d5b615f6471d125a95a52e97109b8")]
    public async Task FindingIdsAndEvidenceDigestsAreThoseStoredReportsUsed(string sample, int findings, string digest)
    {
        var project = Sample(sample);
        var before = Listing(Path.GetDirectoryName(project)!);

        var summary = await Summarize(project, Judgments([]));

        var lines = summary.Checks.SelectMany(check => check.First.Select(item =>
            $"{check.MeasureId}|{item.FindingId}|{item.EvidenceDigest}")).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(findings, lines.Length);
        Assert.Equal(digest, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)))));
        Assert.Equal(ParsimonyWarningLimits.Defaults.Keys, summary.Checks.Select(check => check.MeasureId));
        Assert.Equal(before, Listing(Path.GetDirectoryName(project)!));
    }

    [RealParserFact]
    public async Task AKeepRulingLeavesTheCountAndAProjectLimitDecidesTheWarning()
    {
        var project = Sample("synthetic-turkic");
        var limits = new Dictionary<string, ParsimonyWarningLimit> { ["P-statement-unused"] = new(3) };

        var unruled = Check(await Summarize(project, Judgments([]), limits), "P-statement-unused");
        Assert.Equal((4L, 3L, true), (unruled.Count, unruled.Limit, unruled.OverLimit));
        var digests = unruled.First.Select(item => item.EvidenceDigest).ToArray();

        var kept = Check(await Summarize(project, Judgments(Keep(project, digests)), limits), "P-statement-unused");
        Assert.Equal((0L, false, 4L), (kept.Count, kept.OverLimit, kept.Suppressed));
        Assert.Empty(kept.First);

        var stale = Check(await Summarize(project, Judgments(Keep(project, "sha256:" + new string('1', 64))), limits),
            "P-statement-unused");
        Assert.Equal((4L, 0L), (stale.Count, stale.Suppressed));
        Assert.All(stale.First, item => Assert.Equal("resurfaced", item.State));
    }

    [RealParserFact]
    public async Task AnInconclusiveCheckThatFoundNothingIsNeitherZeroNorWithinItsLimit()
    {
        var summary = await Summarize(Sample("synthetic-turkic"), Judgments([]));

        var check = Check(summary, "P-allo-alternation-family");
        Assert.Equal(ParsimonyMeasureStatus.Inconclusive, check.Status);
        Assert.Null(check.Count);
        Assert.Null(check.OverLimit);
        Assert.False(string.IsNullOrWhiteSpace(check.Detail));
    }

    private static ParsimonyCheckSummary Check(ParsimonySummary summary, string measureId) =>
        summary.Checks.Single(check => check.MeasureId == measureId);

    private static ParsimonySummaryRequest Request(string project, HumanJudgmentLineageProjection judgments,
        IReadOnlyDictionary<string, ParsimonyWarningLimit>? limits = null) => new(project,
        new BaselineToken("sample", "sha256:" + new string('a', 64), "1", "2026-01-01T00:00:00Z",
            "sha256:" + new string('b', 64)), judgments, limits);

    private static async Task<ParsimonySummary> Summarize(string project, HumanJudgmentLineageProjection judgments,
        IReadOnlyDictionary<string, ParsimonyWarningLimit>? limits = null)
    {
        using var invoker = new PanGlossInvoker();
        var result = await ParsimonySummaryRunner.RunAsync(invoker, Request(project, judgments, limits));
        Assert.Null(result.Failure);
        return result.Summary!;
    }

    private static readonly string ProjectId = CanonicalId.FromGuid(Guid.NewGuid()).Value;

    // A keep ruling on every environment and natural class of the project, one for each evidence digest named.
    private static HumanJudgment[] Keep(string project, params string[] evidenceDigests) =>
        XDocument.Load(project).Root!.Elements("rt")
            .Where(item => (string?)item.Attribute("class") is "PhEnvironment" or "PhNCSegments")
            .SelectMany(item => evidenceDigests.Select(evidenceDigest => new HumanJudgment(ProjectId, CanonicalId.FromGuid(Guid.NewGuid()).Value,
                CanonicalId.FromGuid(Guid.NewGuid()).Value, [], new DispositionJudgment(
                    new ObjectJudgmentSubject(new JudgmentObject((string)item.Attribute("class")!,
                        CanonicalId.FromGuid(Guid.Parse((string)item.Attribute("guid")!)).Value)),
                    "P-statement-unused", ParsimonyDispositionKind.Keep,
                    evidenceDigest.StartsWith("sha256:", StringComparison.Ordinal) ? evidenceDigest : "sha256:" + evidenceDigest,
                    MeasureCatalog.Find("P-statement-unused")!.QueryId!, "statement", "Unused statements"), "kept",
                    new JudgmentActor(JudgmentActorKind.Human, "cli:person"))))
            .ToArray();

    private static HumanJudgmentLineageProjection Judgments(IReadOnlyList<HumanJudgment> values) =>
        JudgmentLineageResolver.Resolve(new HumanJudgmentProjectSnapshot(ProjectId,
            HumanJudgmentFieldCapability.Available, "available", values.Select(value => new StoredHumanJudgment(
                value.RevisionId, value, HumanJudgmentCodec.LogicalDigest(value), HumanJudgmentCodec.Format(value).Data,
                HumanJudgmentCodec.VisibleId(value.JudgmentId), "Record", [])).ToArray(), [],
            "sha256:" + new string('a', 64)));

    private static string[] Listing(string folder) => Directory.EnumerateFileSystemEntries(folder, "*",
        SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

    private static string Sample(string id)
    {
        var repository = Path.GetFullPath(Path.Combine(BuildOutput.ProductDirectory, "..", ".."));
        var output = Path.Combine(TestTempDirectory.RunRoot, "ParsimonySamples", Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(Path.Combine(BuildOutput.ProductDirectory,
            HostPlatform.IsWindows ? "SIL.Motif.SampleProjects.exe" : "SIL.Motif.SampleProjects"));
        start.ArgumentList.Add("build");
        start.ArgumentList.Add(Path.Combine(SyntheticSampleInputs.SampleDirectory(repository, id), "sample.json"));
        start.ArgumentList.Add(output);
        var result = ToolProcess.Run(start);
        Assert.True(result.ExitCode == 0, result.Error);
        using var build = JsonDocument.Parse(result.Output);
        return build.RootElement.GetProperty("projectPath").GetString()!;
    }
}
