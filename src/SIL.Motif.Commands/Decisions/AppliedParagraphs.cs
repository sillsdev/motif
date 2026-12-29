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
}
