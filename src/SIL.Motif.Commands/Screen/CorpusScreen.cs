using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Screen;

/// <summary>A finished screen with every word's row, for a caller that writes the words out.</summary>
/// <param name="Summary">The counts the screen adds up to.</param>
/// <param name="Rows">One row per word type, in word order.</param>
/// <param name="Words">The word types and their tokens, in the same order.</param>
public sealed record CorpusScreenResult(CorpusScreenResponse Summary, IReadOnlyList<ScreenRow> Rows, IReadOnlyList<ScreenWord> Words);

/// <summary>
/// Screens every word type of a project's Texts against its grammar: may parse, cannot parse or undecided. It reuses the cached parse of
/// the same grammar, corpus and parser build, or runs one, then counts the rows by outcome, undecided reason and frequency band, by types
/// and by tokens, and records the summary in the project's Motif store so the history over Baselines can be read. It never changes the
/// FieldWorks project. Other commands that want a screen line call <see cref="Summary"/>, <see cref="Latest"/> or <see cref="History"/>.
/// </summary>
public static class CorpusScreen
{
    /// <summary>The kind of grammar identity: the parse-input digest of the project file and its writing-system files.</summary>
    public const string GrammarKindParseInput = "parse-input-digest";

    /// <summary>The default length of <see cref="History"/>.</summary>
    public const int DefaultHistory = 50;

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    /// <summary>The catalog handler: screens the project's corpus, from the cached parse when there is one, and records the summary.</summary>
    public static CommandOutcome<CorpusScreenResponse> Run(CorpusScreenRequest request, string? parserPath = null,
        CancellationToken cancellationToken = default, Action<string>? notice = null)
    {
        var outcome = Screen(request, parserPath, cancellationToken, notice);
        return outcome.Succeeded ? CommandOutcome<CorpusScreenResponse>.Success(outcome.Value!.Summary)
            : CommandOutcome<CorpusScreenResponse>.Refused(outcome.Refusal!);
    }

    /// <summary>The screen of a project's corpus, for a command that shows its summary beside other measures; the same as <see cref="Run"/>.</summary>
    public static CommandOutcome<CorpusScreenResponse> Summary(string projectPath, string? parserPath = null,
        CancellationToken cancellationToken = default, Action<string>? notice = null) =>
        Run(new CorpusScreenRequest(projectPath), parserPath, cancellationToken, notice);

    /// <summary>As <see cref="Run"/>, with every word's row, for a caller that writes the words out.</summary>
    public static CommandOutcome<CorpusScreenResult> Screen(CorpusScreenRequest request, string? parserPath = null,
        CancellationToken cancellationToken = default, Action<string>? notice = null) =>
        Screen(request, cancellationToken, notice ?? (_ => { }), () =>
        {
            var executable = RealizesQuery.BatchBuilder(parserPath);
            return new FullParseScreenSource(executable, RealizesParseIndexCache.DefaultRoot);
        });

    internal static CommandOutcome<CorpusScreenResult> Screen(CorpusScreenRequest request, CancellationToken cancellationToken,
        Action<string> notice, Func<IScreenSource> source)
    {
        ArgumentNullException.ThrowIfNull(request);
        var clock = Stopwatch.StartNew();
        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded) return CommandOutcome<CorpusScreenResult>.Refused(located.Refusal!);
        var project = located.Value!;
        ResolvedCorpus? declared = null;
        if (!string.IsNullOrWhiteSpace(request.CorpusPath) || ProjectCorpusSource.Declares(request.ProjectPath))
        {
            var resolved = ProjectCorpusSource.Resolve(request.CorpusPath, request.ProjectPath);
            if (!resolved.Succeeded) return CommandOutcome<CorpusScreenResult>.Refused(resolved.Refusal!);
            declared = resolved.Value!;
        }
        var read = declared is null
            ? ProjectStoreCommand.RunOperation(request.ProjectPath, () => ProjectReadCache.ReadSaved(project, (_, cache) =>
            {
                var words = GroupQueryCommand.ReadCorpus(cache, out var notes);
                return CommandOutcome<CorpusRead>.Success(new CorpusRead(Merge(words), notes));
            }))
            : ReadList(declared);
        if (!read.Succeeded) return CommandOutcome<CorpusScreenResult>.Refused(read.Refusal!);
        var corpus = read.Value!.Words;
        if (corpus.Count == 0)
            return CommandOutcome<CorpusScreenResult>.Refused(new Refusal(RefusalCodes.ScreenCorpusEmpty, FailureReason.Refused,
                declared is null ? "The project's Texts hold no word type to screen. Add Texts and refresh the project."
                    : $"The corpus {declared.Path} holds no word type to screen.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["project"] = project.FullFwDataPath }));

        var grammarPath = project.FullFwDataPath;
        ScreenRun run;
        try
        {
            var backend = source();
            run = backend.Screen(new ScreenInput(grammarPath, [.. corpus.Select(word => word.Form)], project.FullFwDataPath,
                request.NoWait ? BuildWaiting.Default with { NoWait = true } : null), notice, cancellationToken);
        }
        catch (QueryRefusalException refused) { return CommandOutcome<CorpusScreenResult>.Refused(refused.Refusal); }
        catch (RealizesIndexException failed) { return CommandOutcome<CorpusScreenResult>.Refused(RealizesRefusals.IndexFailed(failed.Message).Refusal); }

        var (types, tokens, undecided, bands) = ScreenSummarizer.Count(run.Rows, corpus);
        var identity = new ScreenGrammarIdentity(GrammarKindParseInput, Bare(BatchInvocationEvidence.DigestSource(grammarPath)));
        var baseline = CurrentBaselineQuery.Query(new CurrentBaselineRequest(request.ProjectPath)).Value?.Token?.SemanticSnapshotDigest;
        var notes = new List<string>(read.Value.Notes)
        {
            declared is null ? "The corpus is the word types of the project's Texts, with their token counts; indexed corpora are not read yet."
                : declared.FromConfiguration ? declared.Statement : $"corpus: {declared.Path}",
        };
        if (undecided.Count > 0)
            notes.Add("Undecided words are not counted as parsed or as unparsed; a stopped parse is a lower bound (ADR 0019 D8).");
        var taken = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var summary = new CorpusScreenResponse(run.Backend, identity, ScreenSummarizer.CorpusDigest(corpus), run.ParserIdentity, baseline, taken,
            types, tokens, undecided, bands, run.Reused, Math.Round(clock.Elapsed.TotalSeconds, 1),
            ScreenSummarizer.Statement(run.Backend, types, tokens, undecided), notes);

        var stored = ProjectStoreCommand.Run<object>(request.ProjectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            new CorpusScreenSummaryRepository(database).Record(new StoredCorpusScreen(identity.Kind, identity.Digest, summary.CorpusDigest,
                summary.Backend, summary.ParserIdentity, baseline, taken, JsonSerializer.Serialize(summary, Wire)));
            return CommandOutcome<object>.Success(new object());
        });
        if (!stored.Succeeded)
            summary = summary with { Notes = [.. summary.Notes, "The summary was not stored: " + stored.Refusal!.Message] };
        return CommandOutcome<CorpusScreenResult>.Success(new CorpusScreenResult(summary, run.Rows, corpus));
    }

    /// <summary>The most recent stored screen of the project, or null when none was made; nothing is parsed.</summary>
    public static CommandOutcome<CorpusScreenResponse?> Latest(string projectPath)
    {
        var history = History(projectPath, 1);
        return history.Succeeded ? CommandOutcome<CorpusScreenResponse?>.Success(history.Value!.FirstOrDefault())
            : CommandOutcome<CorpusScreenResponse?>.Refused(history.Refusal!);
    }

    /// <summary>The stored screens of the project, newest first, so a figure can be read over the Baselines it was taken against; nothing is parsed.</summary>
    public static CommandOutcome<IReadOnlyList<CorpusScreenResponse>> History(string projectPath, int limit = DefaultHistory) =>
        ProjectStoreCommand.ReadExisting<IReadOnlyList<CorpusScreenResponse>>(projectPath,
            CommandOutcome<IReadOnlyList<CorpusScreenResponse>>.Success([]),
            (database, _) => CommandOutcome<IReadOnlyList<CorpusScreenResponse>>.Success([.. new CorpusScreenSummaryRepository(database).List(limit)
                .Select(row => JsonSerializer.Deserialize<CorpusScreenResponse>(row.SummaryJson, Wire)!)]));

    // One type per form, tokens summed, in ordinal order, so rows and digest do not depend on read order.
    private static List<ScreenWord> Merge(IEnumerable<CorpusWord> words) =>
        [.. words.GroupBy(word => word.Form, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ScreenWord(group.Key, group.Sum(word => (long)word.Tokens)))];

    private static CommandOutcome<CorpusRead> ReadList(ResolvedCorpus declared)
    {
        try
        {
            var list = CorpusWordList.LoadMany(CorpusWordList.SplitSources(declared.Path), new CorpusOptions(), out _);
            return CommandOutcome<CorpusRead>.Success(new CorpusRead([.. list.Words.Select(word => new ScreenWord(word.Form, word.Tokens))], []));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
        {
            return CommandOutcome<CorpusRead>.Refused(new Refusal(RefusalCodes.QueryCorpusUnreadable, FailureReason.InvalidArgument, exception.Message));
        }
    }

    private static string Bare(string digest) => digest[(digest.IndexOf(':') + 1)..];

    private sealed record CorpusRead(IReadOnlyList<ScreenWord> Words, IReadOnlyList<string> Notes);

    /// <summary>Writes one line per word type, <c>word</c>, tokens, outcome and reason separated by tabs, with a header line, for <c>--words-out</c>.</summary>
    public static void WriteWords(string path, CorpusScreenResult screen)
    {
        var text = new StringBuilder("word\ttokens\toutcome\treason\n");
        foreach (var row in screen.Rows)
            text.Append(row.Word).Append('\t').Append(screen.Words[row.Index].Tokens.ToString(CultureInfo.InvariantCulture))
                .Append('\t').Append(row.Outcome).Append('\t').Append(row.Reason ?? "").Append('\n');
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
    }
}
