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
}
