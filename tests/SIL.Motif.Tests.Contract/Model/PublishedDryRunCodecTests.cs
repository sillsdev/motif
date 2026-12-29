using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using Xunit;

namespace SIL.Motif.Tests.Model;

public sealed class PublishedDryRunCodecTests
{
    private static readonly CanonicalId SenseId = CanonicalId.FromGuid(
        Guid.ParseExact("00010203-0405-0607-0809-0a0b0c0d0e0f", "D"));

    private static BoundDryRunAnchor SampleAnchor(string? intentDigest = null, string? effectDigest = null,
        string? dryRunAtUtc = null) => new(
        intentDigest ?? "sha256:" + new string('1', 64),
        "sha256:" + new string('2', 64),
        effectDigest ?? "sha256:" + new string('3', 64),
        "1.2.3.4",
        "11.0.0.0",
        "projection-v1",
        dryRunAtUtc ?? "20261229T120000Z");

    private static DryRun SampleDryRun(IReadOnlyList<ExpectedEffect>? effects = null)
    {
        var anchor = SampleAnchor();
        var effectList = effects ?? [];
        return new DryRun(anchor.IntentDigest, "baseline note", effectList, anchor.EffectDigest, anchor);
    }

    [Fact]
    public void WriteAndReadPublishedRoundTripsEffectsAlternativesAndPreview()
    {
        var preview = JsonSerializer.SerializeToElement(new { summary = "changed", wordsInNoText = new[] { "beta", "alpha" } });
        var first = new ExpectedEffect(
            SenseId,
            "lexical/sense/gloss",
            new Dictionary<string, string> { ["en"] = "before", ["fr"] = "avant" },
            new Dictionary<string, string> { ["en"] = "after" },
            preview);
        var second = new ExpectedEffect(
            SenseId,
            "lexical/sense/note",
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["en"] = "note" });

        var dryRun = SampleDryRun([second, first]);
        var json = PublishedDryRunCodec.WritePublished(dryRun);
        var roundTripped = PublishedDryRunCodec.ReadPublished(json);

        Assert.Equal(dryRun.IntentDigest, roundTripped.IntentDigest);
        Assert.Equal(dryRun.BaselineNote, roundTripped.BaselineNote);
        Assert.Equal(dryRun.EffectDigest, roundTripped.EffectDigest);
        Assert.Equal(dryRun.Anchor, roundTripped.Anchor);
        Assert.Equal(2, roundTripped.ExpectedEffects.Count);

        using var effectsDocument = JsonDocument.Parse(ExpectedEffectSetJsonWriter.WritePublishedJson([second, first]));
        using var publishedDocument = JsonDocument.Parse(json);
        Assert.Equal(effectsDocument.RootElement.GetRawText(),
            publishedDocument.RootElement.GetProperty("expectedEffects").GetRawText());

        var decodedFirst = roundTripped.ExpectedEffects[0];
        Assert.Equal(first.CanonicalId, decodedFirst.CanonicalId);
        Assert.Equal(first.Field, decodedFirst.Field);
        Assert.Equal(first.Before, decodedFirst.Before);
        Assert.Equal(first.After, decodedFirst.After);
        Assert.True(decodedFirst.Preview.HasValue);
        Assert.Equal("changed", decodedFirst.Preview.Value.GetProperty("summary").GetString());
        Assert.Null(roundTripped.ExpectedEffects[1].Preview);
    }

    [Fact]
    public void WriteAndReadAnchorRoundTripsUsingCanonicalPascalCaseKeys()
    {
        var anchor = SampleAnchor();
        var json = PublishedDryRunCodec.WriteAnchor(anchor);

        using var doc = JsonDocument.Parse(json);
        var pathProperty = PublishedDryRunCodec.AnchorIntentDigestJsonPath["$.".Length..];
        Assert.Equal(anchor.IntentDigest, doc.RootElement.GetProperty(pathProperty).GetString());
        Assert.Equal(anchor, PublishedDryRunCodec.ReadAnchor(json));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"intentDigest\":\"a\",\"baselineNote\":\"b\",\"expectedEffects\":{},\"effectDigest\":\"c\",\"anchor\":{\"IntentDigest\":\"a\",\"FootprintDigest\":\"f\",\"EffectDigest\":\"c\",\"RunnerVersion\":\"1\",\"LibLcmVersion\":\"1\",\"ProjectionVersion\":\"1\",\"DryRunAtUtc\":\"t\"}}")]
    [InlineData("{\"intentDigest\":\"a\",\"baselineNote\":\"b\",\"expectedEffects\":[],\"effectDigest\":\"c\",\"anchor\":{\"intentDigest\":\"a\",\"footprintDigest\":\"f\",\"effectDigest\":\"c\",\"runnerVersion\":\"1\",\"libLcmVersion\":\"1\",\"projectionVersion\":\"1\",\"dryRunAtUtc\":\"t\"}}")]
    [InlineData("{\"intentDigest\":\"a\",\"baselineNote\":\"b\",\"expectedEffects\":[],\"effectDigest\":\"c\",\"anchor\":{\"IntentDigest\":\"a\",\"FootprintDigest\":\"f\",\"EffectDigest\":\"c\",\"RunnerVersion\":\"1\",\"LibLcmVersion\":\"1\",\"ProjectionVersion\":\"1\"}}")]
    public void ReadEnvelopeRejectsMalformedOrLegacyCasingShapes(string json)
    {
        Assert.Throws<JsonException>(() => PublishedDryRunCodec.ReadEnvelope(json));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"intentDigest\":\"a\",\"footprintDigest\":\"f\",\"effectDigest\":\"e\",\"runnerVersion\":\"1\",\"libLcmVersion\":\"1\",\"projectionVersion\":\"1\",\"dryRunAtUtc\":\"t\"}")]
    [InlineData("{\"IntentDigest\":\"a\",\"FootprintDigest\":\"f\",\"EffectDigest\":\"e\"}")]
    public void ReadAnchorRejectsMalformedOrLowercaseAnchors(string json)
    {
        Assert.Throws<JsonException>(() => PublishedDryRunCodec.ReadAnchor(json));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[123]")]
    [InlineData("[{\"field\":\"f\",\"before\":{},\"after\":{}}]")]
    [InlineData("[{\"canonicalId\":\"sense/AAECAwQFBgcICQoLDA0ODw\",\"before\":{},\"after\":{}}]")]
    [InlineData("[{\"canonicalId\":\"sense/AAECAwQFBgcICQoLDA0ODw\",\"field\":\"f\",\"after\":{}}]")]
    [InlineData("[{\"canonicalId\":\"sense/AAECAwQFBgcICQoLDA0ODw\",\"field\":\"f\",\"before\":[],\"after\":{}}]")]
    [InlineData("[{\"canonicalId\":\"sense/AAECAwQFBgcICQoLDA0ODw\",\"field\":\"f\",\"before\":{\"en\":123},\"after\":{}}]")]
    public void ReadExpectedEffectsRejectsInvalidShapes(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Throws<JsonException>(() => PublishedDryRunCodec.ReadExpectedEffects(document.RootElement));
    }

    [Fact]
    public void MatchesProposalChecksIntentAndEffectAgreement()
    {
        var anchor = SampleAnchor();
        var json = PublishedDryRunCodec.WritePublished(SampleDryRun());
        var envelope = PublishedDryRunCodec.ReadEnvelope(json);

        Assert.True(PublishedDryRunCodec.MatchesProposal(envelope, anchor.IntentDigest));
        Assert.False(PublishedDryRunCodec.MatchesProposal(envelope, "sha256:" + new string('9', 64)));

        var mismatchedAnchor = envelope with { Anchor = anchor with { EffectDigest = "sha256:" + new string('8', 64) } };
        Assert.False(PublishedDryRunCodec.MatchesProposal(mismatchedAnchor, anchor.IntentDigest));

        var mismatchedAnchorIntent = envelope with { Anchor = anchor with { IntentDigest = "sha256:" + new string('7', 64) } };
        Assert.False(PublishedDryRunCodec.MatchesProposal(mismatchedAnchorIntent, anchor.IntentDigest));
    }

    [Fact]
    public void VerifyReconstructedIgnoresTimestampAndRejectsMismatchesOrUnreadableJson()
    {
        var dryRun = SampleDryRun();
        var json = PublishedDryRunCodec.WritePublished(dryRun);

        var rerun = dryRun with { Anchor = dryRun.Anchor with { DryRunAtUtc = "20261229T235959Z" } };
        Assert.Equal(dryRun.Anchor, PublishedDryRunCodec.VerifyReconstructed(json, rerun));

        Assert.Throws<InvalidDataException>(() =>
            PublishedDryRunCodec.VerifyReconstructed(json, dryRun with { IntentDigest = "sha256:" + new string('9', 64) }));
        Assert.Throws<InvalidDataException>(() =>
            PublishedDryRunCodec.VerifyReconstructed(json, dryRun with { EffectDigest = "sha256:" + new string('9', 64) }));
        Assert.Throws<InvalidDataException>(() =>
            PublishedDryRunCodec.VerifyReconstructed(json, dryRun with { Anchor = dryRun.Anchor with { FootprintDigest = "sha256:" + new string('9', 64) } }));
        Assert.Throws<InvalidDataException>(() =>
            PublishedDryRunCodec.VerifyReconstructed(json, dryRun with { Anchor = dryRun.Anchor with { RunnerVersion = "9.9.9.9" } }));
        Assert.Throws<InvalidDataException>(() =>
            PublishedDryRunCodec.VerifyReconstructed(json, dryRun with { Anchor = dryRun.Anchor with { LibLcmVersion = "9.9.9.9" } }));
        Assert.Throws<InvalidDataException>(() =>
            PublishedDryRunCodec.VerifyReconstructed(json, dryRun with { Anchor = dryRun.Anchor with { ProjectionVersion = "projection-v2" } }));
        Assert.Throws<InvalidDataException>(() =>
            PublishedDryRunCodec.VerifyReconstructed("{}", dryRun));
    }

    [Fact]
    public void ExtractWordsInNoTextDeduplicatesSortsAndSkipsMalformedEntries()
    {
        var effects = new[]
        {
            new ExpectedEffect(SenseId, "f1", new Dictionary<string, string>(), new Dictionary<string, string>(),
                JsonSerializer.SerializeToElement(new { wordsInNoText = new object[] { "zeta", 42, "alpha", "zeta" } })),
            new ExpectedEffect(SenseId, "f2", new Dictionary<string, string>(), new Dictionary<string, string>(),
                JsonSerializer.SerializeToElement(new { wordsInNoText = "not-an-array" })),
            new ExpectedEffect(SenseId, "f3", new Dictionary<string, string>(), new Dictionary<string, string>(),
                JsonSerializer.SerializeToElement("not-an-object")),
            new ExpectedEffect(SenseId, "f4", new Dictionary<string, string>(), new Dictionary<string, string>(),
                JsonSerializer.SerializeToElement(new { wordsInNoText = new[] { "middle", "Alpha" } })),
        };
        var envelope = PublishedDryRunCodec.ReadEnvelope(PublishedDryRunCodec.WritePublished(SampleDryRun(effects)));

        Assert.Equal(["Alpha", "alpha", "middle", "zeta"], PublishedDryRunCodec.ExtractWordsInNoText(envelope));
    }
}
