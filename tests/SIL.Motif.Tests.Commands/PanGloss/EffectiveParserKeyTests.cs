using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Commands.PanGloss;

/// <summary>Covers <see cref="EffectiveParserKey"/> derivation, byte identity, and Trial checkpoint freshness rules.</summary>
public sealed class EffectiveParserKeyTests : IDisposable
{
    private readonly string _folder = MachineScope.UniqueScratch("motif-effective-key-");
    private readonly string _parser;
    private readonly string _rawDigest;
    private readonly string _otherDigest = "sha256:" + new string('b', 64);

    public EffectiveParserKeyTests()
    {
        Directory.CreateDirectory(_folder);
        _parser = Path.Combine(_folder, "pangloss");
        File.WriteAllText(_parser, "effective-parser-key-fixture");
        _rawDigest = BatchInvocationEvidence.DigestFile(_parser);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void FromDigestMatchesExpectedSha256FormatAndListedStemGuesses()
    {
        var expectedRefused = "sha256:" + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(_rawDigest + "\n" + ListedStemGuesses.SettingName)));

        var plain = EffectiveParserKey.FromDigest(_rawDigest, refusesListedStemGuesses: false);
        var refused = EffectiveParserKey.FromDigest(_rawDigest, refusesListedStemGuesses: true);

        Assert.Equal(_rawDigest, plain.Value);
        Assert.Equal(_rawDigest, plain.ExecutableDigest);
        Assert.False(plain.RefusesListedStemGuesses);
        Assert.Equal(ListedStemGuesses.ParserKey(_rawDigest, false), plain.Value);

        Assert.Equal(expectedRefused, refused.Value);
        Assert.Equal(_rawDigest, refused.ExecutableDigest);
        Assert.True(refused.RefusesListedStemGuesses);
        Assert.Equal(ListedStemGuesses.ParserKey(_rawDigest, true), refused.Value);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void ResolveAppliesRefusalOnlyWhenConfiguredAndGrammarGuessesRoots(
        bool configuredRefuse, bool grammarGuessesRoots, bool expectedEffectiveRefuse)
    {
        var resolved = EffectiveParserKey.Resolve(_parser, configuredRefuse, grammarGuessesRoots);
        var expected = EffectiveParserKey.FromDigest(_rawDigest, expectedEffectiveRefuse);

        Assert.Equal(expected, resolved);
        Assert.Equal(expectedEffectiveRefuse, resolved.RefusesListedStemGuesses);
        Assert.True(resolved.MatchesExecutable(_rawDigest));
        Assert.True(resolved.MatchesExecutable(EffectiveParserKey.FromDigest(_rawDigest, true).Value));
        Assert.False(resolved.MatchesExecutable(_otherDigest));
        Assert.False(resolved.MatchesExecutable(null));
    }

    [Fact]
    public void CompareClassifiesMatchSettingOnlyExecutableChangeAndUnavailable()
    {
        var plain = EffectiveParserKey.FromDigest(_rawDigest, false);
        var refused = EffectiveParserKey.FromDigest(_rawDigest, true);

        var samePlain = plain.Compare(plain.Value);
        Assert.Equal(ParserFreshnessKind.Match, samePlain.Kind);
        Assert.True(samePlain.IsCurrent);
        Assert.Null(samePlain.Code);

        var offToOn = refused.Compare(plain.Value);
        Assert.Equal(ParserFreshnessKind.SettingOnlyChanged, offToOn.Kind);
        Assert.False(offToOn.IsCurrent);
        Assert.Equal(ListedStemGuesses.ChangedCode, offToOn.Code);
        Assert.Equal(ListedStemGuesses.ChangedReason, offToOn.Reason);

        var onToOff = plain.Compare(refused.Value);
        Assert.Equal(ParserFreshnessKind.SettingOnlyChanged, onToOff.Kind);
        Assert.False(onToOff.IsCurrent);
        Assert.Equal(ListedStemGuesses.ChangedCode, onToOff.Code);
        Assert.Equal(ListedStemGuesses.ChangedReason, onToOff.Reason);

        var binaryChanged = refused.Compare(_otherDigest);
        Assert.Equal(ParserFreshnessKind.ParserChanged, binaryChanged.Kind);
        Assert.False(binaryChanged.IsCurrent);
        Assert.Equal("parser-changed", binaryChanged.Code);

        var nullKey = refused.Compare(null);
        Assert.Equal(ParserFreshnessKind.Unavailable, nullKey.Kind);
        Assert.False(nullKey.IsCurrent);
        Assert.Equal("parser-unavailable", nullKey.Code);

        var emptyKey = refused.Compare("   ");
        Assert.Equal(ParserFreshnessKind.Unavailable, emptyKey.Kind);
        Assert.False(emptyKey.IsCurrent);
        Assert.Equal("parser-unavailable", emptyKey.Code);
    }

    [Fact]
    public void CompareTrialCheckpointsExemptsOnlyAfterGuessRootsFlipWhenBeforeMatchesAndRefused()
    {
        var plain = EffectiveParserKey.FromDigest(_rawDigest, false);
        var refused = EffectiveParserKey.FromDigest(_rawDigest, true);
        const string guessRootsOffJson = """{"candidateGuessRootsOff":true}""";
        const string guessRootsNotRecordedJson = """{"candidateGuessRootsOff":false}""";

        // Matching before + setting-flipped after + refused + recorded flip => Match.
        var exempted = refused.CompareTrialCheckpoints(
            [(false, refused.Value), (true, plain.Value)],
            guessRootsOffJson);
        Assert.Equal(ParserFreshnessKind.Match, exempted.Kind);
        Assert.True(exempted.IsCurrent);

        // Refusal off on live project => no exemption.
        var notRefused = plain.CompareTrialCheckpoints(
            [(false, plain.Value), (true, refused.Value)],
            guessRootsOffJson);
        Assert.Equal(ParserFreshnessKind.SettingOnlyChanged, notRefused.Kind);

        // Before does not match current => no exemption.
        var beforeMismatch = refused.CompareTrialCheckpoints(
            [(false, plain.Value), (true, plain.Value)],
            guessRootsOffJson);
        Assert.Equal(ParserFreshnessKind.SettingOnlyChanged, beforeMismatch.Kind);

        // Only after may carry the exemption; before differing is stale even when after matches.
        var beforeFlippedOnly = refused.CompareTrialCheckpoints(
            [(false, plain.Value), (true, refused.Value)],
            guessRootsOffJson);
        Assert.Equal(ParserFreshnessKind.SettingOnlyChanged, beforeFlippedOnly.Kind);

        // Missing or false candidateGuessRootsOff => no exemption.
        var missingFlag = refused.CompareTrialCheckpoints(
            [(false, refused.Value), (true, plain.Value)],
            null);
        Assert.Equal(ParserFreshnessKind.SettingOnlyChanged, missingFlag.Kind);
        var falseFlag = refused.CompareTrialCheckpoints(
            [(false, refused.Value), (true, plain.Value)],
            guessRootsNotRecordedJson);
        Assert.Equal(ParserFreshnessKind.SettingOnlyChanged, falseFlag.Kind);

        // Executable change is never exempted by candidateGuessRootsOff.
        var binaryMismatch = refused.CompareTrialCheckpoints(
            [(false, refused.Value), (true, _otherDigest)],
            guessRootsOffJson);
        Assert.Equal(ParserFreshnessKind.ParserChanged, binaryMismatch.Kind);

        // Before binary change + after matching still reports ParserChanged.
        var beforeBinaryMismatch = refused.CompareTrialCheckpoints(
            [(false, _otherDigest), (true, refused.Value)],
            guessRootsOffJson);
        Assert.Equal(ParserFreshnessKind.ParserChanged, beforeBinaryMismatch.Kind);

        // No non-empty digests => Unavailable.
        var empty = refused.CompareTrialCheckpoints([(false, null), (true, "")], guessRootsOffJson);
        Assert.Equal(ParserFreshnessKind.Unavailable, empty.Kind);

        // Empty before digest with matching after digest stays Match (caller handles NoBeforeRun semantics).
        var noBeforeRun = refused.CompareTrialCheckpoints([(false, null), (true, refused.Value)], null);
        Assert.Equal(ParserFreshnessKind.Match, noBeforeRun.Kind);
    }

    [Fact]
    public void ForProjectUsesHeldSettingAndFileDigest()
    {
        var project = Path.Combine(_folder, "Sample.fwdata");
        File.WriteAllText(project, "<languageproject />");
        Assert.Equal(_rawDigest, EffectiveParserKey.ForProject(project, _parser).Value);

        using (ListedStemGuesses.Hold(project))
        {
            File.WriteAllText(Path.ChangeExtension(project, ".motif.toml"),
                "[parser]\nrefuse-listed-stem-guesses = true\n");
            Assert.Equal(_rawDigest, EffectiveParserKey.ForProject(project, _parser).Value);
        }

        Assert.Equal(
            EffectiveParserKey.FromDigest(_rawDigest, true).Value,
            EffectiveParserKey.ForProject(project, _parser).Value);
    }
}
