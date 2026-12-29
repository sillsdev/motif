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

    private sealed record Entry(string Signature, bool ByAgent, long When, MotifTagKind Kind, bool InProject);

    private readonly LcmCache _cache;
    private readonly Dictionary<string, List<Entry>> _entries = new(StringComparer.Ordinal);

    private DecisionStanding(LcmCache cache) => _cache = cache;

    /// <summary>Reads the Notes of every Motif Text, of every Source.</summary>
    public static DecisionStanding Read(LcmCache cache)
    {
        var standing = new DecisionStanding(cache);
        foreach (var text in cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances().Where(MotifGenre.Holds))
            foreach (var paragraph in text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>() ?? [])
                foreach (var note in paragraph.SegmentsOS.SelectMany(segment => segment.NotesOS))
                    foreach (var ws in note.Content.AvailableWritingSystemIds)
                        standing.Add(note.Content.get_String(ws).Text);
        return standing;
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

    /// <summary>Why the decision is not written, or null when it is; a written one then counts for those after it.</summary>
    public MotifDecisionState? Judge(MotifDecision decision, IWfiWordform? wordform)
    {
        if (decision.Decision == MotifTagKind.Misspelled)
            return wordform?.SpellingStatus == (int)SpellingStatusStates.correct ? MotifDecisionState.PersonDecided : null;
        if (decision.Decision is not (MotifTagKind.RightReading or MotifTagKind.WrongReading or MotifTagKind.Withdrawn) ||
            decision.Reading is not { } reading) return null;
        var word = Clean(Line(decision.Word));
        var signature = Signature(reading);
        var when = decision.When.ToUnixTimeSeconds();
        var entries = Entries(word, signature);
        if (entries.Any(entry => entry.ByAgent == decision.ByAgent && entry.When > when)) return MotifDecisionState.Outdated;
        var want = Opinion(decision.Decision.Value);
        var people = People(wordform, reading);
        var conflicting = people.Any(held => held.Opinion != want);
        if (decision.ByAgent)
        {
            var batch = entries.Where(entry => !entry.ByAgent && !entry.InProject).MaxBy(entry => entry.When);
            if (want != Opinions.noopinion && (conflicting ||
                    batch is not null && Opinion(batch.Kind) is var theirs && theirs != Opinions.noopinion && theirs != want))
                return MotifDecisionState.PersonDecided;
        }
        else if (conflicting && !(Written(word, signature, byAgent: false) is { } last && when > last.When &&
                     people.All(held => held.DefaultUser && held.Opinion == Opinion(last.Kind))))
            return MotifDecisionState.PersonDecided;
        entries.Add(new(signature, decision.ByAgent, when, decision.Decision.Value, false));
        return null;
    }

    /// <summary>The opinion of the person or the assistant that Motif wrote and that is unchanged, or null.</summary>
    public Opinions? Unchanged(string word, ParseAnalysis reading, bool byAgent, ICmAgent? agent, IWfiAnalysis analysis)
    {
        if (agent is null || Written(Clean(Line(word)), Signature(reading), byAgent) is not { } last) return null;
        var opinion = analysis.GetAgentOpinion(agent);
        return opinion != Opinions.noopinion && opinion == Opinion(last.Kind) ? opinion : null;
    }

    private static Opinions Opinion(MotifTagKind kind) => kind switch
    {
        MotifTagKind.RightReading => Opinions.approves,
        MotifTagKind.WrongReading => Opinions.disapproves,
        _ => Opinions.noopinion,
    };

    private Entry? Written(string word, string signature, bool byAgent) => Entries(word, signature)
        .Where(entry => entry.InProject && entry.ByAgent == byAgent).MaxBy(entry => entry.When);

    private List<Entry> Entries(string word, string signature)
    {
        var key = word + "\n" + signature;
        if (!_entries.TryGetValue(key, out var list)) _entries[key] = list = [];
        return list;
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
        string? Field(string name) =>
            lines.FirstOrDefault(line => line.StartsWith(name + ": ", StringComparison.Ordinal))?[(name.Length + 2)..];
        var kind = Enum.GetValues<MotifTagKind>().Cast<MotifTagKind?>()
            .SingleOrDefault(item => MotifTags.NameOf(item!.Value) == Field("Decision"));
        if (kind is null || Field("Word") is not { } word || Field("Reading") is not { } reading ||
            !DateTimeOffset.TryParseExact(Field("When"), TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var when)) return;
        var signature = Clean(reading);
        Entries(Clean(word), signature).Add(new(signature, Field("Decided by") == "an agent", when.ToUnixTimeSeconds(),
            kind.Value, true));
    }
}
