using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class StaleDryRunDigestTests
{
    private static DryRun Of(string digest, params ExpectedEffect[] effects) =>
        new("sha256:i", "note", effects, digest, new BoundDryRunAnchor("sha256:i", "f", digest, "1", "1", "10", "t"));

    private static ExpectedEffect Effect(string field) =>
        new(CanonicalId.Mint(), field, new Dictionary<string, string>(), new Dictionary<string, string> { ["a"] = "b" });

    [Fact]
    public void ADryRunWhoseRecordedDigestCoveredWarningsIsStale()
    {
        var real = Effect("grammar/x");
        var warning = Effect(ExpectedEffect.WarningField);
        var old = ExpectedEffectSetDigest.Compute([real, warning]);
        var withoutWarnings = ExpectedEffectSetDigest.Compute([real]);

        Assert.False(ProposalCommands.EffectDigestIsStale(Of(withoutWarnings, real, warning)));
        Assert.False(ProposalCommands.EffectDigestIsStale(Of(old, real)));
        Assert.True(ProposalCommands.EffectDigestIsStale(Of("sha256:" + new string('9', 64), real, warning)));
        Assert.Contains("run a fresh Dry Run", ApplyAuthorizationWords.StaleDryRun, StringComparison.Ordinal);
    }
}
