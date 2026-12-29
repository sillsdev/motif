using System.Globalization;
using SIL.LCModel;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Host.HandAnalysis;

/// <summary>What the project says a word type is, when it is not a word to analyse.</summary>
/// <param name="Key">The <see cref="WordTypeKey"/> of the word.</param>
/// <param name="Form">The word as the Note names it, or as FieldWorks holds it.</param>
/// <param name="Category">The wire name of a <see cref="DispositionCategory"/>.</param>
/// <param name="Evidence">The recorded reason, or where the disposition comes from.</param>
/// <param name="Intended">The intended form of a misspelling.</param>
/// <param name="ByAgent">Whether an agent decided.</param>
/// <param name="When">When the Note recorded the decision, in UTC ISO-8601 format, or empty for FieldWorks spelling status.</param>
public sealed record ProjectDisposition(string Key, string Form, string Category, string Evidence, string? Intended,
    bool ByAgent, string When = "")
{
    /// <summary>The wire disposition shape for <c>disposition show</c> and <c>list</c>.</summary>
    public WordTypeDisposition ToWire() => new(Key, Form, Category, Evidence, Intended,
        ByAgent ? ProjectDispositions.AgentName : ProjectDispositions.PersonName, When);
}

/// <summary>The standing dispositions and ended history read from a saved project.</summary>
public sealed record ProjectDispositionSet(
    IReadOnlyDictionary<string, ProjectDisposition> Standing,
    IReadOnlyDictionary<string, IReadOnlyList<EndedWordTypeDisposition>> History);

/// <summary>
/// The word type dispositions of the saved project: the decisions Motif's Notes record, and FieldWorks' spelling status.
/// A person's decision stands over an agent's, then the newest, then the later paragraph.
/// </summary>
public static class ProjectDispositions
{
    /// <summary>The recorder label for a person's decision.</summary>
    public const string PersonName = "person";

    /// <summary>The recorder label for an agent's decision.</summary>
    public const string AgentName = "Motif assistant";

    private sealed record Said(long When, int Order, ProjectDisposition? Disposition, string WhenText, string? Reason, bool ByAgent);

    /// <summary>Every word type that has a disposition, by its key.</summary>
    public static IReadOnlyDictionary<string, ProjectDisposition> Read(LcmCache cache) =>
        ReadCore(cache, withHistory: false).Standing;

    /// <summary>Every word type's standing disposition and the earlier notes that no longer stand, newest first.</summary>
    public static ProjectDispositionSet ReadWithHistory(LcmCache cache) =>
        ReadCore(cache, withHistory: true);

    /// <summary>The keys of <paramref name="forms"/> whose standing disposition is a misspelling or a non-word.</summary>
    public static HashSet<string> MisspelledKeys(IReadOnlyDictionary<string, ProjectDisposition> dispositions,
        IEnumerable<string> forms)
    {
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(forms);
        var misspelling = DispositionCategories.Wire(DispositionCategory.Misspelling);
        var nonWord = DispositionCategories.Wire(DispositionCategory.NonWord);
        var marked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in forms)
        {
            var key = WordTypeKey.Of(form);
            if (dispositions.TryGetValue(key, out var standing) &&
                (standing.Category == misspelling || standing.Category == nonWord))
                marked.Add(key);
        }
        return marked;
    }

    private static ProjectDispositionSet ReadCore(LcmCache cache, bool withHistory)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var people = new Dictionary<string, Said>(StringComparer.Ordinal);
        var agents = new Dictionary<string, Said>(StringComparer.Ordinal);
        var notes = withHistory ? new Dictionary<string, List<Said>>(StringComparer.Ordinal) : null;
        var order = 0;
        foreach (var note in MotifNote.All(cache))
        {
            if (MotifNote.Fields(note) is not { } field || field("Word") is not { } word ||
                MotifNote.Time(field("When")) is not { } time) continue;
            var decision = field("Decision");
            var withdrawn = decision == MotifTags.NameOf(MotifTagKind.Withdrawn);
            var category = CategoryOf(decision);
            // A withdrawal that names a reading takes back that evaluation only.
            if (category is null && (!withdrawn || field("Reading") is not null)) continue;
            var byAgent = field("Decided by") == "an agent";
            var key = WordTypeKey.Of(word);
            var whenText = field("When")!;
            var reason = field("Reason");
            var said = new Said(time.ToUnixTimeSeconds(), order++, withdrawn ? null : new(key, word,
                DispositionCategories.Wire(category!.Value),
                reason ?? "Recorded in the project on " + whenText + ".",
                field("Intended form"), byAgent, whenText), whenText, reason, byAgent);
            Keep(byAgent ? agents : people, key, said);
            if (notes is not null)
            {
                if (!notes.TryGetValue(key, out var list)) notes[key] = list = [];
                list.Add(said);
            }
        }

        var result = new Dictionary<string, ProjectDisposition>(StringComparer.Ordinal);
        var winners = withHistory ? new Dictionary<string, Said>(StringComparer.Ordinal) : null;
        foreach (var key in people.Keys.Union(agents.Keys, StringComparer.Ordinal))
        {
            var person = people.GetValueOrDefault(key);
            var agent = agents.GetValueOrDefault(key);
            // A person's withdrawal also takes back what an agent had said by then.
            var winner = person is not null && (person.Disposition is not null || agent is null || agent.When <= person.When)
                ? person : agent;
            if (winners is not null && winner is not null) winners[key] = winner;
            if (winner?.Disposition is { } standing) result[key] = standing;
        }
        var (clearedBySpelling, overriddenBySpelling) = Spelling(cache, result, people, withHistory);
        if (!withHistory) return new(result, new Dictionary<string, IReadOnlyList<EndedWordTypeDisposition>>());

        var history = new Dictionary<string, IReadOnlyList<EndedWordTypeDisposition>>(StringComparer.Ordinal);
        foreach (var (key, list) in notes!)
        {
            var ended = BuildHistory(list, winners![key], clearedBySpelling?.Contains(key) == true,
                overriddenBySpelling?.Contains(key) == true);
            if (ended.Count > 0) history[key] = ended;
        }
        return new(result, history);
    }

    private static List<EndedWordTypeDisposition> BuildHistory(List<Said> notes, Said winner,
        bool clearedBySpelling, bool overriddenBySpelling)
    {
        var ended = new List<(long When, int Order, EndedWordTypeDisposition Item)>();
        var personWinner = notes.Where(note => !note.ByAgent).MaxBy(note => (note.When, note.Order));
        var agentWinner = notes.Where(note => note.ByAgent).MaxBy(note => (note.When, note.Order));
        foreach (var note in notes)
        {
            if (note.Disposition is not { } disposition) continue;
            if (ReferenceEquals(note, winner))
            {
                if (clearedBySpelling)
                    ended.Add((long.MaxValue, int.MaxValue, new(disposition.ToWire(), "cleared", "", PersonName,
                        "Marked correct in FieldWorks.")));
                else if (overriddenBySpelling)
                    ended.Add((long.MaxValue, int.MaxValue, new(disposition.ToWire(), "replaced", "", PersonName,
                        "Marked incorrect in FieldWorks.")));
                continue;
            }
            var (kind, by, at, reason) = EndOf(note, winner, personWinner, agentWinner);
            ended.Add((note.When, note.Order, new(disposition.ToWire(), kind, at, by, reason)));
        }
        ended.Sort((a, b) => b.When != a.When ? b.When.CompareTo(a.When) : b.Order.CompareTo(a.Order));
        return [.. ended.Select(entry => entry.Item)];
    }

    private static (string Kind, string By, string At, string? Reason) EndOf(Said note, Said winner,
        Said? personWinner, Said? agentWinner)
    {
        var sameAuthor = note.ByAgent ? agentWinner : personWinner;
        // A withdrawal by the same author or a person's withdrawal that overrides an agent counts as cleared.
        if (winner.Disposition is null && (winner.ByAgent == note.ByAgent || !winner.ByAgent))
            return ("cleared", winner.ByAgent ? AgentName : PersonName, winner.WhenText, winner.Reason);
        if (sameAuthor is { Disposition: null } && !ReferenceEquals(sameAuthor, note) && sameAuthor.When >= note.When)
            return ("cleared", sameAuthor.ByAgent ? AgentName : PersonName, sameAuthor.WhenText, sameAuthor.Reason);
        return ("replaced", winner.ByAgent ? AgentName : PersonName, winner.WhenText, null);
    }

    // A person's FieldWorks mark: incorrect outranks an agent's Note; correct clears a misspelling.
    private static (HashSet<string>? Cleared, HashSet<string>? Overridden) Spelling(LcmCache cache,
        Dictionary<string, ProjectDisposition> result, Dictionary<string, Said> people, bool trackHistory)
    {
        var misspelling = DispositionCategories.Wire(DispositionCategory.Misspelling);
        HashSet<string>? cleared = trackHistory ? new HashSet<string>(StringComparer.Ordinal) : null;
        HashSet<string>? overridden = trackHistory ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
        {
            var status = wordform.SpellingStatus;
            if (status is not ((int)SpellingStatusStates.incorrect or (int)SpellingStatusStates.correct)) continue;
            foreach (var ws in wordform.Form.AvailableWritingSystemIds)
            {
                if (wordform.Form.get_String(ws)?.Text is not { Length: > 0 } text) continue;
                var key = WordTypeKey.Of(text);
                if (status == (int)SpellingStatusStates.incorrect)
                {
                    if (people.ContainsKey(key)) continue;
                    if (!result.TryGetValue(key, out var existing) || existing.ByAgent)
                    {
                        if (existing is not null) overridden?.Add(key);
                        result[key] = new(key, text, misspelling, "Marked incorrect in FieldWorks.", null, false);
                    }
                }
                else if (result.GetValueOrDefault(key)?.Category == misspelling)
                {
                    result.Remove(key);
                    cleared?.Add(key);
                }
            }
        }
        return (cleared, overridden);
    }

    private static DispositionCategory? CategoryOf(string? decision) =>
        decision == MotifTags.NameOf(MotifTagKind.Misspelled) ? DispositionCategory.Misspelling
        : decision == MotifTags.NameOf(MotifTagKind.ForeignWord) ? DispositionCategory.OtherLanguage
        : decision == MotifTags.NameOf(MotifTagKind.Abbreviation) ? DispositionCategory.Abbreviation
        : decision == MotifTags.NameOf(MotifTagKind.Numeral) ? DispositionCategory.Numeral
        : decision == MotifTags.NameOf(MotifTagKind.NonWord) ? DispositionCategory.NonWord
        : null;

    private static void Keep(Dictionary<string, Said> newest, string key, Said said)
    {
        if (!newest.TryGetValue(key, out var held) || said.When >= held.When) newest[key] = said;
    }
}
