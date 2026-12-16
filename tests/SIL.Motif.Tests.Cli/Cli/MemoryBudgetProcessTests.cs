using SIL.Motif.Contract.Settings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A real <c>motif</c> process held to a small budget ends over-budget work in a named refusal, never a kill.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class MemoryBudgetProcessTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("motif-budget-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string BigTrace()
    {
        var path = Path.Combine(_root, "big.trace.json");
        using var file = File.Create(path);
        var block = Enumerable.Repeat((byte)' ', 1 << 20).ToArray();
        for (var i = 0; i < 100; i++) file.Write(block);
        return path;
    }

    private Task<CliProcessResult> Run(params string[] arguments) =>
        CliProcess.RunWithEnvironmentAsync(_root, new Dictionary<string, string> { [MotifSettings.MemoryBudget.Name] = "64M" }, arguments);

    private static void AssertNamedRefusal(string message)
    {
        Assert.Contains("'motif explain'", message, StringComparison.Ordinal);
        Assert.Contains("while reading a saved trace", message, StringComparison.Ordinal);
        Assert.Matches(@"\d+ MB of managed memory in use against a budget of 64 MB", message);
    }

    private const string NotEnforcedNotice = "does not enforce the memory budget";

    // Linux and Windows must apply the limit; macOS arm64 may not (sillsdev/motif#1738).
    private static bool PlatformMustEnforce => !HostPlatform.IsMacOS;

    private static void AssertNotEnforcedNotice(string text, string where) =>
        Assert.True(text.Contains(NotEnforcedNotice, StringComparison.Ordinal), $"macOS may report the limit unapplied (#1738) but must say so in {where}: {text}");

    [Fact]
    public async Task WorkPastTheBudgetEndsInAPlainNamedRefusal()
    {
        var result = await Run("explain", "--load", BigTrace());

        if (!PlatformMustEnforce)
        {
            AssertNotEnforcedNotice(result.Error, "stderr");
            Assert.DoesNotContain(NotEnforcedNotice, result.Output, StringComparison.Ordinal);
            return;
        }
        Assert.DoesNotContain(NotEnforcedNotice, result.Error, StringComparison.Ordinal);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        Assert.Empty(result.Output);
        Assert.StartsWith("cli.out-of-memory: ", result.Error, StringComparison.Ordinal);
        AssertNamedRefusal(result.Error);
    }

    [Fact]
    public async Task WorkPastTheBudgetEndsInANamedJsonRefusal()
    {
        var result = await Run("explain", "--load", BigTrace(), "--json");

        if (!PlatformMustEnforce)
        {
            var document = System.Text.Json.JsonDocument.Parse(result.Output.Length > 0 ? result.Output : result.Error);
            AssertNotEnforcedNotice(document.RootElement.GetRawText(), "the JSON envelope");
            return;
        }
        Assert.DoesNotContain(NotEnforcedNotice, result.Error + result.Output, StringComparison.Ordinal);
        Assert.Equal(FailureEnvelope.ExitCodeFor(FailureReason.Refused), result.ExitCode);
        var envelope = ProjectionJson.Deserialize<FailureEnvelope>(result.Error)!;
        Assert.Equal("cli.out-of-memory", envelope.Code);
        Assert.Equal(FailureReason.Refused, envelope.Reason);
        AssertNamedRefusal(envelope.Message);
    }

    [Fact]
    public async Task ABudgetBelowWhatTheRuntimeNeedsIsRefusedByNameAtStart()
    {
        var result = await CliProcess.RunWithEnvironmentAsync(_root, new Dictionary<string, string> { [MotifSettings.MemoryBudget.Name] = "4M" }, "help");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("MOTIF_MEMORY_BUDGET must be at least 32M", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpeningARealProjectUnderASmallBudgetRaisesTheLimitForTheOpenAndKeepsTheBudgetAfterIt()
    {
        var result = await CliProcess.RunWithEnvironmentAsync(_root,
            new Dictionary<string, string> { [MotifSettings.MemoryBudget.Name] = "64M", [MotifSettings.SuppressKick] = "1" },
            "baseline", "capture", "--project", pristine.CopyProjectFile(), "--json");

        Assert.True(result.ExitCode == 0, result.Error);
        Assert.DoesNotContain("out-of-memory", result.Error + result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be lowered", result.Error, StringComparison.Ordinal);
    }
}
