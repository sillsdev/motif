using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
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
/// <param name="Sentence">A sentence that holds the word, read by the decider or picked; without one the bare word is written.</param>
/// <param name="Occurrence">Which occurrence of the word in the sentence, from 0.</param>
/// <param name="Reading">The reading that is right or wrong.</param>
/// <param name="IntendedForm">The intended spelling of a misspelling.</param>
/// <param name="Reason">Why.</param>
/// <param name="Place">Where in the Source.</param>
/// <param name="SentencePicked">Whether Motif picked the sentence and the decider did not read it.</param>
/// <param name="Source">The Source the decision belongs to; the intent's when null.</param>
public sealed record MotifDecision(string Key, string Word, MotifTagKind? Decision, bool ByAgent, DateTimeOffset When,
    string? Sentence = null, int Occurrence = 0, ParseAnalysis? Reading = null, string? IntendedForm = null,
    string? Reason = null, string? Place = null, bool SentencePicked = false, string? Source = null)
{
    /// <summary>Whether the decision counts as recorded when any Source's Decisions Text records it.</summary>
    public bool AnySource { get; init; }
}

/// <summary>A paragraph Motif wrote, and the Text it wrote it in.</summary>
public sealed record MotifWritten(CanonicalId Text, CanonicalId Paragraph);

/// <summary>Decisions of one or more Sources, composed together.</summary>
/// <param name="Source">The Source of the decisions that name none.</param>
/// <param name="WritingSystem">The vernacular writing system of the words.</param>
/// <param name="Decisions">The decisions.</param>
/// <param name="AnalysisWritingSystem">The writing system of the Notes; the project default when null.</param>
/// <param name="WrittenBefore">What Motif has written; a paragraph of these the project lacks was removed by a person.</param>
/// <param name="NotesBefore">The Notes of what Motif has written, which find a removed decision under any Source.</param>
public sealed record MotifDecisionIntent(string Source, string WritingSystem, IReadOnlyList<MotifDecision> Decisions,
    string? AnalysisWritingSystem = null, IReadOnlyList<MotifWritten>? WrittenBefore = null,
    IReadOnlyList<string>? NotesBefore = null);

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

    /// <summary>A person decided otherwise in FieldWorks, so neither its paragraph nor its evaluation is written.</summary>
    PersonDecided,

    /// <summary>A newer decision of the same decider about the reading is written, so this one is not.</summary>
    Outdated,
}

/// <summary>The answer for one decision.</summary>
/// <param name="Key">The decision's key.</param>
/// <param name="State">What composing did.</param>
/// <param name="Why">What differs, or why it is not written.</param>
public sealed record MotifDecisionAnswer(string Key, MotifDecisionState State, string? Why = null);

/// <summary>How many decisions about one word were not written.</summary>
public sealed record MotifWordCount(string Word, int Count);

/// <summary>What composing a Source's decisions answers, counts first.</summary>
/// <param name="Counts">How many decisions got each answer.</param>
/// <param name="Held">The keys of the held decisions.</param>
/// <param name="Gone">The keys of the decisions a person removed.</param>
/// <param name="PersonDecided">The words a person decided otherwise, with how many decisions each.</param>
/// <param name="Notices">What else the caller says once.</param>
/// <param name="Answers">One answer per decision, in intent order.</param>
/// <param name="Written">The paragraphs the operations add.</param>
/// <param name="Operations">The operations of one Proposal.</param>
/// <param name="OutsideGenre">
/// A Decisions Text outside the Genre "Motif" that a decision would be written into; the plan then has nothing else.
/// </param>
public sealed record MotifDecisionPlan(IReadOnlyDictionary<MotifDecisionState, int> Counts, IReadOnlyList<string> Held,
    IReadOnlyList<string> Gone, IReadOnlyList<MotifWordCount> PersonDecided, IReadOnlyList<string> Notices,
    IReadOnlyList<MotifDecisionAnswer> Answers,
    IReadOnlyList<MotifWritten> Written, IReadOnlyList<OperationEnvelope> Operations, CanonicalId? OutsideGenre = null);

/// <summary>
/// Composes decisions about words (ADR 0024): each is a paragraph in the Source's Decisions Text, with a
/// tag on the word, a Note that says who decided, and for a reading the decider's evaluation of the analysis.
/// </summary>
public static class MotifDecisionComposer
{
    /// <summary>A Decisions Text holds no more paragraphs than this.</summary>
    public const int ParagraphsPerText = 2000;

    private const string Elsewhere = "its paragraph is there, outside its Decisions Text";
    private const int WordsNamed = 20;

    /// <summary>How the answer for a held decision ends when its tag is not the one written.</summary>
    internal const string TagDiffers = "its tag differs";

    /// <summary>The operations that write the intent's new decisions, and an answer for every decision.</summary>
    /// <param name="cache">The project.</param>
    /// <param name="scratch">A disposable copy with the same wordforms and writing-system definitions.</param>
    /// <param name="intent">The decisions.</param>
    public static MotifDecisionPlan Build(LcmCache cache, LcmCache scratch, MotifDecisionIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(scratch);
        ArgumentNullException.ThrowIfNull(intent);
        // A row that turns out unwritable records nothing for the rows equal to it, so they are composed again.
        var unwritable = new HashSet<int>();
        while (true)
        {
            var (plan, found) = Plan(cache, scratch, intent, unwritable);
            if (found.Count == 0) return plan;
            unwritable.UnionWith(found);
        }
    }

    // The plan, and the rows that were left an equal row's decision to record and did not write it.
    private static (MotifDecisionPlan Plan, IReadOnlyList<int> Unwritable) Plan(LcmCache cache, LcmCache scratch,
        MotifDecisionIntent intent, IReadOnlySet<int> unwritable)
    {
        var decisions = intent.Decisions.ToArray();
        string Of(MotifDecision decision) => decision.Source ?? intent.Source;
        if (decisions.Select(decision => (Of(decision), decision.Key)).Distinct().Count() != decisions.Length)
            throw new ArgumentException("Two decisions of one Source have the same key.", nameof(intent));
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var writtenTexts = (intent.WrittenBefore ?? []).Select(item => item.Text).ToHashSet(CanonicalId.ByGuid);
        var writtenBefore = (intent.WrittenBefore ?? []).Select(item => item.Paragraph).ToHashSet(CanonicalId.ByGuid);
        CanonicalId TextId(string source, int number) => MotifTextComposer.TextIdentity(source, number);
        bool Exists(CanonicalId id) => repository.IsValidObjectId(id.ToGuid());

        // Every number is looked at, well past any Text a project could hold, so a gap hides nothing after it.
        var most = cache.ServiceLocator.GetInstance<ITextRepository>().Count + writtenTexts.Count + 1000;
        var texts = decisions.Select(Of).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToDictionary(
            source => source,
            source => Enumerable.Range(1, most)
                .Where(number => Exists(TextId(source, number)) || writtenTexts.Contains(TextId(source, number)))
                .ToArray(),
            StringComparer.Ordinal);

        var standing = DecisionStanding.Read(cache);
        var recordedBefore = (intent.NotesBefore ?? []).Select(DecisionStanding.Identity).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var recording = new Dictionary<string, int>(StringComparer.Ordinal);
        var equal = new List<(int Index, int Recording)>();
        var answers = new MotifDecisionAnswer[decisions.Length];
        var present = new Dictionary<(string Source, int Number), List<int>>();
        var fresh = new List<int>();
        // Rows that name their own Source go first, so a row without one finds what they record.
        foreach (var index in Enumerable.Range(0, decisions.Length).OrderBy(at => decisions[at].AnySource))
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
            var source = Of(decision);
            var numbers = texts[source];
            var held = numbers.FirstOrDefault(number =>
                Exists(MotifTextComposer.ParagraphIdentity(TextId(source, number), decision.Key)));
            if (held > 0 && !Exists(TextId(source, held)))
                answers[index] = new(decision.Key, MotifDecisionState.Held, Elsewhere);
            else if (held > 0)
            {
                if (!present.TryGetValue((source, held), out var list)) present[(source, held)] = list = [];
                list.Add(index);
            }
            else if (numbers.Any(number =>
                         writtenBefore.Contains(
                             MotifTextComposer.ParagraphIdentity(TextId(source, number), decision.Key))))
                answers[index] = new(decision.Key, MotifDecisionState.Gone);
            else if (!decision.AnySource)
            {
                fresh.Add(index);
                if (!unwritable.Contains(index)) recording.TryAdd(DecisionStanding.Identity(Note(decision))!, index);
            }
            else if (standing.Records(decision))
                answers[index] = new(decision.Key, MotifDecisionState.AlreadyThere, "a Motif Text already records it");
            else if (DecisionStanding.Identity(Note(decision))! is var identity && recordedBefore.Contains(identity))
                answers[index] = new(decision.Key, MotifDecisionState.Gone);
            else if (recording.TryGetValue(identity, out var other)) equal.Add((index, other));
            else
            {
                fresh.Add(index);
                if (!unwritable.Contains(index)) recording.Add(identity, index);
            }
        }
        // The order of the rows decides which of two decisions of one time counts.
        fresh.Sort();
        foreach (var rows in present.Values) rows.Sort();

        MotifTextPlan Compose(string source, int number, IReadOnlyList<int> indexes) => MotifTextComposer.Build(cache,
            scratch, new MotifTextIntent(source, number, MotifGenre.DecisionsTitle(source, number),
                intent.WritingSystem,
                indexes.Select(index => Paragraph(decisions[index])).ToArray(), intent.AnalysisWritingSystem));

        var vernacular = cache.WritingSystemFactory.GetWsFromStr(intent.WritingSystem);
        var casing = new CaseFunctions(cache.ServiceLocator.WritingSystemManager.Get(vernacular));
        foreach (var ((source, number), indexes) in present)
        {
            var plan = Compose(source, number, indexes);
            var tagsByParagraph = ((IText)repository.GetObject(TextId(source, number).ToGuid())).ContentsOA?.TagsOC
                .Where(tag => tag.BeginSegmentRA is not null).ToLookup(tag => tag.BeginSegmentRA.Paragraph.Guid);
            for (var at = 0; at < indexes.Count; at++)
            {
                var decision = decisions[indexes[at]];
                var paragraph = plan.Paragraphs[at];
                var tagged = tagsByParagraph is not null &&
                    Tagged(tagsByParagraph[paragraph.Id.ToGuid()], casing, decision);
                var why = paragraph.State == MotifParagraphState.AlreadyThere
                    ? tagged ? null : TagDiffers
                    : tagged ? paragraph.Difference : $"{paragraph.Difference} and {TagDiffers}";
                answers[indexes[at]] = new(decision.Key,
                    why is null ? MotifDecisionState.AlreadyThere : MotifDecisionState.Held, why);
            }
        }

        var notices = new List<string>();
        foreach (var (source, numbers) in texts)
        {
            var missing = Enumerable.Range(1, numbers.LastOrDefault()).Except(numbers).ToArray();
            if (writtenBefore.Count == 0 && missing.Length > 0)
                notices.Add($"The Text \"{MotifGenre.DecisionsTitle(source, missing[0])}\" is missing, so " +
                    "decisions written in it cannot be told from new ones.");
        }
        // A withdrawal whose paragraph a person removed no longer counts.
        foreach (var index in Enumerable.Range(0, decisions.Length)
                     .Where(at => answers[at]?.State is not (MotifDecisionState.Refused or MotifDecisionState.Gone)))
            standing.Bar(decisions[index]);
        // A person's decisions are judged first, so an agent's cannot stand against one in the same batch.
        foreach (var index in DecisionStanding.OldestFirst(fresh, at => decisions[at])
                     .OrderBy(at => decisions[at].ByAgent).ToArray())
        {
            var decision = decisions[index];
            var held = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().TryGetObject(
                TsStringUtils.MakeString(DecisionStanding.Clean(decision.Word), vernacular), out var found) ? found : null;
            if (standing.Judge(decision, held) is not { } state) continue;
            answers[index] = new(decision.Key, state, state == MotifDecisionState.Outdated
                ? "a newer decision stands" : "a person decided otherwise in FieldWorks");
            fresh.Remove(index);
        }
        MotifWordCount[] Words(MotifDecisionState state) => [.. Enumerable.Range(0, decisions.Length)
            .Where(index => answers[index]?.State == state)
            .GroupBy(index => DecisionStanding.Clean(decisions[index].Word), StringComparer.Ordinal)
            .Select(group => new MotifWordCount(group.Key, group.Count()))];
        foreach (var (state, said) in new[]
                 {
                     (MotifDecisionState.PersonDecided, "a person decided otherwise in FieldWorks"),
                     (MotifDecisionState.Outdated, "a newer decision stands"),
                 })
            if (Words(state) is { Length: > 0 } words)
                notices.Add($"Not written, {said}: {Named(words)}.");
        var operations = new List<OperationEnvelope>();
        var seen = new HashSet<CanonicalId>();
        var written = new List<MotifWritten>();
        var added = new List<(int Index, MotifMarkedWord Word)>();
        var unsplit = 0;
        foreach (var ofSource in fresh.GroupBy(index => Of(decisions[index]), StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal).ToArray())
        {
            var (source, mine) = (ofSource.Key, ofSource.ToArray());
            var last = texts[source].LastOrDefault();
            var target = Math.Max(last, 1);
            if (last > 0 && !Exists(TextId(source, last)))
            {
                target = last + 1;
                notices.Add($"The Text \"{MotifGenre.DecisionsTitle(source, last)}\" was deleted; new decisions go into " +
                    $"\"{MotifGenre.DecisionsTitle(source, target)}\".");
            }
            for (var next = 0; next < mine.Length; target++)
            {
                var count = repository.TryGetObject(TextId(source, target).ToGuid(), out var found)
                    ? ((IText)found).ContentsOA?.ParagraphsOS.Count ?? 0 : 0;
                var room = ParagraphsPerText - count;
                if (room <= 0) continue;
                var chunk = mine.Skip(next).Take(room).ToArray();
                next += chunk.Length;
                if (repository.TryGetObject(TextId(source, target).ToGuid(), out var into) &&
                    !MotifGenre.Holds((IText)into))
                    return (new(new Dictionary<MotifDecisionState, int>(), [], [], [], notices, [], [], [],
                        TextId(source, target)), []);
                var plan = Compose(source, target, chunk);
                // A sentence Motif picked is only context, so one FieldWorks splits differently is left out.
                var split = chunk.Where((index, at) => decisions[index].SentencePicked &&
                    plan.Paragraphs[at].State == MotifParagraphState.NoSuchWord).ToArray();
                if (split.Length > 0)
                {
                    foreach (var index in split)
                        decisions[index] = decisions[index] with
                            { Sentence = null, Occurrence = 0, Place = null, SentencePicked = false };
                    plan = Compose(source, target, chunk);
                }
                var tags = new List<object>();
                var paragraphIds = new List<string>();
                for (var at = 0; at < chunk.Length; at++)
                {
                    var decision = decisions[chunk[at]];
                    var paragraph = plan.Paragraphs[at];
                    if (paragraph.State != MotifParagraphState.Added)
                    {
                        answers[chunk[at]] = paragraph.State == MotifParagraphState.NoSuchWord
                            ? new(decision.Key, MotifDecisionState.Refused, "the word is not a word of its sentence")
                            : new(decision.Key, MotifDecisionState.Held, Elsewhere);
                        continue;
                    }
                    var word = paragraph.Word!;
                    answers[chunk[at]] = new(decision.Key, MotifDecisionState.Written);
                    added.Add((chunk[at], word));
                    if (split.Contains(chunk[at])) unsplit++;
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

        }

        var unrecorded = new List<int>();
        foreach (var (index, other) in equal)
            if (answers[other].State is MotifDecisionState.Written or MotifDecisionState.AlreadyThere)
                answers[index] = new(decisions[index].Key, MotifDecisionState.AlreadyThere, "another row records it");
            else unrecorded.Add(other);
        if (unrecorded.Count > 0)
            return (new(new Dictionary<MotifDecisionState, int>(), [], [], [], [], [], [], []), unrecorded);

        if (unsplit > 0)
            notices.Add($"Written without their sentence, which FieldWorks splits into words differently: {unsplit:N0}.");
        var disagreeing = new List<(int Index, string Word)>();
        var outvoted = new List<int>();
        operations.AddRange(Judgements(cache, intent.WritingSystem, standing, decisions,
            [.. added.OrderBy(item => item.Index)], seen, disagreeing, outvoted));
        foreach (var index in outvoted) answers[index] = answers[index] with { Why = AnotherSourceDiffers };
        foreach (var (index, _) in disagreeing)
            answers[index] = answers[index] with
            {
                Why = "the Motif assistant disagrees with a person, and Motif did not write that evaluation",
            };
        if (disagreeing.Count > 0)
            notices.Add("The Motif assistant disagrees with a person, and Motif did not write that evaluation: " +
                Named([.. disagreeing.GroupBy(item => item.Word, StringComparer.Ordinal)
                    .Select(words => new MotifWordCount(words.Key, words.Count()))]) + ".");
        var counts = Enum.GetValues<MotifDecisionState>()
            .ToDictionary(state => state, state => answers.Count(answer => answer.State == state));
        string[] Keys(MotifDecisionState state) =>
            [.. answers.Where(answer => answer.State == state).Select(answer => answer.Key)];
        return (new(counts, Keys(MotifDecisionState.Held), Keys(MotifDecisionState.Gone),
            Words(MotifDecisionState.PersonDecided), notices, answers, written, operations), []);
    }

    /// <summary>What a written decision says when a newer one of another Source set the evaluation.</summary>
    internal const string AnotherSourceDiffers = "another Source decided differently";

    private static string Named(IReadOnlyList<MotifWordCount> words) =>
        string.Join(", ", words.Take(WordsNamed).Select(word => $"{word.Word} ({word.Count})")) +
        (words.Count > WordsNamed ? $" and {words.Count - WordsNamed:N0} more words; --report lists every row" : "");

    // Per word and reading, a person's newest and an agent's newest decision count; agents set no spelling status.
    private static List<OperationEnvelope> Judgements(LcmCache cache, string writingSystem, DecisionStanding standing,
        IReadOnlyList<MotifDecision> decisions, IReadOnlyList<(int Index, MotifMarkedWord Word)> added,
        HashSet<CanonicalId> seen, List<(int Index, string Word)> disagreeing, List<int> outvoted)
    {
        var operations = new List<OperationEnvelope>();
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>();
        var ws = cache.WritingSystemFactory.GetWsFromStr(writingSystem);
        var tag = cache.ServiceLocator.WritingSystemManager.Get(ws).Id;
        // The decided word's wordform, which a sentence that capitalizes the word does not hold.
        CanonicalId Decided(int index)
        {
            var form = DecisionStanding.Clean(decisions[index].Word);
            return wordforms.TryGetObject(TsStringUtils.MakeString(form, ws), out var found)
                ? CanonicalId.FromGuid(found.Guid) : AuthorWordformComposer.IdentityOf(tag, form);
        }
        IWfiWordform? Held(CanonicalId id) =>
            repository.TryGetObject(id.ToGuid(), out var found) ? (IWfiWordform)found : null;
        OperationDependency[] Creator(int index)
        {
            var id = Decided(index);
            if (Held(id) is not null) return [];
            foreach (var create in AuthorWordformComposer.Build(cache,
                         new AuthorWordformIntent(DecisionStanding.Clean(decisions[index].Word), writingSystem)))
                if (seen.Add(create.OperationId)) operations.Add(create);
            return [new OperationDependency(AuthorWordformComposer.OperationIdOf(id))];
        }

        foreach (var spelled in added.Where(item => decisions[item.Index] is
                     { Decision: MotifTagKind.Misspelled, ByAgent: false }).GroupBy(item => Decided(item.Index)))
        {
            if (Held(spelled.Key)?.SpellingStatus == (int)SpellingStatusStates.incorrect) continue;
            var creator = Creator(spelled.First().Index);
            operations.Add(new OperationEnvelope(DerivedIdentity.Derive("motif-decision-spelling", spelled.Key.Value, ""),
                WfiWordformSpellingStatusOperationKinds.SetSpellingStatus, target: spelled.Key,
                after: JsonSerializer.SerializeToElement(new { value = (int)SpellingStatusStates.incorrect }),
                dependsOn: creator));
        }

        var assistant = repository.TryGetObject(MotifAssistantAgent.IdentityOf(cache.LangProject.Guid,
            MotifAssistantAgent.Name, MotifAssistantAgent.Version), out var agent) ? (ICmAgent)agent : null;
        var readings = added
            .Where(item => decisions[item.Index] is
            {
                Decision: MotifTagKind.RightReading or MotifTagKind.WrongReading or MotifTagKind.Withdrawn,
                Reading: not null,
            })
            .GroupBy(item => (Wordform: Decided(item.Index),
                Signature: DecisionStanding.Morphs(decisions[item.Index].Reading!)));
        foreach (var group in readings)
        {
            var first = group.First().Index;
            var word = decisions[first].Word;
            var reading = decisions[first].Reading!;
            var wordform = Held(group.Key.Wordform);
            var analyses = wordform?.AnalysesOC.Where(analysis => AnalysisChangeComposer.Matches(analysis, reading))
                .ToArray() ?? [];
            var targets = analyses.Select(analysis => CanonicalId.FromGuid(analysis.Guid)).ToArray();
            var newestAt = DecisionStanding.OldestFirst(group, item => decisions[item.Index])
                .GroupBy(item => decisions[item.Index].ByAgent)
                .ToDictionary(byDecider => byDecider.Key, byDecider => byDecider.Last().Index);
            var newest = newestAt.ToDictionary(pair => pair.Key, pair => decisions[pair.Value]);
            outvoted.AddRange(group.Select(item => item.Index).Where(index =>
                newest[decisions[index].ByAgent] is var decided && decided.Decision != decisions[index].Decision &&
                !string.Equals(decided.Source, decisions[index].Source, StringComparison.Ordinal)));
            OperationDependency[] dependsOn = [];
            if (targets.Length == 0 && newest.Values.Any(item => item.Decision != MotifTagKind.Withdrawn))
            {
                var creator = Creator(first);
                var created = creator.Length == 0 ? null : new Dictionary<CanonicalId, CanonicalId>
                    { [group.Key.Wordform] = creator[0].OperationId };
                var creation = AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(
                    AnalysisChangeKinds.AddCandidate, group.Key.Wordform, reading, CreatedInProposal: created)).Single();
                operations.Add(creation);
                targets = [creation.EntityId!.Value];
                dependsOn = [new OperationDependency(creation.OperationId)];
            }
            void TakeBack(bool byAgent)
            {
                foreach (var analysis in analyses) TakeBackFrom(analysis, byAgent);
            }
            void TakeBackFrom(IWfiAnalysis analysis, bool byAgent)
            {
                var holder = byAgent ? assistant : cache.LangProject.DefaultUserAgent;
                if (standing.Unchanged(word, reading, byAgent, holder, analysis) is not { } opinion) return;
                var target = CanonicalId.FromGuid(analysis.Guid);
                var approves = opinion == Opinions.approves;
                var id = DerivedIdentity.Derive("motif-decision-withdrawal", byAgent ? "agent" : "person", target.Value);
                operations.Add(byAgent
                    ? AnswerComposer.AgentEvaluation(cache, id, target, approves, [],
                        WfiAnalysisAgentEvaluationOperationKinds.Remove)
                    : new OperationEnvelope(id, WfiAnalysisOperationKinds.RemoveRefEvaluations, target: target,
                        after: JsonSerializer.SerializeToElement(new
                        {
                            member = approves ? HumanEvaluationPayload.Approves : HumanEvaluationPayload.Disapproves,
                        })));
            }
            foreach (var (byAgent, decision) in newest.OrderBy(pair => pair.Key))
            {
                if (decision.Decision == MotifTagKind.Withdrawn)
                {
                    TakeBack(byAgent);
                    // A person's withdrawal takes back the assistant's too, unless the batch holds a later one of its own.
                    if (!byAgent && !newest.ContainsKey(true)) TakeBack(true);
                    continue;
                }
                var approves = decision.Decision == MotifTagKind.RightReading;
                // The gate must not see a person and the assistant disagree; an agent's decision in the batch cannot.
                if (!byAgent && !newest.ContainsKey(true) && assistant is not null)
                    foreach (var analysis in analyses)
                    {
                        var theirs = analysis.GetAgentOpinion(assistant);
                        if (theirs == Opinions.noopinion || theirs == (approves ? Opinions.approves : Opinions.disapproves))
                            continue;
                        if (standing.Unchanged(word, reading, true, assistant, analysis) is null)
                            disagreeing.Add((newestAt[false], DecisionStanding.Clean(word)));
                        else TakeBackFrom(analysis, byAgent: true);
                    }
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
        }
        return operations;
    }

    // Whether the paragraph still holds the decision's tag on its word.
    private static bool Tagged(IEnumerable<ITextTag> tags, CaseFunctions casing, MotifDecision decision)
    {
        var tagId = MotifTags.IdOf(decision.Decision!.Value);
        string Lower(string text) => casing.ToLower(text).Normalize(NormalizationForm.FormD);
        var word = Lower(DecisionStanding.Clean(decision.Word));
        return tags.Any(tag => tag.TagRA?.Guid == tagId &&
            tag.BeginSegmentRA.AnalysesRS.Skip(tag.BeginAnalysisIndex)
                .Take(tag.EndAnalysisIndex - tag.BeginAnalysisIndex + 1)
                .Any(item => item.Wordform is { } wordform && wordform.Form.AvailableWritingSystemIds
                    .Any(ws => wordform.Form.get_String(ws).Text is { } form && Lower(form) == word)));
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
        var word = DecisionStanding.Clean(decision.Word);
        var inSentence = !string.IsNullOrWhiteSpace(decision.Sentence);
        return new(decision.Key, [new AuthorTextSegment(inSentence ? DecisionStanding.Clean(decision.Sentence!) : word)],
            new MotifWordNote(word, inSentence ? decision.Occurrence : 0, Note(decision)));
    }

    // The fixed form Motif reads back; it says who decided, so a person sees that in FieldWorks.
    internal static string Note(MotifDecision decision)
    {
        var lines = new List<string>
        {
            MotifNote.FirstLine,
            "Word: " + DecisionStanding.Line(decision.Word),
            "Decision: " + MotifTags.NameOf(decision.Decision!.Value),
            "Decided by: " + (decision.ByAgent ? "an agent" : "a person"),
            "When: " + DecisionStanding.Time(decision.When),
        };
        if (decision.Reading is { } reading)
            lines.Add("Reading: " + DecisionStanding.Line(DecisionStanding.Morphs(reading)));
        if (decision is { Decision: MotifTagKind.Withdrawn, Reading: not null })
            lines.Add("Takes back: Motif's evaluation of this reading, if it still stands");
        if (decision.IntendedForm is { } form) lines.Add("Intended form: " + DecisionStanding.Line(form));
        if (decision.Reason is { } reason) lines.Add("Reason: " + DecisionStanding.Line(reason));
        if (decision.Place is { } place) lines.Add("Place: " + DecisionStanding.Line(place));
        if (decision.Sentence is not null)
            lines.Add("Sentence: " + (decision.SentencePicked ? "picked by Motif" : "read by the decider"));
        return string.Join('\n', lines);
    }
}
