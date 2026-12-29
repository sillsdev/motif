using System.Globalization;
using System.Text;
using SIL.LCModel;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Decisions;

/// <summary>
/// What already stands in the project: a person's opinion or spelling status, and the decisions Motif's Notes record.
/// A person's own opinion is never replaced, and an older decision never replaces a newer one.
/// </summary>
internal sealed class DecisionStanding
{
    private const string FirstLine = "Motif decision";
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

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
        foreach (var text in cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances()
                     .Where(text => MotifGenre.Holds(text) || MotifGenre.Lost(text)))
            foreach (var paragraph in text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>() ?? [])
                foreach (var note in paragraph.SegmentsOS.SelectMany(segment => segment.NotesOS))
                    foreach (var ws in note.Content.AvailableWritingSystemIds)
                        standing.Add(note.Content.get_String(ws).Text);
        return standing;
    }

    /// <summary>Whether a Note of any Source records the same word, kind, decider, time, reading and intended form.</summary>
    public bool Records(MotifDecision decision) =>
        _recorded.Contains(Identity(MotifDecisionComposer.Note(decision))!);

    /// <summary>What <see cref="Records"/> compares of a Note, or null for a Note Motif did not write.</summary>
    public static string? Identity(string? note)
    {
        var lines = note?.Split('\n', '\u2028');
        if (lines is null || lines[0] != FirstLine) return null;
        return string.Join('\n', new[] { "Word", "Decision", "Decided by", "When", "Reading", "Intended form" }
            .Select(name => lines.FirstOrDefault(line => line.StartsWith(name + ": ", StringComparison.Ordinal))
                ?[(name.Length + 2)..] is { } value ? Clean(value) : ""));
    }

    /// <summary>The evaluation time as a Note writes it.</summary>
    public static string Time(DateTimeOffset when) => when.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>Free text on one line, so it cannot write a line of its own into a Note.</summary>
    public static string Line(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (var index = 0; index < span.Length; index++)
            span[index] = char.IsControl(source[index]) || source[index] is '\u2028' or '\u2029' ? ' ' : source[index];
    });

    public static string Clean(string text) => text.Trim().Normalize(NormalizationForm.FormD);

    public static string Morphs(ParseAnalysis reading) => string.Join("; ", reading.Morphs.Select(morph =>
    {
        static string Id(string name, string? id) =>
            id is null ? "" : $"{name}={CanonicalId.FromGuid(Guid.Parse(id)).Value} ";
        return (Id("allomorph", morph.Form) + Id("msa", morph.Msa) + Id("inflType", morph.InflType) +
            (morph.GuessedString is { } guessed ? "guessed=" + guessed : "")).TrimEnd();
    }));

    private static string Signature(ParseAnalysis reading) => Clean(Line(Morphs(reading)));

    /// <summary>A person's withdrawal in the batch, which bars every older decision about its word and reading.</summary>
    public void Bar(MotifDecision decision)
    {
        if (decision is { Decision: MotifTagKind.Withdrawn, ByAgent: false, Reading: { } reading })
            Bar(At(Clean(Line(decision.Word)), Signature(reading)), decision.When.ToUnixTimeSeconds());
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
                _spelled.TryGetValue(Clean(Line(decision.Word)), out var set) &&
                set >= decision.When.ToUnixTimeSeconds() ? MotifDecisionState.PersonDecided : null;
        }
        if (decision.Decision is not (MotifTagKind.RightReading or MotifTagKind.WrongReading or MotifTagKind.Withdrawn) ||
            decision.Reading is not { } reading) return null;
        var word = Clean(Line(decision.Word));
        var signature = Signature(reading);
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
        if (agent is null || At(Clean(Line(word)), Signature(reading)).Written[byAgent ? 1 : 0] is not { } last)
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

    // The first line of each name is the one Motif wrote; no free text can start a line.
    private void Add(string? note)
    {
        var lines = note?.Split('\n', '\u2028');
        if (lines is null || lines[0] != FirstLine) return;
        _recorded.Add(Identity(note)!);
        string? Field(string name) =>
            lines.FirstOrDefault(line => line.StartsWith(name + ": ", StringComparison.Ordinal))?[(name.Length + 2)..];
        var kind = Enum.GetValues<MotifTagKind>().Cast<MotifTagKind?>()
            .SingleOrDefault(item => MotifTags.NameOf(item!.Value) == Field("Decision"));
        if (kind is null || Field("Word") is not { } word ||
            !DateTimeOffset.TryParseExact(Field("When"), TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var time)) return;
        var byAgent = Field("Decided by") == "an agent";
        var when = time.ToUnixTimeSeconds();
        if (kind == MotifTagKind.Misspelled && !byAgent && !(_spelled.GetValueOrDefault(Clean(word), when) > when))
            _spelled[Clean(word)] = when;
        if (Field("Reading") is not { } reading) return;
        var known = At(Clean(word), Clean(reading));
        var decider = byAgent ? 1 : 0;
        Keep(ref known.Newest[decider], new(when, kind.Value));
        Keep(ref known.Written[decider], new(when, kind.Value));
        if (kind == MotifTagKind.Withdrawn && !byAgent) Bar(known, when);
    }
}
