using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Composers;

public sealed class UnattributedImportWarningsTests
{
    private const string Source = "lang-sme@9ba7be7 CC-BY-SA-4.0";

    private static OperationEnvelope Create(CanonicalId entry, string? source) => new(CanonicalId.Mint(),
        LexDbEntriesOperationKinds.Create, entityId: entry, target: CanonicalId.Mint(),
        after: JsonSerializer.SerializeToElement(new { }),
        provenance: source is null ? null : [OperationCitation.Create(source).ToProvenanceEntry()]);

    private static OperationEnvelope Tag(CanonicalId entry, string text) => new(CanonicalId.Mint(),
        AttributionOperationKinds.AppendToBibliography, target: entry,
        after: JsonSerializer.SerializeToElement(new { ws = "en", text, separator = "; " }));

    [Fact]
    public void NewEntriesFromALicensedSourceWithoutItsTagAreCounted()
    {
        var first = CanonicalId.Mint();
        var second = CanonicalId.Mint();

        var warning = UnattributedImportWarnings.Read([Create(first, Source), Create(second, Source),
            Tag(second, "other@1 Public-Domain")]);

        Assert.NotNull(warning);
        Assert.StartsWith("2 new entries cite", warning, StringComparison.Ordinal);
        Assert.Contains(Source + ": 2", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void TaggedEntriesAndUnlicensedOrMissingCitationsSayNothing()
    {
        var tagged = CanonicalId.Mint();

        Assert.Null(UnattributedImportWarnings.Read([Create(tagged, Source), Tag(tagged, Source),
            Create(CanonicalId.Mint(), "Nickel 1994, p. 12"), Create(CanonicalId.Mint(), null)]));
    }

    [Theory]
    [InlineData("CC0")]
    [InlineData("cc0")]
    [InlineData("CC0-1.0")]
    [InlineData("CC0 1.0")]
    [InlineData("CC0-1.0 Universal")]
    [InlineData("Public Domain")]
    [InlineData("Public-Domain")]
    [InlineData("public_domain")]
    [InlineData("Public Domain Dedication")]
    [InlineData("Public Domain Mark 1.0")]
    [InlineData("PD")]
    [InlineData("pd")]
    [InlineData("PDM")]
    [InlineData("PDM-1.0")]
    [InlineData("Unlicense")]
    [InlineData("The Unlicense")]
    public void Cc0AndPublicDomainSourcesSayNothing(string licence)
    {
        Assert.Null(UnattributedImportWarnings.Read([Create(CanonicalId.Mint(), $"open-dict@rev1 {licence}")]));
    }

    [Theory]
    [InlineData("CC-BY")]
    [InlineData("CC-BY-4.0")]
    [InlineData("CC-BY-SA-4.0")]
    [InlineData("CC BY-SA 4.0")]
    [InlineData("GFDL")]
    [InlineData("GPL-3.0")]
    [InlineData("MIT")]
    [InlineData("CC0-1.0 OR CC-BY-4.0")]
    [InlineData("CC0-1.0 AND CC-BY-4.0")]
    [InlineData("CC0x")]
    public void AttributionRequiringAndCompoundLicencesStillWarn(string licence)
    {
        var source = $"dict@rev1 {licence}";

        var warning = UnattributedImportWarnings.Read([Create(CanonicalId.Mint(), source)]);

        Assert.NotNull(warning);
        Assert.StartsWith("1 new entry cites", warning, StringComparison.Ordinal);
        Assert.Contains(source + ": 1", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void MixedBatchWarnsOnlyForTheEntryWhoseLicenceRequiresAttribution()
    {
        var warning = UnattributedImportWarnings.Read([
            Create(CanonicalId.Mint(), "open-a@r1 CC0"),
            Create(CanonicalId.Mint(), "open-b@r2 Public Domain"),
            Create(CanonicalId.Mint(), Source),
        ]);

        Assert.NotNull(warning);
        Assert.StartsWith("1 new entry cites", warning, StringComparison.Ordinal);
        Assert.Contains(Source + ": 1", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("open-a@r1", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("open-b@r2", warning, StringComparison.Ordinal);
    }
}
