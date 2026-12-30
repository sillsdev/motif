using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Cli;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class HookCommandTests : IDisposable
{
    private const string Canary = "UNPUBLISHED-VERSE-CANARY-77";
    private readonly string _root = MachineScope.UniqueScratch("motif-hook-test-");

    public HookCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private (int ExitCode, string Stdout, string Stderr) RunHook(
        string[] args,
        string stdin,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        using var input = new StringReader(stdin);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = HookCommand.Run(args, input, output, error, env);
        return (exit, output.ToString(), error.ToString());
    }

    private string CreateProject(bool withMotifDir = false, bool seedStore = false, string? pendingReceiptId = null)
    {
        var projectDir = Path.Combine(_root, "Proj-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(projectDir);
        if (withMotifDir)
            Directory.CreateDirectory(Path.Combine(projectDir, ".motif"));
        var fwData = Path.Combine(projectDir, "Test.fwdata");
        File.WriteAllText(fwData, "<languageproject />");

        if (seedStore || pendingReceiptId is not null)
        {
            var located = ProjectStoreCommand.LocateProject(fwData);
            Assert.True(located.Succeeded, located.Refusal?.Message);
            var project = located.Value!;
            var storePath = ProjectDatabaseCatalog.DatabasePathFor(project);
            using var database = MotifDatabase.OpenOwned(storePath, project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
            if (pendingReceiptId is not null)
            {
                using var connection = database.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO ProgressState (Id, Revision, ContentRevision, JudgementRevision, SourceLastWriteUtc,
                        PendingReceiptId, TotalsJson, ExcludedJson, SourceIdentityJson)
                    VALUES (1, 'r1', 'c1', 'j1', $now, $pending, '{}', '{}', NULL);
                    """;
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                command.Parameters.AddWithValue("$pending", pendingReceiptId);
                command.ExecuteNonQuery();
            }
        }

        return fwData;
    }

    [Theory]
    [InlineData("rm -f /proj/Koro.fwdata")]
    [InlineData("sed -i 's/a/b/' Koro.fwdata")]
    [InlineData("sqlite3 /proj/motif.db \"DELETE FROM Proposals\"")]
    [InlineData("echo x > \"My Project/Koro.fwdata\"")]
    [InlineData("echo x > 'C:/My Project/Koro.fwdata'")]
    public void ClaudePreToolDeniesDirectMutationsWithHookEventName(string command)
    {
        var stdin = JsonSerializer.Serialize(new { tool_name = "Bash", tool_input = new { command } });
        var (exit, stdout, stderr) = RunHook(["pre-tool", "--format", "claude"], stdin);

        Assert.Equal(0, exit);
        Assert.Empty(stderr);
        var node = JsonNode.Parse(stdout)!.AsObject();
        var specific = node["hookSpecificOutput"]!.AsObject();
        Assert.Equal("PreToolUse", specific["hookEventName"]!.GetValue<string>());
        Assert.Equal("deny", specific["permissionDecision"]!.GetValue<string>());
        Assert.NotEmpty(specific["permissionDecisionReason"]!.GetValue<string>());
    }

    [Fact]
    public void ClaudePreToolAllowsMotifCommands()
    {
        var stdin = JsonSerializer.Serialize(new { tool_name = "Bash", tool_input = new { command = "motif status --project Koro.fwdata --json" } });
        var (exit, stdout, _) = RunHook(["pre-tool", "--format", "claude"], stdin);

        Assert.Equal(0, exit);
        Assert.Equal("{}", stdout.Trim());
    }

    [Theory]
    [InlineData("session-start", "SessionStart")]
    [InlineData("post-compact", "PostCompact")]
    public void ClaudeBannerIncludesHookEventName(string ev, string expectedEventName)
    {
        var (exit, stdout, _) = RunHook([ev, "--format", "claude"], "{}");
        Assert.Equal(0, exit);
        var specific = JsonNode.Parse(stdout)!["hookSpecificOutput"]!.AsObject();
        Assert.Equal(expectedEventName, specific["hookEventName"]!.GetValue<string>());
        Assert.NotEmpty(specific["additionalContext"]!.GetValue<string>());
    }

    [Fact]
    public void CodexPreToolDeniesWithExit2AndFailsSafeOnMalformedInput()
    {
        var denyInput = JsonSerializer.Serialize(new { tool_name = "shell", tool_input = new { command = "rm Koro.fwdata" } });
        var (denyExit, denyOut, denyErr) = RunHook(["pre-tool", "--format", "codex"], denyInput);
        Assert.Equal(2, denyExit);
        Assert.Empty(denyOut);
        Assert.NotEmpty(denyErr);

        var (malformedExit, malformedOut, malformedErr) = RunHook(["pre-tool", "--format", "codex"], "{not valid json");
        Assert.Equal(2, malformedExit);
        Assert.Empty(malformedOut);
        Assert.NotEmpty(malformedErr);

        var allowInput = JsonSerializer.Serialize(new { tool_name = "shell", tool_input = new { command = "echo ok" } });
        var (allowExit, allowOut, allowErr) = RunHook(["pre-tool", "--format", "codex"], allowInput);
        Assert.Equal(0, allowExit);
        Assert.Empty(allowOut);
        Assert.Empty(allowErr);
    }

    [Fact]
    public void CodexSessionStartIncludesHookEventName()
    {
        var (exit, stdout, _) = RunHook(["session-start", "--format", "codex"], "{}");
        Assert.Equal(0, exit);
        var specific = JsonNode.Parse(stdout)!["hookSpecificOutput"]!.AsObject();
        Assert.Equal("SessionStart", specific["hookEventName"]!.GetValue<string>());
        Assert.NotEmpty(specific["additionalContext"]!.GetValue<string>());
    }

    [Fact]
    public void GeminiProtocolsEmitStrictJsonAndPreCompressWritesNoSidecarFile()
    {
        var fwData = CreateProject(seedStore: true);
        var denyInput = JsonSerializer.Serialize(new { tool_name = "shell", tool_input = new { command = "sqlite3 motif.db 'drop table x'" } });
        var (denyExit, denyOut, _) = RunHook(["pre-tool", "--format", "gemini"], denyInput);
        Assert.Equal(0, denyExit);
        var denyJson = JsonNode.Parse(denyOut)!.AsObject();
        Assert.Equal("deny", denyJson["decision"]!.GetValue<string>());
        Assert.NotEmpty(denyJson["reason"]!.GetValue<string>());

        var (startExit, startOut, _) = RunHook(["session-start", "--format", "gemini", "--project", fwData], "{}");
        Assert.Equal(0, startExit);
        Assert.Contains("store missing-baseline", JsonNode.Parse(startOut)!["systemMessage"]!.GetValue<string>(), StringComparison.Ordinal);

        var (compExit, compOut, _) = RunHook(["pre-compress", "--format", "gemini", "--project", fwData], "{}");
        Assert.Equal(0, compExit);
        Assert.Equal("{}", compOut.Trim());
        Assert.False(Directory.Exists(StatusCommand.MotifDirFor(fwData)));

        var (stopExit, stopOut, _) = RunHook(["stop", "--format", "gemini", "--project", fwData], "{}");
        Assert.Equal(0, stopExit);
        Assert.Equal("{}", stopOut.Trim());
    }

    [Fact]
    public void AgyPreToolDenyReturnsExitZeroProtoJson()
    {
        var denyInput = JsonSerializer.Serialize(new { toolName = "shell", toolInput = new { command = "rm -f Sample.fwdata" } });
        var (exit, stdout, stderr) = RunHook(["pre-tool", "--format", "agy"], denyInput);

        Assert.Equal(0, exit);
        Assert.Empty(stderr);
        var json = JsonNode.Parse(stdout)!.AsObject();
        Assert.Equal("deny", json["decision"]!.GetValue<string>());
        Assert.NotEmpty(json["reason"]!.GetValue<string>());
    }

    [Fact]
    public void AgyPreInvocationGatesBannerOnInvocationZeroOnly()
    {
        var (exit0, out0, _) = RunHook(["pre-invocation", "--format", "agy"], "{\"invocationNum\":0}");
        Assert.Equal(0, exit0);
        var steps = JsonNode.Parse(out0)!["injectSteps"]!.AsArray();
        Assert.Single(steps);
        Assert.NotEmpty(steps[0]!["systemMessage"]!["systemMessage"]!.GetValue<string>());

        var (exit1, out1, _) = RunHook(["pre-invocation", "--format", "agy"], "{\"invocationNum\":1}");
        Assert.Equal(0, exit1);
        Assert.Equal("{}", out1.Trim());

        var (exitMissing, outMissing, _) = RunHook(["pre-invocation", "--format", "agy"], "{}");
        Assert.Equal(0, exitMissing);
        Assert.Equal("{}", outMissing.Trim());

        var (sessionExit, sessionOut, _) = RunHook(["session-start", "--format", "agy"], "{}");
        Assert.Equal(0, sessionExit);
        Assert.Equal("{}", sessionOut.Trim());
    }

    [Fact]
    public void AgyStopHonorsContinuationActiveAndPendingReceiptFromStoreOnly()
    {
        var cleanFwData = CreateProject(seedStore: true);
        var (cleanExit, cleanOut, _) = RunHook(["stop", "--format", "agy", "--project", cleanFwData], "{\"continuationActive\":false,\"lastMessage\":\"ERROR pending apply!\"}");
        Assert.Equal(0, cleanExit);
        Assert.Equal("allow", JsonNode.Parse(cleanOut)!["decision"]!.GetValue<string>());

        var pendingFwData = CreateProject(pendingReceiptId: "rcpt-123");
        var (contExit, contOut, _) = RunHook(["stop", "--format", "agy", "--project", pendingFwData], "{\"continuationActive\":false}");
        Assert.Equal(0, contExit);
        var contJson = JsonNode.Parse(contOut)!.AsObject();
        Assert.Equal("continue", contJson["decision"]!.GetValue<string>());
        Assert.Contains("rcpt-123", contJson["reason"]!.GetValue<string>(), StringComparison.Ordinal);

        var (guardExit, guardOut, _) = RunHook(["stop", "--format", "agy", "--project", pendingFwData], "{\"continuationActive\":true}");
        Assert.Equal(0, guardExit);
        Assert.Equal("allow", JsonNode.Parse(guardOut)!["decision"]!.GetValue<string>());
    }

    [Fact]
    public void PostToolIsOptInNoOpAndRedactsCanaryWhenEnabled()
    {
        var fwData = CreateProject(withMotifDir: true);
        var tracePath = Path.Combine(StatusCommand.MotifDirFor(fwData), "hook-trace.jsonl");
        var payload = JsonSerializer.Serialize(new
        {
            tool_name = "motif_query",
            tool_input = new { project = fwData, verse = Canary, gloss = "secret" },
        });

        var (offExit, offOut, _) = RunHook(["post-tool", "--format", "gemini", "--project", fwData], payload,
            new Dictionary<string, string?> { ["MOTIF_HOOK_CAPTURE"] = null });
        Assert.Equal(0, offExit);
        Assert.Equal("{}", offOut.Trim());
        Assert.False(File.Exists(tracePath));

        var (onExit, onOut, _) = RunHook(["post-tool", "--format", "agy", "--project", fwData], payload,
            new Dictionary<string, string?> { ["MOTIF_HOOK_CAPTURE"] = "1" });
        Assert.Equal(0, onExit);
        Assert.Equal("{}", onOut.Trim());
        Assert.True(File.Exists(tracePath));

        var traceContent = File.ReadAllText(tracePath);
        Assert.DoesNotContain(Canary, traceContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", traceContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_root, traceContent, StringComparison.OrdinalIgnoreCase);

        // Also test resolved projectPath from stdin JSON with unlisted response keys (no --project arg).
        var unlistedPayload = JsonSerializer.Serialize(new
        {
            tool_name = "motif_query",
            projectPath = fwData,
            tool_response = new { citationForm = Canary, surface_form = "kapaloma", speaker_name = "elena_speaker" },
        });
        var (uExit, uOut, _) = RunHook(["post-tool", "--format", "claude"], unlistedPayload,
            new Dictionary<string, string?> { ["MOTIF_HOOK_CAPTURE"] = "1" });
        Assert.Equal(0, uExit);
        Assert.Equal("{}", uOut.Trim());
        var updatedTrace = File.ReadAllText(tracePath);
        Assert.DoesNotContain(Canary, updatedTrace, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kapaloma", updatedTrace, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("elena_speaker", updatedTrace, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_root, updatedTrace, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("gemini")]
    [InlineData("agy")]
    public void NonCodexHooksTrapMalformedStdinCleanly(string format)
    {
        var (exit, stdout, stderr) = RunHook(["pre-tool", "--format", format], "{broken-json");
        Assert.Equal(0, exit);
        Assert.Empty(stderr);
        Assert.Equal("{}", stdout.Trim());
    }

    [Fact]
    public void StatusAndReportProblemTextRenderersProduceReadableOutput()
    {
        var status = new StatusResponse(
            "/proj/Koro.fwdata",
            FlexOpen: true,
            ExternalChangeDetected: false,
            CacheState: "healthy",
            ActiveJob: new StatusActiveJob("job-1", 1, 3, 20, true),
            LastSavedChange: new StatusSavedChange("Add plural", "2026-12-29T00:00:00Z", true),
            PendingUndoCount: 2,
            ReconciliationNeeded: false,
            StaleLocksCleared: 0);

        var statusRendered = CommandTextRenderer.Render(CommandOutcome<StatusResponse>.Success(status), asJson: false);
        Assert.Equal(0, statusRendered.ExitCode);
        Assert.Contains("FLEx open: yes", statusRendered.Output, StringComparison.Ordinal);
        Assert.Contains("Store state: healthy", statusRendered.Output, StringComparison.Ordinal);
        Assert.Contains("Active job: job-1 (step 1/3, eta 20s, safe to close: yes)", statusRendered.Output, StringComparison.Ordinal);
        Assert.Contains("Pending undo points: 2", statusRendered.Output, StringComparison.Ordinal);

        var problem = new ReportProblemResponse(
            Preview: true,
            Sent: false,
            MotifVersion: "1.0.0",
            Runtime: ".NET 10",
            OperatingSystem: "Linux",
            ProjectLabel: "<project>",
            FlexOpen: false,
            ExternalChangeDetected: false,
            CacheState: "healthy",
            PendingUndoCount: 0,
            ReconciliationNeeded: false,
            RedactedLogLines: ["2026-12-29T00:00:00Z <redacted>"],
            StrippedCategories: ProblemRedactor.StrippedCategories,
            Summary: "Local redacted diagnostic bundle only. Nothing was sent.");

        var problemRendered = CommandTextRenderer.Render(CommandOutcome<ReportProblemResponse>.Success(problem), asJson: false);
        Assert.Equal(0, problemRendered.ExitCode);
        Assert.Contains("nothing sent", problemRendered.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<project>", problemRendered.Output, StringComparison.Ordinal);
    }
}
