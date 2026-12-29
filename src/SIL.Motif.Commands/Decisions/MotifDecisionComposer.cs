using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Decisions;

/// <summary>One decision about a word.</summary>
/// <param name="Key">Says what the decision records and never changes; a changed decision has a new key.</param>
/// <param name="Word">The decided word.</param>
/// <param name="Decision">The tag the word gets, or null when the word is undecided.</param>
/// <param name="ByAgent">Whether an agent decided, not a person.</param>
/// <param name="When">When it was decided.</param>
/// <param name="Sentence">The sentence read, for a right, wrong or withdrawn reading; else the bare word is written.</param>
/// <param name="Occurrence">Which occurrence of the word in the sentence, from 0.</param>
/// <param name="Reading">The reading that is right or wrong.</param>
/// <param name="IntendedForm">The intended spelling of a misspelling.</param>
/// <param name="Reason">Why.</param>
/// <param name="Place">Where in the Source.</param>
/// <param name="SentencePicked">Whether Motif picked the sentence and the decider did not read it.</param>
public sealed record MotifDecision(string Key, string Word, MotifTagKind? Decision, bool ByAgent, DateTimeOffset When,
    string? Sentence = null, int Occurrence = 0, ParseAnalysis? Reading = null, string? IntendedForm = null,
    string? Reason = null, string? Place = null, bool SentencePicked = false);

/// <summary>A paragraph Motif wrote, and the Text it wrote it in.</summary>
public sealed record MotifWritten(CanonicalId Text, CanonicalId Paragraph);

/// <summary>The decisions of one Source.</summary>
/// <param name="Source">The Source's name.</param>
/// <param name="WritingSystem">The vernacular writing system of the words.</param>
/// <param name="Decisions">The decisions.</param>
/// <param name="AnalysisWritingSystem">The writing system of the Notes; the project default when null.</param>
/// <param name="WrittenBefore">What Motif has written; a paragraph of these the project lacks was removed by a person.</param>
public sealed record MotifDecisionIntent(string Source, string WritingSystem, IReadOnlyList<MotifDecision> Decisions,
    string? AnalysisWritingSystem = null, IReadOnlyList<MotifWritten>? WrittenBefore = null);

/// <summary>What composing did about one decision.</summary>
public enum MotifDecisionState
{
    /// <summary>The operations write it.</summary>
    Written,

    /// <summary>The project holds its paragraph and tag as written.</summary>
    AlreadyThere,

    /// <summary>A person changed its paragraph, Note or tag, so nothing more is written for it.</summary>
    Held,

    /// <summary>A person removed its paragraph, so it stays removed.</summary>
    Gone,

    /// <summary>An undecided word, which writes nothing and stays in the counts.</summary>
    Undecided,

    /// <summary>It cannot be written as given.</summary>
    Refused,
}

/// <summary>The answer for one decision.</summary>
/// <param name="Key">The decision's key.</param>
/// <param name="State">What composing did.</param>
/// <param name="Why">What differs, or why it is refused.</param>
/// <param name="DiffersFromPerson">Whether an agent's reading decision is the opposite of a person's.</param>
public sealed record MotifDecisionAnswer(string Key, MotifDecisionState State, string? Why = null,
    bool DiffersFromPerson = false);

/// <summary>What composing a Source's decisions answers, counts first.</summary>
/// <param name="Counts">How many decisions got each answer.</param>
/// <param name="Held">The keys of the held decisions.</param>
/// <param name="Gone">The keys of the decisions a person removed.</param>
/// <param name="Notices">What else the caller says once.</param>
/// <param name="Answers">One answer per decision, in intent order.</param>
/// <param name="Written">The paragraphs the operations add.</param>
/// <param name="Operations">The operations of one Proposal.</param>
public sealed record MotifDecisionPlan(IReadOnlyDictionary<MotifDecisionState, int> Counts, IReadOnlyList<string> Held,
    IReadOnlyList<string> Gone, IReadOnlyList<string> Notices, IReadOnlyList<MotifDecisionAnswer> Answers,
    IReadOnlyList<MotifWritten> Written, IReadOnlyList<OperationEnvelope> Operations);

/// <summary>
/// Composes decisions about words (ADR 0024, D16 and D17): each is a paragraph in the Source's Decisions Text, with a
/// tag on the word, a Note that says who decided, and for a reading the decider's evaluation of the analysis.
/// </summary>
public static class MotifDecisionComposer
{
    /// <summary>A Decisions Text holds no more paragraphs than this.</summary>
    public const int ParagraphsPerText = 2000;

    /// <summary>The name of the Source's Decisions Text with that number.</summary>
    public static string Title(string source, int number) => number == 1
        ? $"Motif · Decisions · {source}"
        : string.Create(CultureInfo.InvariantCulture, $"Motif · Decisions · {source} {number}");

    /// <summary>The operations that write the intent's new decisions, and an answer for every decision.</summary>
    /// <param name="cache">The project.</param>
    /// <param name="scratch">A disposable copy with the same wordforms and writing-system definitions.</param>
    /// <param name="intent">The decisions.</param>
    public static MotifDecisionPlan Build(LcmCache cache, LcmCache scratch, MotifDecisionIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(scratch);
        ArgumentNullException.ThrowIfNull(intent);
        var decisions = intent.Decisions;
        if (decisions.Select(decision => decision.Key).Distinct(StringComparer.Ordinal).Count() != decisions.Count)
            throw new ArgumentException("Two decisions have the same key.", nameof(intent));
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var writtenTexts = (intent.WrittenBefore ?? []).Select(item => item.Text).ToHashSet(CanonicalId.ByGuid);
        var writtenBefore = (intent.WrittenBefore ?? []).Select(item => item.Paragraph).ToHashSet(CanonicalId.ByGuid);
        CanonicalId TextId(int number) => MotifTextComposer.TextIdentity(intent.Source, number);
        bool Exists(CanonicalId id) => repository.IsValidObjectId(id.ToGuid());

        var last = 0;
        while (Exists(TextId(last + 1)) || writtenTexts.Contains(TextId(last + 1))) last++;

        var answers = new MotifDecisionAnswer[decisions.Count];
        var present = new SortedDictionary<int, List<int>>();
        var fresh = new List<int>();
        for (var index = 0; index < decisions.Count; index++)
        {
            var decision = decisions[index];
            if (decision.Decision is null)
            {
                answers[index] = new(decision.Key, MotifDecisionState.Undecided);
                continue;
            }
            if (Problem(repository, decision) is { } problem)
            {
                answers[index] = new(decision.Key, MotifDecisionState.Refused, problem);
                continue;
            }
            var numbers = Enumerable.Range(1, last);
            var held = numbers.FirstOrDefault(number =>
                Exists(MotifTextComposer.ParagraphIdentity(TextId(number), decision.Key)));
            if (held > 0)
            {
                if (!present.TryGetValue(held, out var list)) present[held] = list = [];
                list.Add(index);
            }
            else if (numbers.Any(number =>
                         writtenBefore.Contains(MotifTextComposer.ParagraphIdentity(TextId(number), decision.Key))))
                answers[index] = new(decision.Key, MotifDecisionState.Gone);
            else fresh.Add(index);
        }

        MotifTextPlan Compose(int number, IReadOnlyList<int> indexes) => MotifTextComposer.Build(cache, scratch,
            new MotifTextIntent(intent.Source, number, Title(intent.Source, number), intent.WritingSystem,
                indexes.Select(index => Paragraph(decisions[index])).ToArray(), intent.AnalysisWritingSystem));

        foreach (var (number, indexes) in present)
        {
            var plan = Compose(number, indexes);
            for (var at = 0; at < indexes.Count; at++)
            {
                var decision = decisions[indexes[at]];
                var paragraph = plan.Paragraphs[at];
                var why = paragraph.State != MotifParagraphState.AlreadyThere ? paragraph.Difference
                    : Tagged(repository, paragraph.Id, decision) ? null : "its tag differs";
                answers[indexes[at]] = new(decision.Key,
                    why is null ? MotifDecisionState.AlreadyThere : MotifDecisionState.Held, why);
            }
        }

        var notices = new List<string>();
        var operations = new List<OperationEnvelope>();
        var seen = new HashSet<CanonicalId>();
        var written = new List<MotifWritten>();
        var added = new List<(int Index, MotifMarkedWord Word)>();
        var target = Math.Max(last, 1);
        if (fresh.Count > 0 && last > 0 && !Exists(TextId(last)))
        {
            target = last + 1;
            notices.Add($"The Text \"{Title(intent.Source, last)}\" was deleted; new decisions go into " +
                $"\"{Title(intent.Source, target)}\".");
        }
        for (var next = 0; next < fresh.Count; target++)
        {
            var count = repository.TryGetObject(TextId(target).ToGuid(), out var found)
                ? ((IText)found).ContentsOA?.ParagraphsOS.Count ?? 0 : 0;
            var room = ParagraphsPerText - count;
            if (room <= 0) continue;
            var chunk = fresh.Skip(next).Take(room).ToArray();
            next += chunk.Length;
            var plan = Compose(target, chunk);
            var tags = new List<object>();
            var paragraphIds = new List<string>();
            for (var at = 0; at < chunk.Length; at++)
            {
                var decision = decisions[chunk[at]];
                var paragraph = plan.Paragraphs[at];
                if (paragraph.State == MotifParagraphState.NoSuchWord)
                {
                    answers[chunk[at]] = new(decision.Key, MotifDecisionState.Refused, "the word is not a word of its sentence");
                    continue;
                }
                var word = paragraph.Word!;
                answers[chunk[at]] = new(decision.Key, MotifDecisionState.Written);
                added.Add((chunk[at], word));
                written.Add(new(plan.TextId, paragraph.Id));
                paragraphIds.Add(paragraph.Id.Value);
                tags.Add(new
                {
                    id = DerivedIdentity.Derive("motif-text-tag", paragraph.Id.Value, "").Value,
                    segment = word.Segment.Value, wordform = word.Wordform.Value, occurrence = word.Occurrence,
                    tag = MotifTags.SlugOf(decision.Decision!.Value),
                });
            }
            operations.AddRange(plan.Operations.Where(operation => seen.Add(operation.OperationId)));
            if (tags.Count == 0) continue;
            operations.Add(new OperationEnvelope(
                DerivedIdentity.Derive("motif-text-tag-operation", plan.TextId.Value, string.Join(' ', paragraphIds)),
                LangProjectTextsTagOperationKinds.Add, target: plan.TextId,
                after: JsonSerializer.SerializeToElement(new { tags }),
                dependsOn: [new OperationDependency(plan.Operations[^1].OperationId)]));
        }

        operations.AddRange(Judgements(cache, decisions, added, answers));
        var counts = Enum.GetValues<MotifDecisionState>()
            .ToDictionary(state => state, state => answers.Count(answer => answer.State == state));
        string[] Keys(MotifDecisionState state) =>
            [.. answers.Where(answer => answer.State == state).Select(answer => answer.Key)];
        return new(counts, Keys(MotifDecisionState.Held), Keys(MotifDecisionState.Gone), notices, answers, written,
            operations);
    }

    // The evaluations and spelling statuses of the decisions being written. Among a batch's decisions on one word and
    // reading, the newest of a person's and the newest of an agent's count. An agent sets no spelling status.
    private static List<OperationEnvelope> Judgements(LcmCache cache, IReadOnlyList<MotifDecision> decisions,
        IReadOnlyList<(int Index, MotifMarkedWord Word)> added, MotifDecisionAnswer[] answers)
    {
        var operations = new List<OperationEnvelope>();
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        IWfiWordform? Held(CanonicalId id) =>
            repository.TryGetObject(id.ToGuid(), out var found) ? (IWfiWordform)found : null;
        CanonicalId[] Creator(CanonicalId wordform) =>
            Held(wordform) is null ? [AuthorWordformComposer.OperationIdOf(wordform)] : [];

        foreach (var wordform in added.Where(item => decisions[item.Index] is
                     { Decision: MotifTagKind.Misspelled, ByAgent: false }).Select(item => item.Word.Wordform).Distinct())
            operations.Add(new OperationEnvelope(DerivedIdentity.Derive("motif-decision-spelling", wordform.Value, ""),
                WfiWordformSpellingStatusOperationKinds.SetSpellingStatus, target: wordform,
                after: JsonSerializer.SerializeToElement(new { value = 2 }),
                dependsOn: [.. Creator(wordform).Select(id => new OperationDependency(id))]));

        var readings = added
            .Where(item => decisions[item.Index].Decision is MotifTagKind.RightReading or MotifTagKind.WrongReading)
            .GroupBy(item => (item.Word.Wordform, Signature: Morphs(decisions[item.Index].Reading!)));
        foreach (var group in readings)
        {
            var wordformId = group.Key.Wordform;
            var reading = decisions[group.First().Index].Reading!;
            var wordform = Held(wordformId);
            var targets = wordform?.AnalysesOC.Where(analysis => AnalysisChangeComposer.Matches(analysis, reading))
                .Select(analysis => CanonicalId.FromGuid(analysis.Guid)).ToArray() ?? [];
            OperationEnvelope? creation = null;
            if (targets.Length == 0)
            {
                var created = wordform is null
                    ? new Dictionary<CanonicalId, CanonicalId>
                        { [wordformId] = AuthorWordformComposer.OperationIdOf(wordformId) }
                    : null;
                creation = AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(AnalysisChangeKinds.AddCandidate,
                    wordformId, reading, CreatedInProposal: created)).Single();
                operations.Add(creation);
                targets = [creation.EntityId!.Value];
            }
            OperationDependency[] dependsOn = creation is null ? [] : [new OperationDependency(creation.OperationId)];
            var newest = group.OrderBy(item => decisions[item.Index].When).GroupBy(item => decisions[item.Index].ByAgent)
                .ToDictionary(byDecider => byDecider.Key, byDecider => decisions[byDecider.Last().Index]);
            foreach (var (byAgent, decision) in newest.OrderBy(pair => pair.Key))
            {
                var approves = decision.Decision == MotifTagKind.RightReading;
                var member = approves ? HumanEvaluationPayload.Approves : HumanEvaluationPayload.Disapproves;
                foreach (var target in targets)
                {
                    var id = DerivedIdentity.Derive("motif-decision-evaluation",
                        (byAgent ? "agent " : "person ") + member, target.Value);
                    operations.Add(byAgent
                        ? AnswerComposer.AgentEvaluation(cache, id, target, approves, dependsOn)
                        : new OperationEnvelope(id, WfiAnalysisOperationKinds.AddRefEvaluations, target: target,
                            after: JsonSerializer.SerializeToElement(new { member }), dependsOn: dependsOn));
                }
            }
            var person = newest.TryGetValue(false, out var theirs)
                ? theirs.Decision == MotifTagKind.RightReading ? AnswerDecisions.Approve : AnswerDecisions.Disapprove
                : AnswerComposer.HumanDecision(cache, wordform, reading);
            if (person is null) continue;
            foreach (var (index, _) in group.Where(item => decisions[item.Index].ByAgent))
                if ((decisions[index].Decision == MotifTagKind.RightReading) != (person == AnswerDecisions.Approve))
                    answers[index] = answers[index] with { DiffersFromPerson = true };
        }
        return operations;
    }

    // Whether the paragraph still holds the decision's tag on its word.
    private static bool Tagged(ICmObjectRepository repository, CanonicalId paragraphId, MotifDecision decision)
    {
        var paragraph = (IStTxtPara)repository.GetObject(paragraphId.ToGuid());
        var tagId = MotifTags.IdOf(decision.Decision!.Value);
        var word = Clean(decision.Word);
        return ((IStText)paragraph.Owner).TagsOC.Any(tag => tag.TagRA?.Guid == tagId &&
            tag.BeginSegmentRA is { } segment && segment.Paragraph == paragraph &&
            segment.AnalysesRS.Skip(tag.BeginAnalysisIndex).Take(tag.EndAnalysisIndex - tag.BeginAnalysisIndex + 1)
                .Any(item => item.Wordform is { } wordform && wordform.Form.AvailableWritingSystemIds
                    .Any(ws => wordform.Form.get_String(ws).Text?.Normalize(NormalizationForm.FormD) == word)));
    }

    private static string? Problem(ICmObjectRepository repository, MotifDecision decision)
    {
        if (string.IsNullOrWhiteSpace(decision.Word)) return "it names no word";
        if (decision.Decision is not (MotifTagKind.RightReading or MotifTagKind.WrongReading)) return null;
        if (decision.Reading is not { Morphs.Count: > 0 } reading) return "it names no reading";
        bool Holds<T>(string? id) =>
            id is null || repository.TryGetObject(Guid.Parse(id), out var found) && found is T;
        return reading.Morphs.All(morph => Holds<IMoForm>(morph.Form) && Holds<IMoMorphSynAnalysis>(morph.Msa) &&
                Holds<ILexEntryInflType>(morph.InflType))
            ? null : "a morph of its reading is not in the project";
    }

    private static MotifTextParagraph Paragraph(MotifDecision decision)
    {
        var word = Clean(decision.Word);
        var inSentence = decision.Decision is MotifTagKind.RightReading or MotifTagKind.WrongReading or
            MotifTagKind.Withdrawn && !string.IsNullOrWhiteSpace(decision.Sentence);
        return new(decision.Key, [new AuthorTextSegment(inSentence ? Clean(decision.Sentence!) : word)],
            new MotifWordNote(word, inSentence ? decision.Occurrence : 0, Note(decision)));
    }

    private static string Clean(string text) => text.Trim().Normalize(NormalizationForm.FormD);

    private static string Morphs(ParseAnalysis reading) => string.Join("; ", reading.Morphs.Select(morph =>
    {
        static string Id(string name, string? id) =>
            id is null ? "" : $"{name}={CanonicalId.FromGuid(Guid.Parse(id)).Value} ";
        return (Id("allomorph", morph.Form) + Id("msa", morph.Msa) + Id("inflType", morph.InflType) +
            (morph.GuessedString is { } guessed ? "guessed=" + guessed : "")).TrimEnd();
    }));

    // The fixed form Motif reads back; it says who decided, so a person sees that in FieldWorks.
    private static string Note(MotifDecision decision)
    {
        var lines = new List<string>
        {
            "Motif decision",
            "Word: " + decision.Word,
            "Decision: " + MotifTags.NameOf(decision.Decision!.Value),
            "Decided by: " + (decision.ByAgent ? "an agent" : "a person"),
            "When: " + decision.When.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        if (decision.Reading is { } reading) lines.Add("Reading: " + Morphs(reading));
        if (decision.IntendedForm is { } form) lines.Add("Intended form: " + form);
        if (decision.Reason is { } reason) lines.Add("Reason: " + reason);
        if (decision.Place is { } place) lines.Add("Place: " + place);
        if (decision.Sentence is not null)
            lines.Add("Sentence: " + (decision.SentencePicked ? "picked by Motif" : "read by the decider"));
        return string.Join('\n', lines);
    }
}
