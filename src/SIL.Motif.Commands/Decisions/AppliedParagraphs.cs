using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Decisions;

/// <summary>A paragraph an applied Proposal added, and the Text it added it to.</summary>
internal sealed record AppliedParagraph(CanonicalId Text, WrittenContent Content);

/// <summary>The paragraphs applied Proposals added, found by id so a row costs one look in each Text of its Source.</summary>
internal sealed class AppliedParagraphs(IReadOnlyDictionary<CanonicalId, AppliedParagraph> paragraphs)
{
    private readonly HashSet<CanonicalId> _texts =
        paragraphs.Values.Select(paragraph => paragraph.Text).ToHashSet(CanonicalId.ByGuid);
    private readonly Dictionary<string, CanonicalId[]> _ofSource = new(StringComparer.Ordinal);

    /// <summary>The paragraphs applied Proposals added, so one a person has since removed is not added again.</summary>
    public static Dictionary<CanonicalId, AppliedParagraph> ReadFrom(MotifDatabase database)
    {
        var written = new Dictionary<CanonicalId, AppliedParagraph>(CanonicalId.ByGuid);
        foreach (var record in new ProposalRepository(database).List(new ProposalListFilter(
                     ProposalLifecycle.ToWire(ProposalStatus.Applied), IncludeArchived: true)))
        {
            Proposal proposal;
            try { proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record)); }
            catch (ContractParseException) { continue; }
            foreach (var operation in proposal.Operations)
            {
                var textId = operation.Kind == LangProjectTextsOperationKinds.Create ? operation.EntityId
                    : operation.Kind == LangProjectTextsAppendOperationKinds.Append ? operation.Target : null;
                if (textId is not { } text || operation.After is not { } after ||
                    !after.TryGetProperty("genre", out _)) continue;
                var read = new Dictionary<string, JsonElement> { ["paragraphs"] = after.GetProperty("paragraphs") };
                if (after.TryGetProperty("analysisWs", out var analysisWs)) read["analysisWs"] = analysisWs;
                var payload = TextAppendPayload.Parse(JsonSerializer.SerializeToElement(read));
                foreach (var paragraph in payload.Paragraphs)
                    written[paragraph.Id] = new(text, new WrittenContent(paragraph.Text!, [], [],
                        paragraph.Segments.SelectMany(segment => segment.Notes).Select(note => note.Text).ToArray()));
            }
        }
        return written;
    }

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
            _ofSource[source] = texts = MotifNote.FindDecisionsTexts(source, _texts)
                .Select(slot => slot.Id).ToArray();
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
        var mine = MotifNote.Parse(MotifDecisionComposer.Note(decision))!;
        foreach (var source in sources)
        {
            if (Of(source, decision.Key) is not { } found) continue;
            foreach (var note in found.Paragraph.Content.Notes.Select(MotifNote.Parse))
            {
                if (note is null || note.HasSameOwner(mine)) continue;
                var owner = note.Owner();
                if (owner.Word is not null)
                    return $"'{owner.Word}', {owner.Decision}, decided by {owner.DecidedBy}";
            }
        }
        return null;
    }
}
