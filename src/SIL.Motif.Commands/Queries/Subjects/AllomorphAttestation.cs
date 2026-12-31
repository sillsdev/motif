using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>How many word types and tokens of a source the grammar parses through one allomorph.</summary>
/// <param name="Types">Word types with a reading that uses the allomorph.</param>
/// <param name="Tokens">Their tokens.</param>
/// <param name="OnlyViaTypes">Word types whose every reading uses it.</param>
/// <param name="OnlyViaTokens">Their tokens.</param>
public sealed record AllomorphCount(long Types, long Tokens, long OnlyViaTypes, long OnlyViaTokens)
{
    /// <summary>The count of an allomorph no reading uses.</summary>
    public static readonly AllomorphCount None = new(0, 0, 0, 0);

    internal JsonObject ToJson() => new() { ["types"] = Types, ["tokens"] = Tokens, ["onlyViaTypes"] = OnlyViaTypes, ["onlyViaTokens"] = OnlyViaTokens };
}

/// <summary>The attested counts of every allomorph a source's parse names, read once for one read or one batch.</summary>
/// <param name="ByForm">The count of each allomorph id the parse names; an id that is absent has none.</param>
/// <param name="Header">What the answer says about the source: its label, state and any limitation of the parse.</param>
public sealed record AllomorphAttestation(IReadOnlyDictionary<string, AllomorphCount> ByForm, JsonObject Header)
{
    /// <summary>What a cursor over these counts must remember of the parse they were read from; null when none was read.</summary>
    public string? PageMark { get; init; }

    /// <summary>Why no allomorph has a count, when <c>maxWords</c> left some words unparsed; null when the counts cover the source.</summary>
    public string? Partial => Header["partial"]?.GetValue<string>();

    /// <summary>The count of the allomorph <paramref name="formId"/>, zeros when no reading uses it.</summary>
    public AllomorphCount Of(string formId) => ByForm.GetValueOrDefault(Key(formId)) ?? AllomorphCount.None;

    /// <summary>The key of an allomorph id in either spelling: PanGloss names forms by D-form guid, Motif rows by canonical id.</summary>
    public static string Key(string id) =>
        Guid.TryParse(id, out var guid) ? guid.ToString("D")
        : SIL.Motif.Contract.Ids.CanonicalId.TryParse(id, out var canonical) ? canonical.ToGuid().ToString("D") : id.ToLowerInvariant();

    /// <summary>Counts per allomorph id from each word's tokens and the morph lists of its readings; a word with no readings counts nowhere.</summary>
    public static Dictionary<string, AllomorphCount> Count(IEnumerable<(long Tokens, IReadOnlyList<SIL.Motif.Contract.Query.Readings.WordReading> Readings)> words)
    {
        var counts = new Dictionary<string, AllomorphCount>(StringComparer.Ordinal);
        foreach (var (tokens, readings) in words)
        {
            if (readings.Count == 0) continue;
            var sets = readings.Select(reading => reading.Morphs.Select(morph => Key(morph.Form)).ToHashSet(StringComparer.Ordinal)).ToList();
            foreach (var form in sets.SelectMany(set => set).Distinct(StringComparer.Ordinal))
            {
                var only = sets.All(set => set.Contains(form));
                var was = counts.GetValueOrDefault(form) ?? AllomorphCount.None;
                counts[form] = new AllomorphCount(was.Types + 1, was.Tokens + tokens, was.OnlyViaTypes + (only ? 1 : 0), was.OnlyViaTokens + (only ? tokens : 0));
            }
        }
        return counts;
    }

    /// <summary>
    /// Reads the parse of <paramref name="source"/> (<c>corpus:&lt;paths&gt;</c>, <c>file:&lt;words&gt;</c> or <c>texts</c>) at <paramref name="at"/>
    /// through the corpus forms engine, which <paramref name="engine"/> replaces in a test. <paramref name="cursor"/> is the page asked for: a later
    /// one parses nothing and is refused when the parse changed since the first.
    /// </summary>
    internal static CommandOutcome<AllomorphAttestation> Collect(string? projectPath, string? at, string source, SubjectDescriptor subject, Actor actor,
        CancellationToken cancellationToken, Func<CorpusFormsRequest, CommandOutcome<CorpusFormsResponse>>? engine = null, string? maxWords = null,
        string? cursor = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var next = subject.Example + " --in corpus:<paths> --select +forms";
        if (string.IsNullOrWhiteSpace(projectPath) && !(at?.StartsWith("file:", StringComparison.Ordinal) ?? false))
            return SubjectEngine.Refuse<AllomorphAttestation>(subject, "--in counts the words that parse through each allomorph: give --project <fwdata>.", "project", [], next + " --project <fwdata>");
        var state = string.IsNullOrWhiteSpace(at) ? QueryState.BaselineText : at;
        var given = WordsSubject.Source(new SubjectQueryRequest(projectPath, subject.Name, At: state, In: source), subject);
        if (!given.Succeeded) return CommandOutcome<AllomorphAttestation>.Refused(given.Refusal!);
        var (corpusPath, label, needsTexts, textIds, examples) = given.Value!;
        string? textsFolder = null;
        QueryTexts? textSet = null;
        System.Text.Json.Nodes.JsonObject? examplesHeader = null;
        try
        {
            if (needsTexts)
            {
                var read = WordsSubject.ReadProjectWords(projectPath!, textIds, examples, out textsFolder);
                if (!read.Succeeded) return CommandOutcome<AllomorphAttestation>.Refused(read.Refusal!);
                corpusPath = read.Value!.Path;
                textSet = read.Value.Set;
                examplesHeader = read.Value.ExamplesHeader;
            }
            var request = new CorpusFormsRequest(corpusPath, Limit: int.MaxValue, ProjectPath: projectPath, Sum: "tokens", At: state)
            {
                ReadParse = true, WithParse = true, MaxWords = given.Value!.MaxWords(maxWords),
                LaterPage = !string.IsNullOrEmpty(cursor), PageMark = SIL.Motif.Contract.Responses.ResultPaging.StampOf(cursor),
            };
            var outcome = engine is null ? CorpusQueryCommand.Forms(request, actor, JobRunnerLaunchOptions.ResolveParserPath(), cancellationToken, (Action<string>?)null) : engine(request);
            if (!outcome.Succeeded) return CommandOutcome<AllomorphAttestation>.Refused(outcome.Refusal!);
            var response = outcome.Value!;
            var parsed = response.Rows.Where(row => row.Parse is { State: not (RowParse.Absent or ReadingStates.NotParsed or ReadingStates.Failed) }).ToList();
            var counts = Count(parsed.Select(row => (row.Tokens, row.Parse!.Readings)));
            var header = new JsonObject();
            if (response.MaxWords is { Limited: true } cut) header["partial"] = WordsAnswer.PartialNote(cut.Parsed, cut.Total, "attested counts");
            header["in"] = label;
            header["at"] = state;
            header["words"] = response.Rows.Count;
            header["parsed"] = parsed.Count;
            if (textSet is not null) header["texts"] = textSet.Header();
            if (examplesHeader is not null) header["examples"] = examplesHeader;
            var limitations = new JsonArray();
            if (response.Corpus.Splitting is { } splitting) limitations.Add(splitting);
            if (response.ReadingsInfo is { Complete: false } info)
                limitations.Add(info.Note ?? "The parse is incomplete: some words were capped, timed out or got no answer, so counts may be low.");
            if (response.Rows.Any(row => row.Parse is { State: RowParse.Absent }))
                limitations.Add("Some words are not in the parse index, so they count nowhere.");
            if (limitations.Count > 0) header["limitations"] = limitations;
            return CommandOutcome<AllomorphAttestation>.Success(new AllomorphAttestation(counts, header) { PageMark = response.PageMark });
        }
        finally
        {
            if (textsFolder is not null && Directory.Exists(textsFolder)) Directory.Delete(textsFolder, true);
        }
    }
}
