using SIL.LCModel;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Decisions;

/// <summary>
/// What already stands in the project: a person's opinion or spelling status, and the decisions Motif's Notes record.
/// A person's own opinion is never replaced, and an older decision never replaces a newer one.
/// </summary>
internal sealed class DecisionStanding
{
    private readonly record struct Said(long When, MotifTagKind Kind);

    // Only the newest of each is kept, so a word decided thousands of times costs no more to judge.
    private sealed class Known
    {
        public readonly Said?[] Newest = new Said?[2];
        public readonly Said?[] Written = new Said?[2];
        public Said? InBatchByPerson;
        public long? Withdrawn;
    }

    private readonly LcmCache _cache;
    private readonly Dictionary<string, Known> _readings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _spelled = new(StringComparer.Ordinal);

    private readonly HashSet<string> _recorded = new(StringComparer.Ordinal);

    private DecisionStanding(LcmCache cache) => _cache = cache;

    /// <summary>Reads the Notes of every Motif Text, of every Source, in the Genre or not.</summary>
    public static DecisionStanding Read(LcmCache cache)
    {
        var standing = new DecisionStanding(cache);
        foreach (var note in MotifNote.AllParsed(cache)) standing.Add(note);
        return standing;
    }

    /// <summary>Whether a Note of any Source records the same word, kind, decider, time, reading and intended form.</summary>
    public bool Records(MotifDecision decision) =>
        _recorded.Contains(MotifNote.Identity(MotifDecisionComposer.Note(decision))!);

    /// <summary>A person's withdrawal in the batch, which bars every older decision about its word and reading.</summary>
    public void Bar(MotifDecision decision)
    {
        if (decision is { Decision: MotifTagKind.Withdrawn, ByAgent: false, Reading: { } reading })
            Bar(At(MotifNote.Clean(MotifNote.SanitizeLine(decision.Word)), MotifNote.ReadingSignature(reading)),
                decision.When.ToUnixTimeSeconds());
    }

    /// <summary>Why the decision is not written, or null when it is; a written one then counts for those after it.</summary>
    public MotifDecisionState? Judge(MotifDecision decision, IWfiWordform? wordform)
    {
        if (decision.Decision == MotifTagKind.Misspelled)
        {
            var status = wordform?.SpellingStatus;
            if (status == (int)SpellingStatusStates.correct) return MotifDecisionState.PersonDecided;
            // Motif set it for a decision no older than this one, so a person has since set it back.
            return !decision.ByAgent && status != (int)SpellingStatusStates.incorrect &&
                _spelled.TryGetValue(MotifNote.Clean(MotifNote.SanitizeLine(decision.Word)), out var set) &&
                set >= decision.When.ToUnixTimeSeconds() ? MotifDecisionState.PersonDecided : null;
        }
        if (decision.Decision is not (MotifTagKind.RightReading or MotifTagKind.WrongReading or MotifTagKind.Withdrawn) ||
            decision.Reading is not { } reading) return null;
        var word = MotifNote.Clean(MotifNote.SanitizeLine(decision.Word));
        var signature = MotifNote.ReadingSignature(reading);
        var when = decision.When.ToUnixTimeSeconds();
        var known = At(word, signature);
        var decider = decision.ByAgent ? 1 : 0;
        if (known.Withdrawn > when || known.Newest[decider]?.When > when) return MotifDecisionState.Outdated;
        var want = Opinion(decision.Decision.Value);
        var people = People(wordform, reading);
        var conflicting = people.Any(held => held.Opinion != want);
        if (decision.ByAgent)
        {
            if (want != Opinions.noopinion && (conflicting || known.InBatchByPerson is { } batch &&
                    Opinion(batch.Kind) is var theirs && theirs != Opinions.noopinion && theirs != want))
                return MotifDecisionState.PersonDecided;
        }
        else if (conflicting && !(known.Written[0] is { } last && when > last.When &&
                     people.All(held => held.DefaultUser && held.Opinion == Opinion(last.Kind))))
            return MotifDecisionState.PersonDecided;
        var said = new Said(when, decision.Decision.Value);
        Keep(ref known.Newest[decider], said);
        if (!decision.ByAgent) Keep(ref known.InBatchByPerson, said);
        return null;
    }

    /// <summary>The opinion of the person or the assistant that Motif wrote and that is unchanged, or null.</summary>
    public Opinions? Unchanged(string word, ParseAnalysis reading, bool byAgent, ICmAgent? agent, IWfiAnalysis analysis)
    {
        if (agent is null || At(MotifNote.Clean(MotifNote.SanitizeLine(word)), MotifNote.ReadingSignature(reading))
                .Written[byAgent ? 1 : 0] is not { } last)
            return null;
        var opinion = analysis.GetAgentOpinion(agent);
        return opinion != Opinions.noopinion && opinion == Opinion(last.Kind) ? opinion : null;
    }

    private static Opinions Opinion(MotifTagKind kind) => kind switch
    {
        MotifTagKind.RightReading => Opinions.approves,
        MotifTagKind.WrongReading => Opinions.disapproves,
        _ => Opinions.noopinion,
    };

    /// <summary>Oldest first, so the last counts: by the time it was made, and at one time the later row.</summary>
    public static IEnumerable<T> OldestFirst<T>(IEnumerable<T> items, Func<T, MotifDecision> decision) =>
        items.OrderBy(item => decision(item).When);

    private static void Keep(ref Said? newest, Said said)
    {
        if (newest is not { } held || said.When >= held.When) newest = said;
    }

    private static void Bar(Known known, long when)
    {
        if (!(known.Withdrawn >= when)) known.Withdrawn = when;
    }

    private Known At(string word, string signature)
    {
        var key = word + "\n" + signature;
        if (!_readings.TryGetValue(key, out var known)) _readings[key] = known = new();
        return known;
    }

    private IReadOnlyList<(bool DefaultUser, Opinions Opinion)> People(IWfiWordform? wordform, ParseAnalysis reading)
    {
        if (wordform is null) return [];
        var user = _cache.LangProject.DefaultUserAgent;
        ICmAgent[] people = [user, .. _cache.LangProject.AnalyzingAgentsOC.Where(agent => agent.Human && agent != user)];
        return [.. wordform.AnalysesOC.Where(item => AnalysisChangeComposer.Matches(item, reading))
            .SelectMany(analysis => people.Select(agent => (agent == user, analysis.GetAgentOpinion(agent))))
            .Where(held => held.Item2 != Opinions.noopinion)];
    }

    private void Add(ParsedMotifNote parsed)
    {
        _recorded.Add(parsed.IdentityKey());
        if (parsed.Decision is not { } kind || parsed.Word is not { } word || parsed.When is not { } time) return;
        var when = time.ToUnixTimeSeconds();
        var cleanedWord = MotifNote.Clean(word);
        if (kind == MotifTagKind.Misspelled && !parsed.ByAgent && !(_spelled.GetValueOrDefault(cleanedWord, when) > when))
            _spelled[cleanedWord] = when;
        if (parsed.Reading is not { } reading) return;
        var known = At(cleanedWord, MotifNote.Clean(reading));
        var decider = parsed.ByAgent ? 1 : 0;
        Keep(ref known.Newest[decider], new(when, kind));
        Keep(ref known.Written[decider], new(when, kind));
        if (kind == MotifTagKind.Withdrawn && !parsed.ByAgent) Bar(known, when);
    }
}
