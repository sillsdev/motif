using System.Text.Json;
using ModelContextProtocol.Protocol;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

/// <summary>Security tests for issue #1973: MCP file reads are confined to allowed roots and never quote refused file contents.</summary>
[Trait("MotifTestLevel", "Unit")]
public sealed class McpReadConfinementTests : IDisposable
{
    private const string Canary = "MCP_SECRET_CANARY_4E8B";

    private readonly string _root = MachineScope.UniqueScratch("motif-mcp-read-confine-");
    private readonly string _projectDir;
    private readonly string _projectPath;
    private readonly string _cwd;
    private readonly string _worker;
    private readonly string _extra;
    private readonly string _outside;
    private readonly string _secretFile;
    private readonly string _secretJsonl;
    private readonly string _secretLog;
    private readonly IReadOnlyList<ExposedTool> _tools = MotifMcpServer.Expose(ToolProfile.Load("full"));

    public McpReadConfinementTests()
    {
        _projectDir = Path.Combine(_root, "project");
        _projectPath = Path.Combine(_projectDir, "p.fwdata");
        _cwd = Path.Combine(_root, "cwd");
        _worker = Path.Combine(_root, "worker");
        _extra = Path.Combine(_root, "extra");
        _outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "motif-mcp-read-outside-" + Guid.NewGuid().ToString("N"));
        _secretFile = Path.Combine(_outside, "secret.txt");
        _secretJsonl = Path.Combine(_outside, "secret.jsonl");
        _secretLog = Path.Combine(_outside, "calls-2026-01-01.jsonl");
        foreach (var dir in new[] { _projectDir, _cwd, _worker, _extra, _outside })
            Directory.CreateDirectory(dir);
        File.WriteAllText(_projectPath, "<fw/>");
        File.WriteAllText(_secretFile, Canary + "\t1\n");
        File.WriteAllText(_secretJsonl, "{\"bad\":\"" + Canary + "\"");
        File.WriteAllText(_secretLog, "{\"tool\":\"" + Canary + "\",\"outcome\":\"ok\"}\n");
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _root, _outside })
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private ServerContext Context() =>
        new(_projectPath, "1.0", new NoRunnerLauncher(new JobRunnerLaunchOptions(_worker, null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null);

    private IDisposable ScopedEnv(string? extraRoots = null) =>
        new CompositeScope(
            MotifSettings.Push(
                (MotifSettings.WorkerRoot, _worker),
                (MotifSettings.AllowedReadRoots, extraRoots)),
            MachineScope.UseCurrentDirectory(_cwd));

    private sealed class CompositeScope(params IDisposable[] items) : IDisposable
    {
        public void Dispose()
        {
            for (var i = items.Length - 1; i >= 0; i--) items[i].Dispose();
        }
    }

    private async Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?> args)
    {
        var known = new Dictionary<string, JsonElement>();
        foreach (var (key, value) in args) known[key] = JsonSerializer.SerializeToElement(value);
        return await MotifMcpServer.CallAsync(Context(), _tools, tool, known, CancellationToken.None);
    }

    private static void AssertConfined(CallToolResult result, string? secretPath = null)
    {
        Assert.True(result.IsError);
        var code = result.StructuredContent!.Value.GetProperty("code").GetString();
        Assert.Equal(RefusalCodes.ReadInputOutsideAllowedRoots, code);
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.DoesNotContain(Canary, text, StringComparison.Ordinal);
        if (secretPath is not null)
            Assert.DoesNotContain(Path.GetDirectoryName(secretPath)!, text, StringComparison.Ordinal);
    }

    private static bool TryCreateSymlink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { return false; }
    }

    [Fact]
    public async Task QueryRefusesOutsideInAtVsSegmentsAndExpectFiles()
    {
        using var _ = ScopedEnv();
        KnownProjectTestSetup.AssignUniqueTag(_worker, _projectPath, "readconf");
        var relative = Path.GetRelativePath(_cwd, _secretFile);

        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "file:" + _secretFile }), _secretFile);
        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "file:" + relative }), _secretFile);
        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "corpus:" + _secretFile }), _secretFile);
        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "texts", ["at"] = "file:" + _secretFile }), _secretFile);
        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "texts", ["at"] = "baseline", ["vs"] = "export:" + _secretFile }), _secretFile);
        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "texts", ["at"] = "baseline", ["vs"] = "approved:" + _secretJsonl }), _secretJsonl);
        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "texts", ["pair"] = "suffix", ["segments"] = _secretFile }), _secretFile);
        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "texts", ["at"] = "baseline", ["vs"] = "baseline", ["expect_loss"] = _secretFile }), _secretFile);

        var link = Path.Combine(_projectDir, "secret-link.txt");
        if (TryCreateSymlink(link, _secretFile))
            AssertConfined(await CallAsync("motif_query", new()
                { ["project"] = _projectPath, ["from"] = "words", ["in"] = "file:" + link }), _secretFile);

        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["query"] = new { version = "motif.query.v2", from = "forms", where = new { field = "kind", op = "eq", value = "suffix" }, group = new[] { "morph-type" }, at = "file:" + _secretFile } }), _secretFile);

        AssertConfined(await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "entries", ["at"] = "file:" + _secretFile, ["batch"] = new[] { new { select = "id" } } }), _secretFile);
    }

    [Fact]
    public async Task AllReportedFileReadingToolsRefuseOutsidePathsAndSymlinksWithoutQuotingContents()
    {
        using var _ = ScopedEnv();
        KnownProjectTestSetup.AssignUniqueTag(_worker, _projectPath, "readconf");
        var relative = Path.GetRelativePath(_cwd, _secretFile);
        var link = Path.Combine(_cwd, "link.txt");
        var hasLink = TryCreateSymlink(link, _secretFile);

        foreach (var path in hasLink ? new[] { _secretFile, relative, link } : new[] { _secretFile, relative })
        {
            AssertConfined(await CallAsync("motif_assess", new()
                { ["project"] = _projectPath, ["words_file"] = path }), _secretFile);
            AssertConfined(await CallAsync("motif_wordform_dispose_from_file", new()
                { ["project"] = _projectPath, ["file_path"] = path }), _secretFile);
            AssertConfined(await CallAsync("motif_explain", new()
                { ["project"] = _projectPath, ["load"] = path }), _secretFile);
            AssertConfined(await CallAsync("motif_explain", new()
                { ["project"] = _projectPath, ["batch"] = path, ["out"] = Path.Combine(_worker, "out.jsonl") }), _secretFile);
            AssertConfined(await CallAsync("motif_source_add", new()
                { ["project"] = _projectPath, ["id"] = "sec", ["name"] = "Secret", ["kind"] = "corpus", ["path"] = path }), _secretFile);
        }

        AssertConfined(await CallAsync("motif_coverage", new()
            { ["project"] = _projectPath, ["ledger_path"] = _secretFile, ["sidecar_path"] = _secretJsonl, ["frequency_path"] = _secretFile }), _secretFile);
        AssertConfined(await CallAsync("motif_coverage", new()
            { ["project"] = _projectPath, ["ledger_path"] = Path.Combine(_projectDir, "l.tsv"), ["sidecar_path"] = _secretJsonl, ["frequency_path"] = Path.Combine(_projectDir, "f.tsv") }), _secretJsonl);
        AssertConfined(await CallAsync("motif_coverage", new()
            { ["project"] = _projectPath, ["ledger_path"] = Path.Combine(_projectDir, "l.tsv"), ["sidecar_path"] = Path.Combine(_projectDir, "s.json"), ["frequency_path"] = Path.Combine(_projectDir, "f.tsv"), ["audit_directory"] = _outside }), _secretFile);
        AssertConfined(await CallAsync("motif_coverage", new()
            { ["project"] = _projectPath, ["ledger_path"] = Path.Combine(_projectDir, "l.tsv"), ["sidecar_path"] = Path.Combine(_projectDir, "s.json"), ["frequency_path"] = Path.Combine(_projectDir, "f.tsv"), ["protected_set_path"] = _secretFile }), _secretFile);

        AssertConfined(await CallAsync("motif_activity", new()
            { ["project"] = _projectPath, ["log"] = _secretLog }), _secretLog);
        AssertConfined(await CallAsync("motif_activity", new()
            { ["project"] = _projectPath, ["log"] = _outside }), _secretLog);
        AssertConfined(await CallAsync("motif_source_add", new()
            { ["project"] = _projectPath, ["id"] = "pt", ["name"] = "PT", ["folder"] = _outside }), _secretFile);
        AssertConfined(await CallAsync("motif_source_add", new()
            { ["project"] = _projectPath, ["id"] = "bd", ["name"] = "Bundle", ["kind"] = "corpus", ["bundle"] = _secretJsonl }), _secretJsonl);
        AssertConfined(await CallAsync("motif_forms_transduce", new()
            { ["project"] = _projectPath, ["from"] = "a", ["to"] = "b", ["converter_rules"] = _secretFile }), _secretFile);
        AssertConfined(await CallAsync("motif_backlog_import", new()
            { ["project"] = _projectPath, ["file"] = _secretJsonl }), _secretJsonl);
        AssertConfined(await CallAsync("motif_import_lexicon_document", new()
            { ["project"] = _projectPath, ["file_path"] = _secretJsonl }), _secretJsonl);
        AssertConfined(await CallAsync("motif_guide_check", new()
            { ["project"] = _projectPath, ["claims"] = true, ["approved"] = _secretJsonl }), _secretJsonl);
        AssertConfined(await CallAsync("motif_proposal_trial", new()
            { ["project"] = _projectPath, ["proposal_id"] = "p1", ["refresh_report"] = true, ["expect_loss"] = _secretFile }), _secretFile);
    }

    [Fact]
    public async Task AllowedProjectCwdAndConfiguredExtraRootReadsSucceed()
    {
        using var _ = ScopedEnv(_extra);
        KnownProjectTestSetup.AssignUniqueTag(_worker, _projectPath, "readconf");

        var projectWords = Path.Combine(_projectDir, "words.tsv");
        File.WriteAllText(projectWords, "alpha\t2\n");
        var cwdWords = Path.Combine(_cwd, "cwd-words.tsv");
        File.WriteAllText(cwdWords, "beta\t3\n");
        var extraLog = Path.Combine(_extra, "calls-2026-01-01.jsonl");
        File.WriteAllText(extraLog, "{\"tool\":\"motif_overview\",\"outcome\":\"ok\"}\n");

        var fromProject = await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "file:" + projectWords });
        Assert.NotEqual(true, fromProject.IsError);
        Assert.Contains("alpha", fromProject.StructuredContent!.Value.GetRawText(), StringComparison.Ordinal);

        var fromCwd = await CallAsync("motif_query", new()
            { ["project"] = _projectPath, ["from"] = "words", ["in"] = "file:" + cwdWords });
        Assert.NotEqual(true, fromCwd.IsError);
        Assert.Contains("beta", fromCwd.StructuredContent!.Value.GetRawText(), StringComparison.Ordinal);

        var fromExtra = await CallAsync("motif_activity", new()
            { ["project"] = _projectPath, ["log"] = extraLog });
        Assert.NotEqual(true, fromExtra.IsError);
        Assert.Contains("motif_overview", fromExtra.StructuredContent!.Value.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourceAddBundleConfinesDocumentSourcesAndRefusesUrls()
    {
        using var _ = ScopedEnv();
        KnownProjectTestSetup.AssignUniqueTag(_worker, _projectPath, "readconf");

        string WriteBundle(string name, string sourceValue)
        {
            var path = Path.Combine(_projectDir, name);
            var json = $$"""
                {
                  "corpusId": "btest",
                  "origin": { "description": "test", "retrievedUtc": "2026-01-01T00:00:00Z" },
                  "tokenisation": { "method": "motif-basic", "version": "1" },
                  "documents": [{ "documentId": "d1", "source": {{JsonSerializer.Serialize(sourceValue)}} }]
                }
                """;
            File.WriteAllText(path, json);
            return path;
        }

        var outsideBundle = WriteBundle("outside.bundle.json", _secretFile);
        AssertConfined(await CallAsync("motif_source_add", new()
            { ["project"] = _projectPath, ["id"] = "btest", ["name"] = "B", ["kind"] = "corpus", ["bundle"] = outsideBundle }), _secretFile);

        var url = "http://127.0.0.1:9/secret-endpoint";
        var urlBundle = WriteBundle("url.bundle.json", url);
        var urlResult = await CallAsync("motif_source_add", new()
            { ["project"] = _projectPath, ["id"] = "btest", ["name"] = "B", ["kind"] = "corpus", ["bundle"] = urlBundle });
        AssertConfined(urlResult);
        Assert.DoesNotContain(url, string.Join("\n", urlResult.Content.OfType<TextContentBlock>().Select(b => b.Text)), StringComparison.Ordinal);

        var fileUriBundle = WriteBundle("fileuri.bundle.json", "file://" + _secretFile);
        AssertConfined(await CallAsync("motif_source_add", new()
            { ["project"] = _projectPath, ["id"] = "btest", ["name"] = "B", ["kind"] = "corpus", ["bundle"] = fileUriBundle }), _secretFile);

        var insideDoc = Path.Combine(_projectDir, "doc.txt");
        File.WriteAllText(insideDoc, "hello world");
        var validBundle = WriteBundle("valid.bundle.json", "doc.txt");
        var validResult = await CallAsync("motif_source_add", new()
            { ["project"] = _projectPath, ["id"] = "btest", ["name"] = "B", ["kind"] = "corpus", ["bundle"] = validBundle });
        var validCode = validResult.IsError == true ? validResult.StructuredContent!.Value.GetProperty("code").GetString() : "";
        Assert.NotEqual(RefusalCodes.ReadInputOutsideAllowedRoots, validCode);
    }
}
