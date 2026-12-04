using System.Text;
using SIL.Motif.Commands.Queries;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

public sealed class GrammarContentDigestTests
{
    private static ReadOnlyMemory<byte> Snapshot(string allomorph = "tika", string name = "sme", string provenance = "{\"importIssues\":[]}", string indent = "  ") =>
        Encoding.UTF8.GetBytes($$"""
            {
            {{indent}}"schema": "pangloss.snapshot",
            {{indent}}"schemaVersion": 3,
            {{indent}}"project": { "name": "{{name}}", "vernacularWritingSystems": ["se"] },
            {{indent}}"lexicon": { "entries": [ { "guid": "a1", "allomorphs": [ { "guid": "b1", "form": "{{allomorph}}" } ] } ] },
            {{indent}}"conversionProvenance": {{provenance}}
            }
            """);

    [Fact]
    public void ImportDiagnosticsTheProjectNameAndFormattingDoNotChangeTheDigest()
    {
        var digest = GrammarContentDigest.OfSnapshot(Snapshot());
        Assert.Equal(digest, GrammarContentDigest.OfSnapshot(Snapshot(provenance: "{\"importIssues\":[{\"code\":\"x\"}],\"census\":{\"segments\":22}}")));
        Assert.Equal(digest, GrammarContentDigest.OfSnapshot(Snapshot(name: "sme-scratch-copy")));
        Assert.Equal(digest, GrammarContentDigest.OfSnapshot(Snapshot(indent: "      ")));
    }

    [Fact]
    public void AChangedAllomorphChangesTheDigest() =>
        Assert.NotEqual(GrammarContentDigest.OfSnapshot(Snapshot()), GrammarContentDigest.OfSnapshot(Snapshot(allomorph: "tikas")));

    [Fact]
    public void AnythingElseInTheProjectSectionChangesTheDigest()
    {
        var other = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Snapshot().Span).Replace("\"se\"", "\"sma\""));
        Assert.NotEqual(GrammarContentDigest.OfSnapshot(Snapshot()), GrammarContentDigest.OfSnapshot(other));
    }

    [Fact]
    public void ADocumentThatIsNotASnapshotIsRefused() =>
        Assert.ThrowsAny<Exception>(() => GrammarContentDigest.OfSnapshot(Encoding.UTF8.GetBytes("{\"schema\":\"other\"}")));
}
