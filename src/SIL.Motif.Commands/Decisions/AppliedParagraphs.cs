using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Decisions;

/// <summary>A paragraph an applied Proposal added, and the Text it added it to.</summary>
internal sealed record AppliedParagraph(CanonicalId Text, WrittenContent Content);

/// <summary>The paragraphs applied Proposals added, found by id so a row costs one look in each Text of its Source.</summary>
internal sealed class AppliedParagraphs(IReadOnlyDictionary<CanonicalId, AppliedParagraph> paragraphs)
{
    private readonly HashSet<CanonicalId> _texts =
        paragraphs.Values.Select(paragraph => paragraph.Text).ToHashSet(CanonicalId.ByGuid);
    private readonly Dictionary<string, CanonicalId[]> _ofSource = new(StringComparer.Ordinal);

    /// <summary>Every applied paragraph with its Text.</summary>
    public IReadOnlyList<MotifWritten> Written { get; } =
        paragraphs.Select(item => new MotifWritten(item.Value.Text, item.Key)).ToArray();

    /// <summary>The Notes of every applied paragraph.</summary>
    public IReadOnlyList<string> Notes { get; } =
        paragraphs.Values.SelectMany(paragraph => paragraph.Content.Notes).ToArray();

    // Lets a test bound the work of a lookup, which time cannot do reliably.
    internal long Looked { get; private set; }

    /// <summary>The applied paragraph of the Source's decision with that key, or null.</summary>
    public (CanonicalId Id, AppliedParagraph Paragraph)? Of(string source, string key)
    {
        if (!_ofSource.TryGetValue(source, out var texts))
            _ofSource[source] = texts = Enumerable.Range(1, _texts.Count + 1000)
                .Select(number => MotifTextComposer.TextIdentity(source, number)).Where(_texts.Contains).ToArray();
        foreach (var text in texts)
        {
            Looked++;
            var id = MotifTextComposer.ParagraphIdentity(text, key);
            if (paragraphs.TryGetValue(id, out var found)) return (id, found);
        }
        return null;
    }

    /// <summary>
    /// Whose the decision's id already is under one of the Sources, when an applied paragraph of it records another
    /// word, kind, decider, reading or intended form; else null.
    /// </summary>
    public string? OtherOwner(MotifDecision decision, IEnumerable<string> sources)
    {
        var mine = About(MotifDecisionComposer.Note(decision));
        foreach (var source in sources)
        {
            if (Of(source, decision.Key) is not { } found) continue;
            foreach (var note in found.Paragraph.Content.Notes.Select(About))
                if (note.Word is not null && note != mine)
                    return $"'{note.Word}', {note.Decision}, decided by {note.By}";
        }
        return null;
    }

    // What of a Note an id stands for; the time, reason, place and sentence may be added later.
    private static (string? Word, string? Decision, string? By, string? Reading, string? Intended) About(string note)
    {
        var lines = note.Split('\n', '\u2028');
        string? Field(string name) =>
            lines.FirstOrDefault(line => line.StartsWith(name + ": ", StringComparison.Ordinal))?[(name.Length + 2)..]
                is { } value ? DecisionStanding.Clean(value) : null;
        return (Field("Word"), Field("Decision"), Field("Decided by"), Field("Reading"), Field("Intended form"));
    }
}
