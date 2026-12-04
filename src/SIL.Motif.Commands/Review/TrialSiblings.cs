using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands.Review;

/// <summary>Asks a Trial to measure corpus words that share a form the Proposal touches.</summary>
/// <param name="CorpusTypesPath">The corpus-types file the candidates come from; null reads the project's corpus Sources.</param>
/// <param name="Max">The most siblings to add, apart from any touched words.</param>
/// <param name="Pattern">A regular expression replacing the default match; <c>{form}</c> stands for the touched forms joined by <c>|</c>.</param>
public sealed record TrialSiblingsRequest(string? CorpusTypesPath, int Max = TrialSiblingSampler.DefaultMax, string? Pattern = null);

/// <summary>The types of a corpus-types file and the digest of its bytes.</summary>
/// <param name="Types">The types, one per row.</param>
/// <param name="Sha256">The file's digest, recorded with the sample.</param>
internal sealed record CorpusTypes(IReadOnlyList<CorpusType> Types, string Sha256)
{
    /// <summary>The corpus path read when it came from corpus Sources; null when it was given.</summary>
    public string? DeclaredPath { get; init; }
}

/// <summary>A corpus type and whether the corpus-types file marks it parsed.</summary>
/// <param name="Word">The type in NFC and lower case.</param>
/// <param name="Parsed">True when the file says it parsed.</param>
internal sealed record CorpusType(string Word, bool Parsed);

/// <summary>The sibling words one Trial adds to its list, with how they were chosen.</summary>
internal sealed record TrialSiblingSample(IReadOnlyList<string> Words, string Pattern, long Seed, int Max,
    IReadOnlyList<string> Forms, string CorpusTypesSha256, int Candidates, int ParsedCandidates)
{
    /// <summary>What the sample could not use; null when nothing was dropped.</summary>
    public string? Warning { get; init; }

    /// <summary>How many forms of the entries that use an edited grammar object were drawn on; null when none.</summary>
    public int? ReferrerForms { get; init; }

    /// <summary>The edited grammar objects that entries use; null when none.</summary>
    public IReadOnlyList<TrialReferrer>? Referrers { get; init; }

    /// <summary>The referring entries' forms left out as too short or too common; null when none were.</summary>
    public IReadOnlyList<TrialSkippedForm>? SkippedReferrerForms { get; init; }

    /// <summary>The corpus path read when it is the project's Sources; null when a file was given.</summary>
    public string? DeclaredCorpus { get; init; }

    /// <summary>The line the CLI prints on standard error.</summary>
    public string Describe() => (DeclaredCorpus is null ? "" : $"corpus: {DeclaredCorpus} (from the project's Sources); ") + $"siblings: added {Words.Count} word(s) of {Candidates} corpus candidate(s) " +
        $"({ParsedCandidates} parsed) sharing {Forms.Count} touched form(s)" +
        (ReferrerForms is > 0 ? $" and {ReferrerForms} form(s) of the entries that use {Referrers!.Count} edited grammar object(s)" : "") +
        (SkippedReferrerForms is { Count: > 0 } ? $" ({SkippedReferrerForms.Count} form(s) skipped as too short or too common, or kept as an only form; see skippedReferrerForms)" : "") +
        $"; seed {Seed}, cap {Max}" +
        (Warning is null ? "" : "; warning: " + Warning);
}

/// <summary>
/// Chooses the sibling words: corpus types that share a form the Proposal touches. The gate that lives in the grammar lanes does
/// the same, so a small gold list cannot pass a Proposal that breaks other forms of the same root.
/// </summary>
internal static class TrialSiblingSampler
{
    /// <summary>The default cap on the sample.</summary>
    public const int DefaultMax = 1000;

    /// <summary>The pattern label when each touched form drew its own group.</summary>
    public const string PerForm = "per-form";

    /// <summary>The largest corpus-types file read, 256 MiB.</summary>
    public const long MaxCorpusBytes = 256L << 20;

    /// <summary>The referrer group may take this fraction of the cap: one over this number.</summary>
    internal const int ReferrerShareDivisor = 4;

    /// <summary>The most skipped referrer forms listed in the record.</summary>
    internal const int MaxSkippedShown = 50;

    private static readonly string[] UnparsedStates = ["open", "disposition", ""];

    /// <summary>Reads the project's declared corpus, a word list file or folder, or several joined with commas, as types.</summary>
    public static CommandOutcome<CorpusTypes> ReadDeclared(string path)
    {
        CorpusWordList list;
        try { list = CorpusWordList.LoadMany(CorpusWordList.SplitSources(path), new CorpusOptions(), out _); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
        {
            return Invalid<CorpusTypes>($"The corpus '{path}' could not be read: {exception.Message}");
        }
        if (list.Words.Count == 0) return Invalid<CorpusTypes>($"The corpus '{path}' holds no words.");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", list.Words.Select(word => word.Form)))));
        return CommandOutcome<CorpusTypes>.Success(new CorpusTypes([.. list.Words.Select(word => new CorpusType(Key(word.Form), !UnparsedStates.Contains((word.ParseState ?? "").Trim().ToLowerInvariant())))], sha256));
    }

    /// <summary>Reads an Assess JSON report (<c>words[]</c> with <c>outcome</c>), a ledger TSV with a header, or a plain word list.</summary>
    public static CommandOutcome<CorpusTypes> ReadCorpus(string path)
    {
        byte[] bytes;
        try
        {
            if (new FileInfo(path).Length > MaxCorpusBytes)
                return Invalid<CorpusTypes>($"The corpus-types file '{path}' is larger than {MaxCorpusBytes >> 20} MiB.");
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Invalid<CorpusTypes>($"The corpus-types file '{path}' could not be read: {exception.Message}");
        }
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿'); }
        catch (DecoderFallbackException)
        {
            return Invalid<CorpusTypes>($"The corpus-types file '{path}' is not valid UTF-8.");
        }
        var rows = new List<CorpusType>();
        if (text.TrimStart().StartsWith('['))
            return Invalid<CorpusTypes>($"'{path}' is a JSON array; give an Assess report (an object with words[]), a ledger or a word list.");
        if (text.TrimStart().StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array)
                    return Invalid<CorpusTypes>($"'{path}' is JSON without a words array.");
                foreach (var item in words.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("word", out var word) &&
                        word.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(word.GetString()))
                        rows.Add(new CorpusType(Key(word.GetString()!),
                            item.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String &&
                            outcome.GetString() == "analysed"));
            }
            catch (JsonException exception)
            {
                return Invalid<CorpusTypes>($"'{path}' is not valid JSON: {exception.Message}");
            }
        }
        else
        {
            var table = ReadTable(text);
            if (table is null)
                return Invalid<CorpusTypes>($"The corpus-types file '{path}' has a quoted cell that never closes.");
            var header = table.Count == 0 ? [] : table[0].Select(name => name.Trim().ToLowerInvariant()).ToArray();
            var stateColumn = Array.IndexOf(header, "state");
            var wordColumn = Math.Max(0, Array.IndexOf(header, "word"));
            foreach (var cells in table.Skip(stateColumn >= 0 || header.Contains("word") ? 1 : 0))
            {
                // A type is one token: a cell that holds a tab or a line break is whole in its row but is no corpus type.
                if (wordColumn >= cells.Length || string.IsNullOrWhiteSpace(cells[wordColumn]) ||
                    cells[wordColumn].Any(char.IsControl))
                    continue;
                rows.Add(new CorpusType(Key(cells[wordColumn]),
                    stateColumn >= 0 && stateColumn < cells.Length &&
                    !UnparsedStates.Contains(cells[stateColumn].Trim().ToLowerInvariant())));
            }
        }
        return rows.Count == 0
            ? Invalid<CorpusTypes>($"The corpus-types file '{path}' holds no words.")
            : CommandOutcome<CorpusTypes>.Success(new CorpusTypes(rows, sha256));
    }

    /// <summary>
    /// The rows of a ledger or word list. A list whose first line names <c>word</c>, <c>state</c> or <c>grammar_revision</c> is a
    /// ledger and is read as quoted TSV, so a quoted cell may hold tabs, line breaks and doubled quotes; any other list is read
    /// without quoting. Blank rows and rows that start with <c>#</c> are dropped. Null when a quoted cell never closes.
    /// </summary>
    internal static List<string[]>? ReadTable(string text)
    {
        var firstLine = text.Split('\n').Select(line => line.TrimEnd('\r'))
            .FirstOrDefault(line => line.Trim().Length > 0 && !line.StartsWith('#')) ?? "";
        var names = firstLine.Split('\t').Select(name => name.Trim().ToLowerInvariant()).ToArray();
        var quoted = names.Intersect(["word", "state", "grammar_revision"]).Any();
        var rows = new List<string[]>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        void EndCell() { cells.Add(cell.ToString()); cell.Clear(); }
        void EndRow()
        {
            EndCell();
            if (cells.Any(value => value.Trim().Length > 0) && !cells[0].StartsWith('#')) rows.Add([.. cells]);
            cells.Clear();
        }
        for (var index = 0; index < text.Length; index++)
        {
            var ch = text[index];
            if (inQuotes)
            {
                if (ch != '"') cell.Append(ch);
                else if (index + 1 < text.Length && text[index + 1] == '"') { cell.Append('"'); index++; }
                else inQuotes = false;
            }
            else if (ch == '"' && quoted && cell.Length == 0) inQuotes = true;
            else if (ch == '\t') EndCell();
            else if (ch == '\n') EndRow();
            else if (ch == '\r' && (index + 1 == text.Length || text[index + 1] == '\n')) { }
            else cell.Append(ch);
        }
        if (inQuotes) return null;
        if (cell.Length > 0 || cells.Count > 0) EndRow();
        return rows;
    }

    /// <summary>
    /// Takes at most <paramref name="max"/> corpus types that share a touched form and are not in <paramref name="already"/>:
    /// parsed types first, shuffled by a seed from <paramref name="revision"/> and the forms, one group per form taken in turn so a
    /// rare form is not starved. The forms of the entries that use an edited grammar object (<paramref name="referrerForms"/>) draw one
    /// further group, taken in turn beside the touched forms. A <paramref name="pattern"/> replaces all the groups with one.
    /// </summary>
    public static CommandOutcome<TrialSiblingSample> Sample(IReadOnlyList<CorpusType> corpus, string corpusSha256,
        IReadOnlyList<string> forms, string? pattern, int max, string revision, IReadOnlySet<string> already,
        IReadOnlyList<string>? referrerForms = null, IReadOnlySet<string>? onlyKeys = null)
    {
        var keys = forms.Select(Key).Where(form => form.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var seed = Seed(revision, keys);
        var types = corpus.GroupBy(type => Key(type.Word), StringComparer.Ordinal)
            .Select(group => new CorpusType(group.Key, group.Any(type => type.Parsed)))
            .Where(type => !already.Contains(type.Word)).ToArray();
        var typeWords = pattern is null ? types.Select(type => type.Word).ToArray() : [];
        var matcher = pattern is null && referrerForms is { Count: > 0 } ? ReferrerFormMatcher.Create(referrerForms, typeWords) : null;
        var touched = pattern is null ? ReferrerFormMatcher.Create(forms, typeWords, "touched", onlyKeys) : null;
        var skipped = (touched?.Skipped ?? []).Concat(matcher?.Skipped ?? []).OrderBy(form => form.Form, StringComparer.Ordinal)
            .ThenBy(form => form.Kind, StringComparer.Ordinal).ToArray();
        List<CorpusType>[] groups;
        string label;
        if (pattern is not null)
        {
            Regex regex;
            try
            {
                var joined = "(?:" + string.Join("|", keys.Select(Regex.Escape)) + ")";
                regex = new Regex("^(?:" + PatternNormalization.Pattern(pattern).Replace("{form}", joined, StringComparison.Ordinal) + ")$",
                    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            }
            catch (QueryRefusalException refused)
            {
                return CommandOutcome<TrialSiblingSample>.Refused(refused.Refusal);
            }
            catch (ArgumentException exception)
            {
                return Invalid<TrialSiblingSample>("--siblings-pattern is not a regular expression: " + exception.Message);
            }
            try { groups = [[.. types.Where(type => regex.IsMatch(type.Word))]]; }
            catch (RegexMatchTimeoutException)
            {
                return Invalid<TrialSiblingSample>("--siblings-pattern took too long to match; use a simpler pattern.");
            }
            label = pattern;
        }
        else
        {
            groups = [.. Enumerable.Range(0, touched!.Count).Select(index => types.Where(type => touched.Fits(type.Word, index)).ToList())];
            if (matcher is { Count: > 0 }) groups = [.. groups, types.Where(type => matcher.Matches(type.Word)).ToList()];
            label = PerForm;
        }
        var candidates = groups.SelectMany(group => group).Select(type => type.Word).Distinct(StringComparer.Ordinal).Count();
        var parsedCandidates = groups.SelectMany(group => group).Where(type => type.Parsed).Select(type => type.Word)
            .Distinct(StringComparer.Ordinal).Count();
        var ordered = groups.Select((group, index) => Shuffle(group.Where(type => type.Parsed), seed, index * 2L)
            .Concat(Shuffle(group.Where(type => !type.Parsed), seed, index * 2L + 1)).ToArray()).ToArray();
        var picked = new List<string>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new int[ordered.Length];
        // A quarter of the cap at most, so referring entries cannot crowd out the touched forms.
        var limits = Enumerable.Repeat(int.MaxValue, ordered.Length).ToArray();
        var drawn = new int[ordered.Length];
        if (touched is not null)
            for (var index = 0; index < touched.Count; index++)
                if (touched.Capped[index]) limits[index] = Math.Max(1, max / ReferrerShareDivisor);
        if (matcher is { Count: > 0 }) limits[^1] = Math.Max(1, max / ReferrerShareDivisor);
        while (picked.Count < max)
        {
            var progressed = false;
            for (var group = 0; group < ordered.Length && picked.Count < max; group++)
            {
                while (cursors[group] < ordered[group].Length && drawn[group] < limits[group])
                {
                    var word = ordered[group][cursors[group]++].Word;
                    if (!taken.Add(word)) continue;
                    picked.Add(word);
                    drawn[group]++;
                    progressed = true;
                    break;
                }
            }
            if (!progressed) break;
        }
        return picked.Count == 0
            ? CommandOutcome<TrialSiblingSample>.Refused(new Refusal(RefusalCodes.TrialSiblingsNone, FailureReason.NotFound,
                (candidates == 0 ? "No corpus type shares " + (keys.Length == 0 ? "a touched form; the Proposal names none" : "a touched form (" + string.Join(", ", keys.Take(5)) + ")" +
                    (skipped.Length > 0 ? ", and " + skipped.Count(form => form.Reason != ReferrerFormMatcher.KeptOnlyForm) + " form(s) were skipped as too short or too common" : ""))
                    : "Every corpus type that shares a touched form is already in the word list") +
                ", so there is no sibling to measure. Next: pass --siblings-pattern <regex> to name the forms, or leave --siblings out."))
            : CommandOutcome<TrialSiblingSample>.Success(new TrialSiblingSample(picked, label, seed, max, keys, corpusSha256,
                candidates, parsedCandidates) {
                    ReferrerForms = matcher is { Count: > 0 } ? matcher.Count : null,
                    SkippedReferrerForms = skipped.Length > 0 ? skipped.Take(MaxSkippedShown).ToArray() : null,
                });
    }

    /// <summary>The form as the corpus keys it: NFC, lower case, with the affix and clitic marks a lexicon writes removed from its ends.</summary>
    internal static string Key(string form) =>
        form.Normalize(NormalizationForm.FormC).Trim().Trim('-', '=', '~', '*', '<', '>').ToLowerInvariant();

    private static long Seed(string revision, IEnumerable<string> forms)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(revision + "\n" + string.Join("\n", forms)));
        return BitConverter.ToInt64(hash, 0) & long.MaxValue;
    }

    // Fisher-Yates over a seeded splitmix64 stream, so the order is the same on every machine and runtime.
    private static CorpusType[] Shuffle(IEnumerable<CorpusType> items, long seed, long stream)
    {
        var array = items.OrderBy(item => item.Word, StringComparer.Ordinal).ToArray();
        var state = unchecked((ulong)seed + 0x9E3779B97F4A7C15UL * (ulong)(stream + 1));
        ulong Next()
        {
            state = unchecked(state + 0x9E3779B97F4A7C15UL);
            var z = state;
            z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
            z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
            return z ^ (z >> 31);
        }
        for (var index = array.Length - 1; index > 0; index--)
        {
            var swap = (int)(Next() % (ulong)(index + 1));
            (array[index], array[swap]) = (array[swap], array[index]);
        }
        return array;
    }

    private static CommandOutcome<T> Invalid<T>(string message) where T : class => CommandOutcome<T>.Refused(
        new Refusal(RefusalCodes.TrialSiblingsInvalid, FailureReason.InvalidArgument, message));
}

/// <summary>Finds the forms a Proposal touches and chooses a Trial's siblings from them.</summary>
internal static class TrialSiblingResolver
{
    /// <summary>
    /// Resolves the touched forms of the Proposal and samples siblings from the corpus-types file. A form is touched when an
    /// operation targets an entry, or anything an entry owns, that the Baseline holds (all the entry's forms count), or writes
    /// a new form with a <c>create…Form(s)</c> or <c>set…Form</c> operation.
    /// </summary>
    public static CommandOutcome<TrialSiblingSample> Resolve(EnqueueTrialRequest request, IReadOnlySet<string> already)
    {
        if (Check(request) is { } invalid) return CommandOutcome<TrialSiblingSample>.Refused(invalid);
        var options = request.Siblings!;
        var corpus = ResolveCorpus(request);
        if (!corpus.Succeeded) return CommandOutcome<TrialSiblingSample>.Refused(corpus.Refusal!);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            Proposal proposal;
            try { proposal = TrialTouchedWords.LoadProposal(database, request.ProposalId); }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<TrialSiblingSample>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }
            var forms = new List<string>();
            var objects = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            void Put(string owner, string form)
            {
                forms.Add(form);
                if (!objects.TryGetValue(owner, out var set)) objects[owner] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(TrialSiblingSampler.Key(form));
            }
            var writerOf = WriterOf(proposal);
            ReferrerForms? referrers = null;
            var current = CurrentEvidenceQuery.ReadCurrentEvidence(database, project, includeDefaultSelection: false,
                includeResolvedReadings: false, includeWordContext: false);
            if (!current.Succeeded) return CommandOutcome<TrialSiblingSample>.Refused(current.Refusal!);
            string? warning = null;
            if (current.Value!.Baseline is { } baseline)
            {
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                foreach (var id in TrialTouchedWords.TouchedIds(proposal))
                    foreach (var form in ExistingForms(reader.Cache, id)) Put(OwnerKey(reader.Cache, id.ToString()), form);
                foreach (var (operation, text) in NewFormWrites(proposal)) Put(OwnerKey(reader.Cache, writerOf(operation)), text);
                // A pattern names the forms itself, so the entries that use an edited grammar object are not looked up.
                if (options.Pattern is null && TrialReferrers.Seeds(proposal) is { Count: > 0 } seeds)
                    referrers = TrialReferrers.Find(reader.Cache, seeds);
            }
            else if (TrialTouchedWords.TouchedIds(proposal).Count > 0 || (options.Pattern is null && TrialReferrers.Seeds(proposal).Count > 0))
                warning = "no Baseline, so the forms of the existing entries the Proposal edits, or whose grammar objects it edits, were not used";
            if (current.Value.Baseline is null) foreach (var (operation, text) in NewFormWrites(proposal)) Put(writerOf(operation), text);
            // Sole forms of an edited object stay in the sample.
            var onlyKeys = objects.Values.Where(set => set.Count == 1).Select(set => set.Single()).ToHashSet(StringComparer.Ordinal);
            var sampled = TrialSiblingSampler.Sample(corpus.Value!.Types, corpus.Value.Sha256, forms, options.Pattern, options.Max,
                IntentDigest.Compute(proposal), already, referrers?.Forms, onlyKeys);
            return sampled.Succeeded
                ? CommandOutcome<TrialSiblingSample>.Success(sampled.Value! with
                {
                    Warning = warning,
                    DeclaredCorpus = corpus.Value.DeclaredPath,
                    Referrers = referrers is { Referrers.Count: > 0 } ? referrers.Referrers : null,
                })
                : sampled;
        });
    }

    /// <summary>Why the request cannot ask for siblings, from its shape alone; null when it can or does not.</summary>
    public static Refusal? Check(EnqueueTrialRequest request)
    {
        if (request.Siblings is not { } options) return null;
        if (string.IsNullOrWhiteSpace(options.CorpusTypesPath))
        {
            var declared = ProjectSources.Resolve(null, request.FwDataPath, "--corpus-types");
            if (!declared.Succeeded)
                return declared.Refusal!.Code is RefusalCodes.QueryCorpusInvalid or RefusalCodes.CorpusNoSource
                    ? InvalidRefusal(declared.Refusal.Message + " Or leave --siblings out.") : declared.Refusal;
        }
        if (options.Max < 1) return InvalidRefusal("--siblings-max must be one or more.");
        if (request.Words is not { Count: > 0 } || request.AllWords)
            return InvalidRefusal("Siblings add to a word list, and none was given. Next: pass --words <file>, or leave --siblings out.");
        return null;
    }

    /// <summary>The types siblings are drawn from: the given corpus-types file, or the project's corpus Sources when none was given.</summary>
    internal static CommandOutcome<CorpusTypes> ResolveCorpus(EnqueueTrialRequest request)
    {
        var given = request.Siblings!.CorpusTypesPath;
        if (!string.IsNullOrWhiteSpace(given)) return TrialSiblingSampler.ReadCorpus(given);
        var declared = ProjectSources.Resolve(null, request.FwDataPath, "--corpus-types");
        if (!declared.Succeeded)
            return CommandOutcome<CorpusTypes>.Refused(declared.Refusal!.Code is RefusalCodes.QueryCorpusInvalid or RefusalCodes.CorpusNoSource
                ? InvalidRefusal(declared.Refusal.Message) : declared.Refusal);
        var read = TrialSiblingSampler.ReadDeclared(declared.Value!.Path);
        return read.Succeeded ? CommandOutcome<CorpusTypes>.Success(read.Value! with { DeclaredPath = declared.Value.Path }) : read;
    }

    private static Refusal InvalidRefusal(string message) => new(RefusalCodes.TrialSiblingsInvalid, FailureReason.InvalidArgument, message);

    /// <summary>Every form of the entry that owns the object, or none when the Baseline has no such object or it belongs to no entry.</summary>
    internal static IEnumerable<string> ExistingForms(LcmCache cache, Guid id)
    {
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(id, out var found)) yield break;
        var owner = found;
        while (owner is not null and not SIL.LCModel.ILexEntry) owner = owner.Owner;
        if (owner is not SIL.LCModel.ILexEntry entry) yield break;
        foreach (var text in EntryForms(entry)) yield return text;
    }

    /// <summary>The lexeme form and the alternate forms of the entry, in every writing system.</summary>
    internal static IEnumerable<string> EntryForms(SIL.LCModel.ILexEntry entry)
    {
        var forms = new List<SIL.LCModel.IMoForm>();
        if (entry.LexemeFormOA is { } lexeme) forms.Add(lexeme);
        forms.AddRange(entry.AlternateFormsOS);
        foreach (var form in forms)
            for (var slot = 0; slot < form.Form.StringCount; slot++)
                if (form.Form.GetStringFromIndex(slot, out _)?.Text is { Length: > 0 } text) yield return Marked(form, text);
    }

    // A bare form gets the mark its morph type implies; a mark it already carries wins.
    private static string Marked(SIL.LCModel.IMoForm form, string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || "-=".Contains(trimmed[0]) || "-=".Contains(trimmed[^1])) return text;
        var type = form.MorphTypeRA?.Guid;
        if (type is null) return text;
        if (type == SIL.LCModel.MoMorphTypeTags.kguidMorphSuffix || type == SIL.LCModel.MoMorphTypeTags.kguidMorphEnclitic ||
            type == SIL.LCModel.MoMorphTypeTags.kguidMorphSuffixingInterfix)
            return "-" + trimmed;
        if (type == SIL.LCModel.MoMorphTypeTags.kguidMorphPrefix || type == SIL.LCModel.MoMorphTypeTags.kguidMorphProclitic ||
            type == SIL.LCModel.MoMorphTypeTags.kguidMorphPrefixingInterfix)
            return trimmed + "-";
        return text;
    }

    /// <summary>
    /// The text an operation writes as a form: a <c>create…</c> or <c>set…</c> operation of any kind whose name holds Form or
    /// Allomorph, such as an entry's <c>createAlternateForms</c> or an allomorph's <c>grammar/moForm/setForm</c>. A wordform is not
    /// a form, nor is a pronunciation or an etymology, and neither is what a removal names.
    /// </summary>
    internal static IEnumerable<string> NewForms(Proposal proposal) => NewFormWrites(proposal).Select(write => write.Text);

    /// <summary>Each form text an operation writes, with the operation.</summary>
    internal static IEnumerable<(OperationEnvelope Operation, string Text)> NewFormWrites(Proposal proposal)
    {
        foreach (var operation in proposal.Operations)
        {
            var name = operation.Kind[(operation.Kind.LastIndexOf('/') + 1)..];
            if (operation.Kind.Contains("wordform", StringComparison.OrdinalIgnoreCase) ||
                operation.Kind.Contains("/lexPronunciation/", StringComparison.Ordinal) ||
                operation.Kind.Contains("/lexEtymology/", StringComparison.Ordinal) ||
                !Regex.IsMatch(name, "^(create|set)[A-Za-z]*(Form|Allomorph)[A-Za-z]*$") || operation.After is not { } after)
                continue;
            foreach (var text in FormStrings(after)) yield return (operation, text);
        }
    }

    // The object a form write edits; a form the Proposal creates resolves to its creator.
    private static Func<OperationEnvelope, string> WriterOf(Proposal proposal)
    {
        var createdBy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var operation in proposal.Operations)
            if (operation.EntityId is { } created && Direct(operation) is { } owner && owner != created.Value)
                createdBy.TryAdd(created.Value, owner);
        return operation =>
        {
            var key = Direct(operation) ?? operation.EntityId?.Value ?? operation.OperationId.Value;
            for (var hops = 0; hops < 8 && createdBy.TryGetValue(key, out var parent); hops++) key = parent;
            return key;
        };
    }

    private static string? Direct(OperationEnvelope operation) =>
        operation.Target?.Value ??
        (operation.After is { ValueKind: JsonValueKind.Object } after && after.TryGetProperty("owner", out var owner) &&
            owner.ValueKind == JsonValueKind.String ? owner.GetString() : null);

    // The entry that owns the object when the Baseline has it, so an entry's forms count as one object's forms.
    private static string OwnerKey(LcmCache cache, string id)
    {
        var guid = CanonicalId.TryParse(id, out var canonical) ? canonical.ToGuid() : Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty;
        if (guid != Guid.Empty && cache.ServiceLocator.ObjectRepository.TryGetObject(guid, out var found))
        {
            var cursor = found;
            while (cursor is not null and not SIL.LCModel.ILexEntry) cursor = cursor.Owner;
            if (cursor is not null) return cursor.Guid.ToString();
        }
        return id;
    }

    private static IEnumerable<string> FormStrings(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name is "text" or "form" && property.Value.ValueKind == JsonValueKind.String &&
                    property.Value.GetString() is { Length: > 0 } text)
                    yield return text;
                else
                    foreach (var nested in FormStrings(property.Value)) yield return nested;
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                foreach (var nested in FormStrings(item)) yield return nested;
    }

}
