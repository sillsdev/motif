using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using System.Security.Cryptography;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Tests.Host;

/// <summary>
/// Proves <see cref="BaselineScratchFactory"/> opens the <c>.fwdata</c> recorded inside an already-published
/// Baseline directory from a private staging directory that disposal removes, so that directory survives any
/// number of Dry Runs byte-for-byte unchanged, including a Dry Run that adds a writing system.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class BaselineScratchFactoryTests : IDisposable
{
    private readonly string _root =
        MachineScope.Scratch("SIL.Motif.BaselineScratchFactoryTests", Guid.NewGuid().ToString("N"));
    private readonly string _publishedRoot;
    private readonly string _publishedFwDataPath;
    private readonly SeededProject _seed;

    public BaselineScratchFactoryTests(PristineProjectFixture pristine)
    {
        Directory.CreateDirectory(_root);

        var sourceFwDataPath = pristine.CopyProjectFile();
        var sourceProjectFolder = Path.GetDirectoryName(sourceFwDataPath)!;
        var sourceWritingSystemPaths = Directory.GetFiles(
            Path.Combine(sourceProjectFolder, "WritingSystemStore"), "*.ldml");
        _seed = pristine.Seed;

        _publishedRoot = Path.Combine(_root, "published");
        _publishedFwDataPath = PublishedBaselineFixture.PublishAsync(
            sourceFwDataPath, sourceWritingSystemPaths, _publishedRoot).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { Directory.Delete(StagingRoot, recursive: true); }
        catch { /* best-effort: a missing staging root is the expected case */ }
        try { Directory.Delete(_root, recursive: true); }
        catch { /* best-effort: a locked native handle should not fail the test */ }
    }

    [Fact]
    public void OpenSingleUse_PublishedDirectoryIsUnchangedAfterADryRunAndDispose()
    {
        var before = ManifestOf(_publishedRoot);

        var factory = new BaselineScratchFactory();
        using (var scratch = factory.OpenSingleUse(_publishedFwDataPath))
        {
            ProposalDryRunner.Run(scratch, BuildSetGlossProposal("mutated for assertion 1"));
        }

        var after = ManifestOf(_publishedRoot);
        Assert.Equal(before, after);
    }

    [Fact]
    public void OpenSingleUse_StagesPrivately_AndLeavesNoCopyBehindAfterDisposal()
    {
        var siblingsBefore = TopLevelEntries(_root);

        var factory = new BaselineScratchFactory();
        using (var scratch = factory.OpenSingleUse(_publishedFwDataPath))
        {
            // The only public evidence of which Baseline the scratch came from (ADR 0017).
            Assert.Contains(_publishedRoot, scratch.Provenance);
            ProposalDryRunner.Run(scratch, BuildSetGlossProposal("mutated for assertion 2"));
        }

        var siblingsAfter = TopLevelEntries(_root);
        Assert.Equal(siblingsBefore, siblingsAfter);
    }

    [Fact]
    public void OpenSingleUse_TheReturnedScratchIsStillSingleUse()
    {
        var factory = new BaselineScratchFactory();
        using var scratch = factory.OpenSingleUse(_publishedFwDataPath);
        var proposal = BuildSetGlossProposal("first run");

        ProposalDryRunner.Run(scratch, proposal);

        var reuse = Assert.Throws<InvalidOperationException>(() => ProposalDryRunner.Run(scratch, proposal));
        Assert.Contains("single-use", reuse.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OpenSingleUse_TwentyReusesFromOnePublishedBaseline_ProduceIdenticalDigests()
    {
        var proposal = BuildSetGlossProposal("same proposal every time");
        var factory = new BaselineScratchFactory();

        string? firstEffectDigest = null;
        string? firstFootprintDigest = null;

        for (var iteration = 0; iteration < 20; iteration++)
        {
            DryRunModel dryRun;
            using (var scratch = factory.OpenSingleUse(_publishedFwDataPath))
                dryRun = ProposalDryRunner.Run(scratch, proposal);

            firstEffectDigest ??= dryRun.EffectDigest;
            firstFootprintDigest ??= dryRun.Anchor.FootprintDigest;

            Assert.Equal(firstEffectDigest, dryRun.EffectDigest);
            Assert.Equal(firstFootprintDigest, dryRun.Anchor.FootprintDigest);
        }
    }

    [Fact]
    public void OpenSingleUse_TwentyReusesFromOnePublishedBaseline_LeavePublishedDirectoryUnchanged()
    {
        var before = ManifestOf(_publishedRoot);
        var proposal = BuildSetGlossProposal("same proposal every time");
        var factory = new BaselineScratchFactory();

        for (var iteration = 0; iteration < 20; iteration++)
        {
            using var scratch = factory.OpenSingleUse(_publishedFwDataPath);
            ProposalDryRunner.Run(scratch, proposal);
        }

        Assert.Equal(before, ManifestOf(_publishedRoot));
    }

    // Staging sits beside the Baseline root, outside the root a size sweep counts.
    [Fact]
    public void ReadingThePublishedBaselineInPlaceLeavesItsDirectoryUnchanged()
    {
        var before = ManifestOf(_publishedRoot);
        using (new FwDataProjectLoader().LoadScratchCopy(_publishedFwDataPath)) { }

        Assert.Equal(before, ManifestOf(_publishedRoot));
    }

    private string StagingRoot => _root + BaselineScratchFactory.StagingSuffix;

    [Fact]
    public void OpenSingleUse_SaveOnAStagedCacheLeavesThePublishedProjectBytesUntouched()
    {
        var before = ManifestOf(_publishedRoot);
        using (var scratch = new BaselineScratchFactory().OpenSingleUse(_publishedFwDataPath))
        {
            ProposalDryRunner.Run(scratch, BuildSetGlossProposal("saved by a misbehaving caller"));
            new FwDataProjectLoader().SavePrivate(scratch.PeekCache());
        }

        Assert.Equal(before, ManifestOf(_publishedRoot));
    }

    [Fact]
    public void OpenSingleUse_AHardLinkTheFilesystemRefusesIsRefusedWithACodeAndLeavesNothingBehind()
    {
        var factory = new BaselineScratchFactory(null, (_, _) => 18);

        var refusal = Assert.Throws<BaselineStagingException>(() => factory.OpenSingleUse(_publishedFwDataPath));

        Assert.Equal("job.baseline-staging-unavailable", refusal.Code);
        Assert.Equal("18", refusal.Facts["error"]);
        Assert.Contains("hard link", refusal.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(StagingRoot));
    }

    [WindowsOnlyFact]
    public void OpenSingleUse_ABaselineFileBeyondMaxPathStillHardLinks()
    {
        var deepRoot = Path.Combine(_root, "deep", new string('d', 60), new string('e', 60), new string('f', 60), "baselines");
        var deepDirectory = Path.Combine(deepRoot, new string('a', 64));
        Directory.CreateDirectory(deepDirectory);
        var deepFwData = Path.Combine(deepDirectory, Path.GetFileName(_publishedFwDataPath));
        File.Copy(_publishedFwDataPath, deepFwData);
        Assert.True(deepFwData.Length > 260);

        using var scratch = new BaselineScratchFactory().OpenSingleUse(deepFwData);

        Assert.NotNull(scratch.PeekCache());
    }

    [RequiresWindowsFact]
    public void WindowsExtendedPath_PrefixesDrivePathsAndKeepsUncAndExtendedPaths()
    {
        Assert.Equal(@"\\?\C:\a\b.fwdata", BaselineScratchFactory.WindowsExtendedPath(@"C:\a\b.fwdata"));
        Assert.Equal(@"\\?\C:\a\b.fwdata", BaselineScratchFactory.WindowsExtendedPath(@"\\?\C:\a\b.fwdata"));
        Assert.Equal(@"\\?\UNC\host\share\b.fwdata", BaselineScratchFactory.WindowsExtendedPath(@"\\host\share\b.fwdata"));
    }

    [Fact]
    public void OpenSingleUse_TwoDryRunsOpenAtOnceFromOneBaselineAndNeitherWritesIt()
    {
        var before = ManifestOf(_publishedRoot);
        var factory = new BaselineScratchFactory();
        using var first = factory.OpenSingleUse(_publishedFwDataPath);
        using var second = factory.OpenSingleUse(_publishedFwDataPath);

        var one = ProposalDryRunner.Run(first, BuildSetGlossProposal("same"));
        var two = ProposalDryRunner.Run(second, BuildSetGlossProposal("same"));

        Assert.Equal(one.EffectDigest, two.EffectDigest);
        Assert.Equal(before, ManifestOf(_publishedRoot));
    }

    [Fact]
    public void OpenSingleUse_StagesBesideTheBaselineRootAndRemovesAnAbandonedRunFolder()
    {
        var abandoned = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(abandoned);
        File.WriteAllText(Path.Combine(abandoned, "left.fwdata"), "x");
        File.WriteAllText(abandoned + ".owner",
            $"motif-scratch-owner 1\n{Environment.MachineName}\n{int.MaxValue}\n1\ndry-run\nend\n");

        using (new BaselineScratchFactory().OpenSingleUse(_publishedFwDataPath))
        {
            Assert.False(Directory.Exists(abandoned));
            Assert.Single(Directory.GetDirectories(StagingRoot));
            Assert.DoesNotContain(_publishedRoot + Path.DirectorySeparatorChar, StagingRoot + Path.DirectorySeparatorChar,
                StringComparison.Ordinal);
        }

        Assert.False(Directory.Exists(StagingRoot));
    }

    [Fact]
    public void OpenSingleUse_BlankPath_Throws()
    {
        var factory = new BaselineScratchFactory();
        var ex = Assert.Throws<ArgumentException>(() => factory.OpenSingleUse("   "));
        Assert.Equal("publishedFwDataPath", ex.ParamName);
    }

    [Fact]
    public void OpenSingleUse_MissingFile_Throws()
    {
        var factory = new BaselineScratchFactory();
        var missingPath = Path.Combine(_publishedRoot, "does-not-exist.fwdata");
        var ex = Assert.Throws<FileNotFoundException>(() => factory.OpenSingleUse(missingPath));
        Assert.Equal(missingPath, ex.FileName);
    }

    private Proposal BuildSetGlossProposal(string text)
    {
        var afterJson = JsonSerializer.Serialize(new { ws = NewLangProjFixture.AnalysisTag, text });
        using var afterDocument = JsonDocument.Parse(afterJson);

        var operation = new OperationEnvelope(
            operationId: CanonicalId.Mint(),
            kind: LexicalSenseOperationKinds.SetGloss,
            target: CanonicalId.FromGuid(_seed.FirstSenseId),
            after: afterDocument.RootElement.Clone());

        return new Proposal(
            contractVersions: new Dictionary<string, string> { ["lexical"] = "1.0" },
            proposalId: CanonicalId.Mint(),
            requires: null,
            operations: new[] { operation });
    }

    private static string[] TopLevelEntries(string root) =>
        Directory.GetFileSystemEntries(root).Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal)
            .ToArray()!;

    private static string ManifestOf(string root)
    {
        // Directories are listed too: an in-place open must not even create an empty one.
        var directoryLines = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'));
        var fileLines = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => $"{Path.GetRelativePath(root, path).Replace('\\', '/')}:{Sha256Of(path)}");
        return string.Join("\n", directoryLines.Concat(fileLines).OrderBy(line => line, StringComparer.Ordinal));
    }

    private static string Sha256Of(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }
}

/// <summary>Runs only on Windows, where the path-length limit these tests cross exists.</summary>
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute()
    {
        if (!HostPlatform.IsWindows) Skip = "Windows-only: MAX_PATH applies to CreateHardLinkW there.";
    }
}
