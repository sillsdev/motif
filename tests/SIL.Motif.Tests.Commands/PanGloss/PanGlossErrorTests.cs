using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>
/// The <c>pangloss.error</c> documents the pinned release prints under <c>--json</c>, including the usage
/// failure found before any output path is known and the code a failed import reports.
/// </summary>
public sealed class PanGlossErrorTests
{
    private const string UsageBeforeOutput =
        """{"code":"usage","command":"batch","hint":"run `pangloss batch --help` for usage","message":"unknown flag --bogus","schema":"pangloss.error","schemaVersion":1,"type":"error"}""";

    private const string ImportFailure =
        """{"code":"internal","command":"grammar-health","message":"import /nonexistent.fwdata: failed to read No such file or directory (os error 2)","schema":"pangloss.error","schemaVersion":1,"type":"error"}""";

    [Fact]
    public void AUsageErrorFoundBeforeAnyOutputIsReadWithItsHintAndExit()
    {
        var error = PanGlossError.TryRead(UsageBeforeOutput + "\n");

        Assert.NotNull(error);
        Assert.Equal(PanGlossError.Usage, error!.Code);
        Assert.Equal(
            "pangloss batch exited 2 (usage error): unknown flag --bogus run `pangloss batch --help` for usage",
            error.Describe("batch", 2));
    }

    [Fact]
    public void ACodeOutsideMotifsNamedCodesIsStillReadAndDescribed()
    {
        var error = PanGlossError.TryRead("progress line\n" + ImportFailure + "\n");

        Assert.NotNull(error);
        Assert.Equal("internal", error!.Code);
        Assert.Null(error.Hint);
        Assert.Equal(
            "pangloss grammar-health exited 1 (ran and failed, or refused the request): " +
            "import /nonexistent.fwdata: failed to read No such file or directory (os error 2)",
            error.Describe("grammar-health", 1));
    }

    [Fact]
    public void AnUnknownSchemaVersionIsNotSwallowedAsAnErrorDocument()
    {
        Assert.Null(PanGlossError.TryRead(UsageBeforeOutput.Replace("\"schemaVersion\":1", "\"schemaVersion\":2", StringComparison.Ordinal)));
    }
}
