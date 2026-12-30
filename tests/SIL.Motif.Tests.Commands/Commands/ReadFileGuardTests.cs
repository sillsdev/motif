using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Records;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An agent's caller-supplied input reads stay inside the project folder, working directory, allowed --out folders, or MOTIF_ALLOWED_READ_ROOTS.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class ReadFileGuardTests : IDisposable
{
    private const string Canary = "SECRET_CANARY_TOKEN_9F2A";

    private readonly string _root = MachineScope.UniqueScratch("motif-read-guard-");
    private readonly string _projectDir;
    private readonly string _projectPath;
    private readonly string _cwd;
    private readonly string _worker;
    private readonly string _extra;
    private readonly string _outside;
    private readonly string _secretFile;
    private readonly string _motifOut;

    public ReadFileGuardTests()
    {
        _projectDir = Path.Combine(_root, "project");
        _projectPath = Path.Combine(_projectDir, "sample.fwdata");
        _cwd = Path.Combine(_root, "cwd");
        _worker = Path.Combine(_root, "worker");
        _extra = Path.Combine(_root, "extra");
        _outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "motif-read-guard-outside-" + Guid.NewGuid().ToString("N"));
        _secretFile = Path.Combine(_outside, "secret.txt");
        _motifOut = MachineScope.Scratch("motif-out", "motif-read-guard-out-" + Guid.NewGuid().ToString("N"));
        foreach (var dir in new[] { _projectDir, _cwd, _worker, _extra, _outside, _motifOut })
            Directory.CreateDirectory(dir);
        File.WriteAllText(_secretFile, Canary);
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _root, _outside, _motifOut })
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private IDisposable PushEnv(string? extraRoots = null) =>
        MotifSettings.Push(
            (MotifSettings.WorkerRoot, _worker),
            (MotifSettings.AllowedReadRoots, extraRoots));

    private static bool TryCreateFileSymlink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { return false; }
    }

    private static bool TryCreateDirSymlink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { return false; }
    }

    public static TheoryData<string> Agents => new() { "mcp", "cli-autonomous" };

    private static Actor AgentActor(string kind) => kind == "mcp" ? TestActors.Mcp : TestActors.Agent;

    [Theory]
    [MemberData(nameof(Agents))]
    public void AllowsProjectCwdWorkerMotifOutAndExtraRoots(string kind)
    {
        using var _ = PushEnv(_extra);
        var actor = AgentActor(kind);
        foreach (var allowed in new[]
        {
            Path.Combine(_projectDir, "a.txt"),
            Path.Combine(_cwd, "b.txt"),
            Path.Combine(_worker, "c.txt"),
            Path.Combine(_motifOut, "d.txt"),
            Path.Combine(_extra, "e.txt"),
        })
        {
            Assert.Null(ReadFileGuard.Check(allowed, _projectPath, actor, _cwd));
        }
    }

    [Theory]
    [MemberData(nameof(Agents))]
    public void RefusesOutsidePathsAndTraversalWithoutLeakingTargetOrContents(string kind)
    {
        using var _ = PushEnv();
        var actor = AgentActor(kind);
        var relative = Path.GetRelativePath(_cwd, _secretFile);
        foreach (var candidate in new[] { _secretFile, relative, Path.Combine(_projectDir, "..", "..", "escape.txt") })
        {
            var refusal = ReadFileGuard.Check(candidate, _projectPath, actor, _cwd, "words_file");
            Assert.NotNull(refusal);
            Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, refusal!.Code);
            Assert.Contains("working directory", refusal.Message, StringComparison.Ordinal);
            Assert.Contains("MOTIF_ALLOWED_READ_ROOTS", refusal.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Canary, refusal.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(_outside, refusal.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TraversalOutOfExtraReadRootIsRefused()
    {
        using var _ = PushEnv(_extra);
        var escape = Path.Combine(_extra, "..", "outside.txt");
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots,
            ReadFileGuard.Check(escape, _projectPath, TestActors.Mcp, _cwd)!.Code);
    }

    [Fact]
    public void PersonActorIsNeverConfined()
    {
        using var _ = PushEnv();
        Assert.Null(ReadFileGuard.Check(_secretFile, _projectPath, TestActors.Person, _cwd));
        Assert.Null(ReadFileGuard.CheckDirectory(_outside, _projectPath, TestActors.Person, _cwd));
        Assert.Null(ReadFileGuard.CheckQueryState("file:" + _secretFile, _projectPath, TestActors.Person, _cwd));
        Assert.Null(ReadFileGuard.CheckWordSource("file:" + _secretFile, _projectPath, TestActors.Person, _cwd));
    }

    [Fact]
    public void SymlinksPointingOutsideAreRefusedForFilesAndDirectories()
    {
        using var _ = PushEnv();
        var fileLink = Path.Combine(_projectDir, "link.txt");
        if (TryCreateFileSymlink(fileLink, _secretFile))
        {
            var refusal = ReadFileGuard.Check(fileLink, _projectPath, TestActors.Mcp, _cwd);
            Assert.NotNull(refusal);
            Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, refusal!.Code);
            Assert.DoesNotContain(_outside, refusal.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Canary, refusal.Message, StringComparison.Ordinal);
        }

        var dirLink = Path.Combine(_projectDir, "dir-link");
        if (TryCreateDirSymlink(dirLink, _outside))
        {
            Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots,
                ReadFileGuard.CheckDirectory(dirLink, _projectPath, TestActors.Mcp, _cwd)!.Code);
        }

        var corpusDir = Path.Combine(_projectDir, "corpus");
        Directory.CreateDirectory(corpusDir);
        var nestedLink = Path.Combine(corpusDir, "escaped.txt");
        if (TryCreateFileSymlink(nestedLink, _secretFile))
        {
            Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots,
                ReadFileGuard.CheckWordSource("corpus:" + corpusDir, _projectPath, TestActors.Mcp, _cwd)!.Code);
        }
    }

    [Fact]
    public void PrefixedQueryStatesAndMultiPathCorpusSourcesAreChecked()
    {
        using var _ = PushEnv();
        var inside = Path.Combine(_projectDir, "words.tsv");
        File.WriteAllText(inside, "hello\t1\n");

        foreach (var state in new[] { "file:" + _secretFile, "approved:" + _secretFile, "export:" + _secretFile })
            Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots,
                ReadFileGuard.CheckQueryState(state, _projectPath, TestActors.Mcp, _cwd)!.Code);

        foreach (var state in new[] { "baseline", "proposal-1", "trial:job-1", "file:" + inside, "approved:" + inside, "export:" + inside })
            Assert.Null(ReadFileGuard.CheckQueryState(state, _projectPath, TestActors.Mcp, _cwd));

        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots,
            ReadFileGuard.CheckWordSource("corpus:" + inside + "," + _secretFile, _projectPath, TestActors.Mcp, _cwd)!.Code);
        Assert.Null(ReadFileGuard.CheckWordSource("corpus:source:my-corpus", _projectPath, TestActors.Mcp, _cwd));
        Assert.Null(ReadFileGuard.CheckWordSource("texts", _projectPath, TestActors.Mcp, _cwd));
        Assert.Null(ReadFileGuard.CheckWordSource("file:" + inside, _projectPath, TestActors.Mcp, _cwd));
    }

    [Fact]
    public void RecordImportReusesAllowedReadRootsIncludingExtraSetting()
    {
        var extraRecord = Path.Combine(_extra, "entry.fw.md");
        File.WriteAllText(extraRecord, "");
        using (PushEnv())
            Assert.NotNull(RecordImportCommand.RefuseOutsideAgentRoots(_projectPath, extraRecord, _cwd));
        using (PushEnv(_extra))
            Assert.Null(RecordImportCommand.RefuseOutsideAgentRoots(_projectPath, extraRecord, _cwd));
    }

    [Fact]
    public void RecordImportRefuseOutsideAgentRootsReturnsRefusalOnInvalidProjectOrWorkingDirectory()
    {
        using var _ = PushEnv();
        var badProject = RecordImportCommand.RefuseOutsideAgentRoots("bad\0project.fwdata", "entry.fw.md", _cwd);
        Assert.NotNull(badProject);
        Assert.Equal(RefusalCodes.RecordImportFileUnreadable, badProject.Code);

        var badCwd = RecordImportCommand.RefuseOutsideAgentRoots(_projectPath, "entry.fw.md", "bad\0cwd");
        Assert.NotNull(badCwd);
        Assert.Equal(RefusalCodes.RecordImportFileUnreadable, badCwd.Code);
    }

    [Fact]
    public void CoverageExplainDispositionActivityAndSourceRefuseWithoutQuotingContents()
    {
        using var _ = PushEnv();
        using var cwdScope = MachineScope.UseCurrentDirectory(_cwd);

        var coverage = CoverageCommands.Measure(
            new CoverageRequest(_projectPath, "1.0", _secretFile, _secretFile, _secretFile),
            TestActors.Mcp,
            _ => throw new InvalidOperationException("Must not read project."));
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, coverage.Refusal!.Code);
        Assert.DoesNotContain(Canary, coverage.Refusal.Message, StringComparison.Ordinal);

        var explainLoad = ExplainQuery.Run(new ExplainRequest(null, Load: _secretFile), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, explainLoad.Refusal!.Code);
        Assert.DoesNotContain(Canary, explainLoad.Refusal.Message, StringComparison.Ordinal);

        var explainBatch = ExplainQuery.Run(new ExplainRequest(_projectPath, Batch: _secretFile, Out: Path.Combine(_motifOut, "out.jsonl")), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, explainBatch.Refusal!.Code);
        Assert.DoesNotContain(Canary, explainBatch.Refusal.Message, StringComparison.Ordinal);

        var disposed = WordTypeDispositionCommands.RecordFromFile(
            new DisposeFromFileRequest(_projectPath, "1.0", _secretFile, DryRun: true), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, disposed.Refusal!.Code);
        Assert.DoesNotContain(Canary, disposed.Refusal.Message, StringComparison.Ordinal);

        var activity = ActivityQuery.Read(new ActivityRequest(_secretFile), actor: TestActors.Mcp, projectPath: _projectPath);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, activity.Refusal!.Code);
        Assert.DoesNotContain(Canary, activity.Refusal.Message, StringComparison.Ordinal);

        var source = ProposalCommands.StageSourceAdd(
            new SourceAddRequest(_projectPath, "sec", "Secret", Kind: "corpus", Path: _secretFile), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, source.Refusal!.Code);
        Assert.DoesNotContain(Canary, source.Refusal.Message, StringComparison.Ordinal);

        var sourceTraversal = ProposalCommands.StageSourceAdd(
            new SourceAddRequest(_projectPath, "sec", "Secret", Kind: "corpus", Path: Path.Combine("..", "..", "..", "outside.tsv")), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, sourceTraversal.Refusal!.Code);

        var transduce = FormsTransduceCommand.Run(
            new FormsTransduceRequest(_projectPath, "a", "b", null, ConverterRules: _secretFile), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, transduce.Refusal!.Code);

        var lexicon = SIL.Motif.Commands.Lexicon.LexiconDocumentImport.Run(
            new LexiconDocumentImportRequest(_projectPath, _secretFile), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, lexicon.Refusal!.Code);

        var guideCheck = GdrQuery.Check(new GdrCheckRequest(_projectPath, Claims: true, Approved: _secretFile), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, guideCheck.Refusal!.Code);

        var trial = ProposalTrialReads.Validate(
            new ProposalTrialRequest(_projectPath, "p1", RefreshReport: true, ExpectLoss: _secretFile), TestActors.Mcp);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, trial!.Code);
    }

    [Fact]
    public void SymlinkedSubdirectoryIsCheckedEvenWhenSearchPatternDoesNotMatchItsName()
    {
        using var _ = PushEnv();
        var logDir = Path.Combine(_projectDir, "logs");
        Directory.CreateDirectory(logDir);
        var linkSubdir = Path.Combine(logDir, "sub");
        if (!TryCreateDirSymlink(linkSubdir, _outside)) return;

        var refusal = ReadFileGuard.CheckDirectory(logDir, _projectPath, TestActors.Mcp, _cwd,
            argument: "log", searchPattern: "calls-*.jsonl");
        Assert.NotNull(refusal);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, refusal!.Code);
        Assert.DoesNotContain(_outside, refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SplitRootedPreservesUnixWindowsDriveUncAndExtendedRoots()
    {
        var (unixRoot, unixSegs) = OutFileGuard.SplitRooted("/a/b/link", '/');
        Assert.Equal("/", unixRoot);
        Assert.Equal(["a", "b", "link"], unixSegs);

        var (winRoot, winSegs) = OutFileGuard.SplitRooted(@"C:\dir\link.txt", '\\');
        Assert.Equal(@"C:\", winRoot);
        Assert.Equal(["dir", "link.txt"], winSegs);

        var (uncRoot, uncSegs) = OutFileGuard.SplitRooted(@"\\server\share\dir\link", '\\');
        Assert.Equal(@"\\server\share\", uncRoot);
        Assert.Equal(["dir", "link"], uncSegs);

        var (extRoot, extSegs) = OutFileGuard.SplitRooted(@"\\?\C:\dir\link", '\\');
        Assert.Equal(@"\\?\C:\", extRoot);
        Assert.Equal(["dir", "link"], extSegs);

        var (extUncRoot, extUncSegs) = OutFileGuard.SplitRooted(@"\\?\UNC\server\share\dir\link", '\\');
        Assert.Equal(@"\\?\UNC\server\share\", extUncRoot);
        Assert.Equal(["dir", "link"], extUncSegs);
    }

    [Fact]
    public void CheckBundleSourcesAllowsInsideFilesAndRefusesOutsideOrRemoteSources()
    {
        using var _ = PushEnv();
        var insideDoc = Path.Combine(_projectDir, "doc.txt");
        File.WriteAllText(insideDoc, "hello");
        SIL.Motif.Host.Corpus.CorpusBundle BundleWith(string source)
        {
            var path = Path.Combine(_projectDir, "bundle-" + Guid.NewGuid().ToString("N") + ".json");
            var json = $$"""
                {
                  "corpusId": "c1",
                  "origin": { "description": "test", "retrievedUtc": "2026-01-01T00:00:00Z" },
                  "tokenisation": { "method": "motif-basic", "version": "1" },
                  "documents": [{ "documentId": "d1", "source": {{System.Text.Json.JsonSerializer.Serialize(source)}} }]
                }
                """;
            File.WriteAllText(path, json);
            return SIL.Motif.Host.Corpus.CorpusBundle.ReadFile(path);
        }

        Assert.Null(ReadFileGuard.CheckBundleSources(BundleWith("doc.txt"), _projectPath, TestActors.Mcp, _cwd));
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots,
            ReadFileGuard.CheckBundleSources(BundleWith(_secretFile), _projectPath, TestActors.Mcp, _cwd)!.Code);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots,
            ReadFileGuard.CheckBundleSources(BundleWith("http://127.0.0.1:9/x"), _projectPath, TestActors.Mcp, _cwd)!.Code);
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots,
            ReadFileGuard.CheckBundleSources(BundleWith("file://" + _secretFile), _projectPath, TestActors.Mcp, _cwd)!.Code);
        Assert.Null(ReadFileGuard.CheckBundleSources(BundleWith(_secretFile), _projectPath, TestActors.Person, _cwd));
    }
}
