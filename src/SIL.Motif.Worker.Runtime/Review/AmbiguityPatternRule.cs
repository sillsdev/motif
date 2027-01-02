using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// The one rule for whether an approved ambiguity pattern excuses a double: the readings the word has after the change
/// each occur once and reduce, by <see cref="GuidePatternMatcher"/>, to a pattern's forms, and no analysis of the word is
/// disapproved by a person or carries an Agent Disapproval.
/// </summary>
internal static class AmbiguityPatternRule
{
    /// <summary>The limitation named when the Baseline's patterns could not be read: every double then stays flagged.</summary>
    internal const string PatternsUnavailable = "patterns-unavailable";

    /// <summary>When set, supplies the matcher <see cref="Load"/> returns without opening the Baseline copy.</summary>
    internal static readonly AsyncLocal<GuidePatternMatcher?> PatternsForTests = new();

    /// <summary>
    /// The current Baseline's approved ambiguity patterns, never the Trial copy's, so a Proposal cannot excuse its own
    /// doubles; <c>Failed</c> when a Baseline is recorded and cannot be read.
    /// </summary>
    internal static (GuidePatternMatcher? Patterns, bool Failed) Load(MotifDatabase database, string projectKey,
        BaselineRecord? shared = null, Func<LcmCache, GuideLinkIndex>? indexOf = null)
    {
        if (PatternsForTests.Value is { } injected) return (injected.Counting == 0 ? null : injected, false);
        try
        {
            // No Baseline record means no patterns to read; a record whose copy is gone is a failed read.
            if ((shared ?? new BaselineRepository(database).GetCurrent(projectKey)) is not { } baseline) return (null, false);
            if (!File.Exists(baseline.FwDataPath) && !Directory.Exists(baseline.FwDataPath)) return (null, true);
            using var reader = BaselineReadScope.Open(baseline.FwDataPath);
            var patterns = GuidePatternMatcher.Build(reader.Cache, (indexOf ?? GuideLinkIndex.Build)(reader.Cache));
            return (patterns.Counting == 0 ? null : patterns, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // LCM can fail in many ways; no pattern then covers a word, so every double stays flagged, visibly.
            return (null, true);
        }
    }

    /// <summary>The pattern <paramref name="form"/>'s readings after the change fit, or null when none does.</summary>
    internal static ReadingPatternCover? Excuse(ReadingDeltaForm form, GuidePatternMatcher patterns, bool disapproved)
    {
        // A repeated copy of a reading is a double no pattern names.
        if (form.AfterReadings.Count < 2 || form.AfterCount != form.AfterReadings.Count) return null;
        return Covering(patterns, form.AfterReadings).FirstOrDefault() is not { } found ? null
            : new ReadingPatternCover(CanonicalId.FromGuid(found.Id).Value, found.Name,
                CanonicalId.FromGuid(found.Section).Value, disapproved);
    }

    /// <summary>Every pattern whose forms the readings reduce to, in id order.</summary>
    internal static IReadOnlyList<GdrPattern> Covering(GuidePatternMatcher patterns, IReadOnlyList<ReadingSignature> readings) =>
        [.. patterns.Cover([.. readings.Select(WordReadingOf)]).OrderBy(pattern => pattern.Id)];

    // A Trial Reading as the read side's reading: identity only, so no morph has a recorded place.
    internal static WordReading WordReadingOf(ReadingSignature reading) =>
        new([.. reading.Morphemes.Select(morpheme => new ReadingMorph(morpheme.AllomorphId ?? "", morpheme.MsaId ?? "", "", MorphPlace.NotRecorded,
            Entry: morpheme.EntryId, Kind: (morpheme.IsStem ? MorphKinds.Stem : MorphKinds.Inflectional)))]);

    /// <summary>Whether the opinions on a word's spellings stop a pattern excusing it: any person's Disapproved, or an Agent Disapproval on a reading no person approved.</summary>
    internal static bool Disputed(IEnumerable<WordOpinions> spellings)
    {
        var all = spellings.ToArray();
        if (all.Any(opinions => !opinions.HumanDisapproved.IsDefaultOrEmpty)) return true;
        var approved = all.SelectMany(opinions => opinions.HumanApproved.IsDefaultOrEmpty ? [] : opinions.HumanApproved).Select(item => item.SenseFree()).ToHashSet();
        return all.SelectMany(opinions => opinions.AssistantDisapproved.IsDefaultOrEmpty ? [] : opinions.AssistantDisapproved)
            .Any(agentDisapproved => !approved.Contains(agentDisapproved.SenseFree()));
    }

    // A case-expanded word is also held to a disapproval stored on its lower-case spelling.
    internal static IEnumerable<string> Spellings(string word)
    {
        yield return word.Normalize(NormalizationForm.FormD);
        yield return word.ToLowerInvariant().Normalize(NormalizationForm.FormD);
    }

    /// <summary>The project's opinions about each word, with the Answers held about words the project does not hold.</summary>
    internal static Func<string, WordOpinions> OpinionsOf(MotifDatabase database, AnalysisOpinionSet opinions,
        IReadOnlyCollection<string> wordsNfd)
    {
        var kept = new CorpusWordOpinionRepository(database).Standing(wordsNfd);
        return word => WithStored(opinions.For(word), kept.GetValueOrDefault(word));
    }

    private static WordOpinions WithStored(WordOpinions held, IReadOnlyList<CorpusWordOpinion>? stored)
    {
        if (stored is null) return held;
        ImmutableArray<ReadingSignature> Add(ImmutableArray<ReadingSignature> existing, string agent, string decision) => [.. existing,
            .. stored.Where(row => row.Agent == agent && row.Decision == decision)
                .Select(row => JsonSerializer.Deserialize<ReadingSignature>(row.Signature)).OfType<ReadingSignature>()];
        return held with
        {
            HumanApproved = Add(held.HumanApproved, CorpusWordOpinionAgents.Person, "approve"),
            HumanDisapproved = Add(held.HumanDisapproved, CorpusWordOpinionAgents.Person, "disapprove"),
            AssistantApproved = Add(held.AssistantApproved, CorpusWordOpinionAgents.Assistant, "approve"),
            AssistantDisapproved = Add(held.AssistantDisapproved, CorpusWordOpinionAgents.Assistant, "disapprove"),
        };
    }
}

/// <summary>The patterns and opinions a command reading the project more than once has loaded for all its parts.</summary>
internal sealed record SharedProjectReads(Func<(GuidePatternMatcher? Patterns, bool Failed)> Patterns, Func<AnalysisOpinionSet> Opinions);

/// <summary>Asks <see cref="AmbiguityPatternRule"/> about one word at a time, reading patterns and opinions only when needed.</summary>
internal sealed class PatternExcuses(MotifDatabase database, string projectKey, SharedProjectReads? shared = null)
{
    private (GuidePatternMatcher? Patterns, bool Failed)? _patterns;
    private AnalysisOpinionSet? _opinions;

    /// <summary>True once a word that might have been excused met patterns or opinions that could not be read.</summary>
    internal bool Unavailable { get; private set; }

    /// <summary>The pattern the word's readings after the change fit, with whether an opinion takes the word out of it.</summary>
    internal ReadingPatternCover? For(string word, string caseKey, ParseWordEvidence? after)
    {
        if (!TrialReviewEvidence.TryReadLexiconReadings(after, out var readings) || readings.Count < 2) return null;
        var (patterns, failed) = _patterns ??= shared?.Patterns() ?? AmbiguityPatternRule.Load(database, projectKey);
        if (failed) { Unavailable = true; return null; }
        if (patterns is null) return null;
        var form = ReadingDeltaBuilder.Compute([new ReadingDeltaInput(word, caseKey, false, [], readings)]).Single();
        if (AmbiguityPatternRule.Excuse(form, patterns, disapproved: false) is null) return null;
        try
        {
            _opinions ??= shared?.Opinions();
            if (_opinions is null)
            {
                using var reader = SavedProjectReader.Open(database, database.Project, CancellationToken.None);
                _opinions = AnalysisOpinionSet.Read(reader.Cache);
            }
            var spellings = AmbiguityPatternRule.Spellings(word).Distinct(StringComparer.Ordinal).ToArray();
            var opinionsOf = AmbiguityPatternRule.OpinionsOf(database, _opinions, spellings);
            return AmbiguityPatternRule.Excuse(form, patterns, AmbiguityPatternRule.Disputed(spellings.Select(opinionsOf)));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Unavailable = true;
            return null;
        }
    }
}
