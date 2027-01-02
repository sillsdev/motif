using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// Builds an inflection paradigm table for one lexical entry from FieldWorks stored wordform analyses
/// or from a saved Assessment in the project store. Changes nothing in the project or store.
/// </summary>
public static class ParadigmTableQuery
{
    /// <summary>Stored analyses mode: includes every FieldWorks wordform analysis referencing the lemma.</summary>
    public const string StoredSource = "stored";

    /// <summary>Approved analyses mode: includes only human-approved FieldWorks wordform analyses.</summary>
    public const string ApprovedSource = "approved";

    private const string AssessmentPrefix = "assessment:";
    private const string BareCell = "bare";
    private const string ParsedOpinion = "parsed";

    private static readonly QueryStateKind[] SupportedStates =
        [QueryStateKind.Baseline, QueryStateKind.Proposal, QueryStateKind.File];

    /// <summary>A single expected table row parsed from a TSV or JSONL file.</summary>
    internal sealed record ExpectedCellRow(string Lemma, string Cell, string Form);

    /// <summary>An observed morph sequence paired with its surface wordform and opinion.</summary>
    private sealed record ObservedAnalysis(
        string Surface,
        string Opinion,
        string? AnalysisId,
        IReadOnlyList<ObservedMorph> Morphs);

    /// <summary>One resolved morph inside an observed analysis.</summary>
    private sealed record ObservedMorph(
        IMoForm? Form,
        IMoMorphSynAnalysis? Msa,
        ILexEntryInflType? InflType);

    /// <summary>Builds the paradigm table described by <paramref name="request"/>.</summary>
    public static CommandOutcome<ParadigmTableResponse> Table(
        ParadigmTableRequest request,
        Actor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);

        if (string.IsNullOrWhiteSpace(request.Lemma))
            return CommandOutcome<ParadigmTableResponse>.Refused(new Refusal(
                RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument,
                "Name a lemma with --lemma <id-or-headword>."));

        var next = "motif paradigm table --lemma " + request.Lemma + " --project <fwdata> --at baseline";
        var atRaw = string.IsNullOrWhiteSpace(request.At) ? QueryState.BaselineText : request.At.Trim();
        if (ReadFileGuard.CheckQueryState(request.At, request.FwDataPath, actor, argument: "at") is { } atRefused)
            return CommandOutcome<ParadigmTableResponse>.Refused(atRefused);
        if (!QueryState.TryParse("at", atRaw, SupportedStates, next, out var state, out var stateRefusal) ||
            !QueryState.TryValidateProposalId("at", state, SupportedStates, out stateRefusal))
            return CommandOutcome<ParadigmTableResponse>.Refused(stateRefusal!);

        if (request.ExpectedPath is { } expectedPath &&
            ReadFileGuard.Check(expectedPath, request.FwDataPath, actor, argument: "expected_path") is { } expectedRefused)
            return CommandOutcome<ParadigmTableResponse>.Refused(expectedRefused);

        if (request.Out is { } outPath &&
            OutFileGuard.Check(outPath, request.Force, request.FwDataPath, actor) is { } outRefused)
            return CommandOutcome<ParadigmTableResponse>.Refused(outRefused);

        var (sourceMode, assessmentId, modeError) = ParseAnalysisSource(request.Analysis);
        if (modeError is not null)
            return CommandOutcome<ParadigmTableResponse>.Refused(modeError);

        if (state.Kind == QueryStateKind.File && assessmentId is not null)
            return CommandOutcome<ParadigmTableResponse>.Refused(new Refusal(
                RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument,
                "An Assessment id reads from a project's Motif store; pass --project <fwdata> instead of --at file:<fwdata>."));

        if (state.Kind != QueryStateKind.File && string.IsNullOrWhiteSpace(request.FwDataPath))
            return CommandOutcome<ParadigmTableResponse>.Refused(new Refusal(
                RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument,
                "Pass --project <fwdata>, or pass --at file:<fwdata> to read a project file in place."));

        IReadOnlyList<ExpectedCellRow>? expectedRows = null;
        if (!string.IsNullOrWhiteSpace(request.ExpectedPath))
        {
            var parsedExpected = ReadExpectedTable(request.ExpectedPath);
            if (!parsedExpected.Succeeded)
                return CommandOutcome<ParadigmTableResponse>.Refused(parsedExpected.Refusal!);
            expectedRows = parsedExpected.Value!;
        }

        var outcome = OpenCache(request.FwDataPath, state, assessmentId, (cache, atLabel, assessmentWords) =>
        {
            var lemma = ResolveLemma(cache, request.Lemma.Trim());
            if (!lemma.Succeeded)
                return CommandOutcome<ParadigmTableResponse>.Refused(lemma.Refusal!);

            return assessmentWords is not null
                ? Assemble(cache, lemma.Value!, sourceMode, atLabel, CollectAssessed(cache, lemma.Value!, assessmentWords, out var unresolved), expectedRows, unresolved)
                : Assemble(cache, lemma.Value!, sourceMode, atLabel, CollectStored(cache, lemma.Value!, approvedOnly: sourceMode == ApprovedSource), expectedRows);
        }, cancellationToken);

        if (!outcome.Succeeded) return outcome;
        var response = outcome.Value!;
        if (request.Out is { } target)
        {
            var (receipt, writeRefusal) = OutFileGuard.WriteJson(
                target, request.Force, response, response.CellCount, request.FwDataPath, actor);
            if (writeRefusal is not null)
                return CommandOutcome<ParadigmTableResponse>.Refused(writeRefusal);
            response = response with { Out = receipt };
        }
        return CommandOutcome<ParadigmTableResponse>.Success(response);
    }

    /// <summary>Builds a paradigm table from stored FieldWorks wordform analyses in <paramref name="cache"/>.</summary>
    internal static ParadigmTableResponse Build(
        LcmCache cache,
        ILexEntry lemma,
        bool approvedOnly = false,
        string at = "baseline",
        IReadOnlyList<ExpectedCellRow>? expectedRows = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(lemma);
        var source = approvedOnly ? ApprovedSource : StoredSource;
        var observed = CollectStored(cache, lemma, approvedOnly);
        var outcome = Assemble(cache, lemma, source, at, observed, expectedRows);
        return outcome.Succeeded ? outcome.Value! : throw new InvalidOperationException(outcome.Refusal!.Message);
    }

    /// <summary>Builds a paradigm table from a saved Assessment's parsed word analyses against <paramref name="cache"/>.</summary>
    internal static ParadigmTableResponse BuildFromAssessment(
        LcmCache cache,
        ILexEntry lemma,
        IReadOnlyList<AssessedWord> words,
        string source,
        string at = "baseline",
        IReadOnlyList<ExpectedCellRow>? expectedRows = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(lemma);
        ArgumentNullException.ThrowIfNull(words);
        var observed = CollectAssessed(cache, lemma, words, out var unresolved);
        var outcome = Assemble(cache, lemma, source, at, observed, expectedRows, unresolved);
        return outcome.Succeeded ? outcome.Value! : throw new InvalidOperationException(outcome.Refusal!.Message);
    }

    /// <summary>Reads an expected <c>(lemma, cell, form)</c> table from a TSV or JSONL file.</summary>
    internal static CommandOutcome<IReadOnlyList<ExpectedCellRow>> ReadExpectedTable(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path, Encoding.UTF8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return CommandOutcome<IReadOnlyList<ExpectedCellRow>>.Refused(new Refusal(
                RefusalCodes.ParadigmExpectedUnreadable, FailureReason.NotFound,
                $"The expected table '{path}' cannot be read: {exception.Message}"));
        }

        var isJsonl = path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        var rows = new List<ExpectedCellRow>();
        var sawHeader = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var lineNumber = i + 1;
            if (!isJsonl && raw.TrimStart().StartsWith('#')) continue;

            if (isJsonl)
            {
                var parsed = ParseJsonlRow(raw, path, lineNumber);
                if (!parsed.Succeeded) return CommandOutcome<IReadOnlyList<ExpectedCellRow>>.Refused(parsed.Refusal!);
                rows.Add(parsed.Value!);
                continue;
            }

            var fields = raw.Split('\t');
            if (fields.Length != 3)
                return CommandOutcome<IReadOnlyList<ExpectedCellRow>>.Refused(new Refusal(
                    RefusalCodes.ParadigmExpectedInvalid, FailureReason.InvalidArgument,
                    $"Line {lineNumber} of '{path}' must have 3 tab-separated columns (lemma, cell, form), found {fields.Length}."));

            var lemma = fields[0].Trim();
            var cell = fields[1].Trim();
            var form = fields[2].Trim();
            if (!sawHeader && rows.Count == 0 &&
                string.Equals(lemma, "lemma", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(cell, "cell", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(form, "form", StringComparison.OrdinalIgnoreCase))
            {
                sawHeader = true;
                continue;
            }
            if (lemma.Length == 0 || cell.Length == 0 || form.Length == 0)
                return CommandOutcome<IReadOnlyList<ExpectedCellRow>>.Refused(new Refusal(
                    RefusalCodes.ParadigmExpectedInvalid, FailureReason.InvalidArgument,
                    $"Line {lineNumber} of '{path}' has an empty lemma, cell, or form."));

            rows.Add(new ExpectedCellRow(Nfc(lemma), Nfc(cell), Nfc(form)));
        }

        if (rows.Count == 0)
            return CommandOutcome<IReadOnlyList<ExpectedCellRow>>.Refused(new Refusal(
                RefusalCodes.ParadigmExpectedInvalid, FailureReason.InvalidArgument,
                $"The expected table '{path}' holds no rows."));

        return CommandOutcome<IReadOnlyList<ExpectedCellRow>>.Success(rows);
    }

    private static CommandOutcome<ExpectedCellRow> ParseJsonlRow(string line, string path, int lineNumber)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryReadNonEmptyString(root, "lemma", out var lemma) ||
                !TryReadNonEmptyString(root, "cell", out var cell) ||
                !TryReadNonEmptyString(root, "form", out var form))
            {
                return CommandOutcome<ExpectedCellRow>.Refused(new Refusal(
                    RefusalCodes.ParadigmExpectedInvalid, FailureReason.InvalidArgument,
                    $"Line {lineNumber} of '{path}' must be a JSON object with non-empty string lemma, cell, and form fields."));
            }
            return CommandOutcome<ExpectedCellRow>.Success(new ExpectedCellRow(Nfc(lemma), Nfc(cell), Nfc(form)));
        }
        catch (JsonException exception)
        {
            return CommandOutcome<ExpectedCellRow>.Refused(new Refusal(
                RefusalCodes.ParadigmExpectedInvalid, FailureReason.InvalidArgument,
                $"Line {lineNumber} of '{path}' is not valid JSON: {exception.Message}"));
        }
    }

    private static bool TryReadNonEmptyString(JsonElement obj, string name, out string value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String &&
            prop.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
        {
            value = text.Trim();
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static (string SourceLabel, string? AssessmentId, Refusal? Error) ParseAnalysisSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), StoredSource, StringComparison.OrdinalIgnoreCase))
            return (StoredSource, null, null);
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, ApprovedSource, StringComparison.OrdinalIgnoreCase))
            return (ApprovedSource, null, null);
        var id = trimmed.StartsWith(AssessmentPrefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[AssessmentPrefix.Length..].Trim()
            : trimmed;
        if (id.Length == 0)
            return ("", null, new Refusal(
                RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument,
                "--analysis takes stored, approved, or an Assessment id (optionally prefixed with assessment:)."));
        return (AssessmentPrefix + id, id, null);
    }

    private static CommandOutcome<AssessmentRecord> ReadAssessment(MotifDatabase database, string assessmentId)
    {
        var missing = CommandOutcome<AssessmentRecord>.Refused(new Refusal(
            RefusalCodes.ParadigmAnalysisUnavailable, FailureReason.NotFound,
            $"No Assessment '{assessmentId}' was found in this project. Pass stored, approved, or an id returned by motif overview."));
        AssessmentRecord record;
        try { record = new AssessmentRepository(database).Get(assessmentId); }
        catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException) { return missing; }
        return record.Words is not null
            ? CommandOutcome<AssessmentRecord>.Success(record)
            : missing;
    }

    private static Refusal? ValidateAssessmentState(AssessmentRecord record, QueryState state, BaselineRecord? baseline)
    {
        if (record.ProposalId is { } assessedProposal)
        {
            if (state.Kind == QueryStateKind.Baseline)
                return new Refusal(RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument,
                    $"Assessment '{record.AssessmentId}' was recorded against Proposal '{assessedProposal.Value}', not Baseline. Pass --at {assessedProposal.Value}.");
            if (state.Kind == QueryStateKind.Proposal &&
                (!CanonicalId.TryParse(state.Value, out var requestedProposal) || requestedProposal != assessedProposal))
                return new Refusal(RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument,
                    $"Assessment '{record.AssessmentId}' was recorded against Proposal '{assessedProposal.Value}', not Proposal '{state.Value}'. Pass --at {assessedProposal.Value}.");
            return null;
        }

        if (state.Kind == QueryStateKind.Proposal)
            return new Refusal(RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument,
                $"Assessment '{record.AssessmentId}' was recorded against a Baseline, not Proposal '{state.Value}'. Omit --at or pass --at baseline.");

        if (baseline is null) return null;
        BaselineToken? assessedToken;
        try { assessedToken = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions()); }
        catch (Exception exception) when (exception is JsonException or ArgumentException) { assessedToken = null; }
        if (assessedToken is null || !baseline.Token.HasSameSemanticIdentity(assessedToken))
            return new Refusal(RefusalCodes.ParadigmInvalidRequest, FailureReason.InvalidArgument,
                $"Assessment '{record.AssessmentId}' was recorded against a different Baseline than the current Baseline, so its morph ids cannot be resolved against --at baseline.");
        return null;
    }

    private static CommandOutcome<ILexEntry> ResolveLemma(LcmCache cache, string selector)
    {
        var repo = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        if (CanonicalId.TryParse(selector, out var canonical) &&
            repo.TryGetObject(canonical.ToGuid(), out var byCanonical))
            return CommandOutcome<ILexEntry>.Success(byCanonical);

        if (Guid.TryParse(selector, out var guid) &&
            repo.TryGetObject(guid, out var byGuid))
            return CommandOutcome<ILexEntry>.Success(byGuid);

        var target = Nfc(selector);
        var entries = repo.AllInstances().OrderBy(entry => entry.Guid).ToList();
        var matches = entries
            .Where(entry => string.Equals(Nfc(entry.HeadWord?.Text ?? ""), target, StringComparison.Ordinal))
            .ToList();

        // Fall back to lexeme or citation form so bare homograph spellings match every entry sharing them.
        if (matches.Count == 0)
        {
            matches = entries
                .Where(entry =>
                    (entry.LexemeFormOA is { } lexeme &&
                     string.Equals(NonEmptyNfc(LexiconReader.FormText(cache, lexeme)), target, StringComparison.Ordinal)) ||
                    string.Equals(NonEmptyNfc(WritingSystemTextReader.First(cache, entry.CitationForm).Text), target, StringComparison.Ordinal))
                .ToList();
        }

        if (matches.Count == 1)
            return CommandOutcome<ILexEntry>.Success(matches[0]);

        if (matches.Count > 1)
        {
            var ids = string.Join(", ", matches.Select(entry => CanonicalId.FromGuid(entry.Guid).Value));
            return CommandOutcome<ILexEntry>.Refused(new Refusal(
                RefusalCodes.ParadigmLemmaAmbiguous, FailureReason.InvalidArgument,
                $"Multiple lexical entries match '{target}': {ids}. Pass one of these canonical ids to --lemma."));
        }

        return CommandOutcome<ILexEntry>.Refused(new Refusal(
            RefusalCodes.ParadigmLemmaNotFound, FailureReason.NotFound,
            $"No lexical entry matched --lemma '{selector}'. Check entries with motif query entries."));
    }

    private static List<ObservedAnalysis> CollectStored(LcmCache cache, ILexEntry lemma, bool approvedOnly)
    {
        var results = new List<ObservedAnalysis>();
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances()
                     .OrderBy(item => item.Guid))
        {
            var surface = WritingSystemTextReader.First(cache, wordform.Form).Text;
            if (string.IsNullOrEmpty(surface)) continue;
            var approved = wordform.HumanApprovedAnalyses.ToHashSet();
            var disapproved = wordform.HumanDisapprovedParses.ToHashSet();
            foreach (var analysis in wordform.AnalysesOC.OrderBy(item => item.Guid))
            {
                var isApproved = approved.Contains(analysis);
                if (approvedOnly && !isApproved) continue;
                var morphs = analysis.MorphBundlesOS
                    .Select(bundle => new ObservedMorph(bundle.MorphRA, bundle.MsaRA, bundle.InflTypeRA))
                    .ToList();
                if (!ContainsLemma(lemma, morphs)) continue;
                var opinion = isApproved ? ReadingGrade.Approved
                    : disapproved.Contains(analysis) ? ReadingGrade.Disapproved
                    : ReadingGrade.Candidate;
                results.Add(new ObservedAnalysis(Nfc(surface), opinion, CanonicalId.FromGuid(analysis.Guid).Value, morphs));
            }
        }
        return results;
    }

    private static List<ObservedAnalysis> CollectAssessed(
        LcmCache cache,
        ILexEntry lemma,
        IReadOnlyList<AssessedWord> words,
        out int unresolvedMorphCount)
    {
        var results = new List<ObservedAnalysis>();
        unresolvedMorphCount = 0;
        var objectRepo = cache.ServiceLocator.ObjectRepository;
        foreach (var word in words.OrderBy(item => item.Word, StringComparer.Ordinal))
        {
            if (word.Morphology?.Analyses is not { Count: > 0 } analyses) continue;
            foreach (var analysis in analyses)
            {
                var morphs = new List<ObservedMorph>(analysis.Morphs.Count);
                foreach (var morph in analysis.Morphs)
                {
                    IMoForm? form = null;
                    IMoMorphSynAnalysis? msa = null;
                    ILexEntryInflType? inflType = null;
                    if (!string.IsNullOrWhiteSpace(morph.Form))
                    {
                        if (TryParseObjectGuid(morph.Form, out var formGuid) && objectRepo.TryGetObject(formGuid, out var formObj))
                            form = formObj as IMoForm;
                        if (form is null) unresolvedMorphCount++;
                    }
                    if (!string.IsNullOrWhiteSpace(morph.Msa))
                    {
                        if (TryParseObjectGuid(morph.Msa, out var msaGuid) && objectRepo.TryGetObject(msaGuid, out var msaObj))
                            msa = msaObj as IMoMorphSynAnalysis;
                        if (msa is null) unresolvedMorphCount++;
                    }
                    if (!string.IsNullOrWhiteSpace(morph.InflType))
                    {
                        if (TryParseObjectGuid(morph.InflType, out var inflGuid) && objectRepo.TryGetObject(inflGuid, out var inflObj))
                            inflType = inflObj as ILexEntryInflType;
                        if (inflType is null) unresolvedMorphCount++;
                    }
                    morphs.Add(new ObservedMorph(form, msa, inflType));
                }
                if (!ContainsLemma(lemma, morphs)) continue;
                results.Add(new ObservedAnalysis(Nfc(word.Word), ParsedOpinion, null, morphs));
            }
        }
        return results;
    }

    private static bool ContainsLemma(ILexEntry lemma, IReadOnlyList<ObservedMorph> morphs) =>
        morphs.Any(morph => morph.Msa?.Owner?.Guid == lemma.Guid || morph.Form?.Owner?.Guid == lemma.Guid);

    private static CommandOutcome<ParadigmTableResponse> Assemble(
        LcmCache cache,
        ILexEntry lemma,
        string source,
        string at,
        IReadOnlyList<ObservedAnalysis> observed,
        IReadOnlyList<ExpectedCellRow>? expectedRows,
        int unresolvedMorphCount = 0)
    {
        var cells = new SortedDictionary<string, CellBuilder>(StringComparer.Ordinal);
        var distinctForms = new HashSet<string>(StringComparer.Ordinal);

        foreach (var analysis in observed)
        {
            var features = new SortedSet<string>(StringComparer.Ordinal);
            var slots = new SortedSet<string>(StringComparer.Ordinal);
            var affixes = new List<string>();
            var inflTypes = new List<string>();
            string? allomorph = null;

            foreach (var morph in analysis.Morphs)
            {
                var belongsToLemma = morph.Msa?.Owner?.Guid == lemma.Guid || morph.Form?.Owner?.Guid == lemma.Guid;
                if (belongsToLemma)
                {
                    if (allomorph is null && morph.Form is not null)
                        allomorph = NonEmptyNfc(LexiconReader.FormText(cache, morph.Form));
                }
                else
                {
                    if (morph.Msa is IMoInflAffMsa inflMsa)
                    {
                        AddFeatures(cache, inflMsa.InflFeatsOA, features);
                        foreach (var slot in inflMsa.SlotsRC)
                            if (NonEmptyNfc(LexiconReader.Text(cache, slot.Name)) is { } slotName)
                                slots.Add(slotName);
                    }
                    var label = MorphLabel(cache, morph);
                    if (label is not null) affixes.Add(label);
                }

                if (morph.InflType is { } inflType)
                {
                    AddFeatures(cache, inflType.InflFeatsOA, features);
                    foreach (var slot in inflType.SlotsRC)
                        if (NonEmptyNfc(LexiconReader.Text(cache, slot.Name)) is { } slotName)
                            slots.Add(slotName);
                    if ((NonEmptyNfc(LexiconReader.Text(cache, inflType.Abbreviation)) ??
                         NonEmptyNfc(LexiconReader.Text(cache, inflType.Name))) is { } typeName)
                        inflTypes.Add(typeName);
                }
            }

            var key = features.Count > 0
                ? "[" + string.Join(", ", features) + "]"
                : affixes.Count > 0
                    ? string.Join("+", affixes)
                    : inflTypes.Count > 0
                        ? string.Join("+", inflTypes)
                        : BareCell;

            if (!cells.TryGetValue(key, out var builder))
                cells[key] = builder = new CellBuilder();
            builder.Features.UnionWith(features);
            builder.Slots.UnionWith(slots);
            foreach (var affix in affixes)
                if (!builder.Affixes.Contains(affix, StringComparer.Ordinal))
                    builder.Affixes.Add(affix);
            builder.Forms.Add(analysis.Surface);
            builder.Attested.Add(new ParadigmCellForm(analysis.Surface, analysis.Opinion, allomorph, analysis.AnalysisId));
            distinctForms.Add(analysis.Surface);
        }

        var cellList = cells.Select(pair => new ParadigmCell(
            pair.Key,
            [.. pair.Value.Features],
            [.. pair.Value.Slots],
            [.. pair.Value.Affixes],
            [.. pair.Value.Forms],
            [.. pair.Value.Attested
                .OrderBy(item => item.Form, StringComparer.Ordinal)
                .ThenBy(item => item.Opinion, StringComparer.Ordinal)
                .ThenBy(item => item.AnalysisId ?? "", StringComparer.Ordinal)]))
            .ToArray();

        var lemmaId = CanonicalId.FromGuid(lemma.Guid).Value;
        var headword = Nfc(lemma.HeadWord?.Text ?? "");
        var category = lemma.MorphoSyntaxAnalysesOC
            .OfType<IMoStemMsa>()
            .Select(msa => msa.PartOfSpeechRA is { } pos ? NonEmptyNfc(LexiconReader.Text(cache, pos.Name)) : null)
            .FirstOrDefault(name => name is not null);

        ParadigmComparison? comparison = null;
        if (expectedRows is not null)
        {
            var compared = Compare(cache, lemma, headword, cellList, expectedRows);
            if (!compared.Succeeded) return CommandOutcome<ParadigmTableResponse>.Refused(compared.Refusal!);
            comparison = compared.Value!;
        }
        return CommandOutcome<ParadigmTableResponse>.Success(new ParadigmTableResponse(
            lemmaId, headword, category, source, at, cellList.Length, distinctForms.Count, cellList)
        {
            Comparison = comparison,
            UnresolvedMorphCount = unresolvedMorphCount > 0 ? unresolvedMorphCount : null,
        });
    }

    private static CommandOutcome<ParadigmComparison> Compare(
        LcmCache cache,
        ILexEntry lemma,
        string headword,
        IReadOnlyList<ParadigmCell> observedCells,
        IReadOnlyList<ExpectedCellRow> expectedRows)
    {
        var lemmaCanonical = CanonicalId.FromGuid(lemma.Guid).Value;
        var lemmaGuid = lemma.Guid.ToString("D");
        var lexemeForm = lemma.LexemeFormOA is { } lexeme ? NonEmptyNfc(LexiconReader.FormText(cache, lexeme)) : null;
        var citationForm = NonEmptyNfc(WritingSystemTextReader.First(cache, lemma.CitationForm).Text);

        var expectedByCell = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var matchedRowCount = 0;
        foreach (var row in expectedRows)
        {
            if (!MatchesLemma(row.Lemma, lemmaCanonical, lemmaGuid, headword, lexemeForm, citationForm)) continue;
            matchedRowCount++;
            if (!expectedByCell.TryGetValue(row.Cell, out var forms))
                expectedByCell[row.Cell] = forms = new SortedSet<string>(StringComparer.Ordinal);
            forms.Add(row.Form);
        }

        if (matchedRowCount == 0)
            return CommandOutcome<ParadigmComparison>.Refused(new Refusal(
                RefusalCodes.ParadigmExpectedInvalid, FailureReason.InvalidArgument,
                $"No rows in the expected table matched lemma '{headword}' ({lemmaCanonical}). Use the entry's canonical id, GUID, headword, lexeme form, or citation form."));

        var matched = 0;
        var mismatched = new List<ParadigmMismatch>();
        var unexpected = new List<ParadigmUnexpectedCell>();
        var readCells = new HashSet<string>(StringComparer.Ordinal);

        foreach (var cell in observedCells)
        {
            if (!expectedByCell.TryGetValue(cell.Cell, out var expectedForms))
            {
                foreach (var item in cell.Attested)
                    unexpected.Add(new ParadigmUnexpectedCell(cell.Cell, item.Form, item.Opinion));
                continue;
            }
            readCells.Add(cell.Cell);
            foreach (var item in cell.Attested)
            {
                if (expectedForms.Contains(item.Form))
                    matched++;
                else
                    mismatched.Add(new ParadigmMismatch(cell.Cell, [.. expectedForms], item.Form, item.Opinion));
            }
        }

        var missing = expectedByCell
            .Where(pair => !readCells.Contains(pair.Key))
            .Select(pair => new ParadigmMissingCell(pair.Key, [.. pair.Value]))
            .ToArray();

        return CommandOutcome<ParadigmComparison>.Success(new ParadigmComparison(matched, mismatched, unexpected, missing));
    }

    private static bool MatchesLemma(
        string rowLemma,
        string canonical,
        string guid,
        string headword,
        string? lexemeForm,
        string? citationForm)
    {
        if (string.Equals(rowLemma, canonical, StringComparison.Ordinal)) return true;
        if (Guid.TryParse(rowLemma, out var parsed) &&
            string.Equals(parsed.ToString("D"), guid, StringComparison.OrdinalIgnoreCase))
            return true;
        var normalized = Nfc(rowLemma);
        return (headword.Length > 0 && string.Equals(normalized, headword, StringComparison.Ordinal)) ||
               (lexemeForm is not null && string.Equals(normalized, lexemeForm, StringComparison.Ordinal)) ||
               (citationForm is not null && string.Equals(normalized, citationForm, StringComparison.Ordinal));
    }

    private static void AddFeatures(LcmCache cache, IFsFeatStruc? structure, SortedSet<string> target)
    {
        if (structure is null) return;
        foreach (var spec in structure.FeatureSpecsOC)
        {
            if (spec.FeatureRA is null) continue;
            var name = NonEmptyNfc(LexiconReader.Text(cache, spec.FeatureRA.Abbreviation)) ??
                       NonEmptyNfc(LexiconReader.Text(cache, spec.FeatureRA.Name));
            if (name is null) continue;
            var value = spec switch
            {
                IFsClosedValue { ValueRA: { } closed } =>
                    NonEmptyNfc(LexiconReader.Text(cache, closed.Abbreviation)) ??
                    NonEmptyNfc(LexiconReader.Text(cache, closed.Name)),
                IFsComplexValue { ValueOA: IFsFeatStruc nested } => BracketNested(cache, nested),
                _ => null,
            };
            target.Add(value is null ? name : name + ":" + value);
        }
    }

    private static string? BracketNested(LcmCache cache, IFsFeatStruc structure)
    {
        var nested = new SortedSet<string>(StringComparer.Ordinal);
        AddFeatures(cache, structure, nested);
        return nested.Count == 0 ? null : "[" + string.Join(", ", nested) + "]";
    }

    private static string? MorphLabel(LcmCache cache, ObservedMorph morph)
    {
        if (morph.Msa?.Owner is ILexEntry owner &&
            owner.SensesOS.FirstOrDefault() is { } sense &&
            NonEmptyNfc(WritingSystemTextReader.BestAnalysis(cache, sense.Gloss).Text) is { } gloss)
            return gloss;
        if (morph.Form is not null && NonEmptyNfc(LexiconReader.FormText(cache, morph.Form)) is { } form)
            return form;
        return null;
    }

    private static bool TryParseObjectGuid(string? id, out Guid guid)
    {
        guid = Guid.Empty;
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (Guid.TryParse(id, out guid)) return true;
        if (CanonicalId.TryParse(id, out var canonical))
        {
            guid = canonical.ToGuid();
            return true;
        }
        return false;
    }

    private static string Nfc(string text) => text.Normalize(NormalizationForm.FormC);

    private static string? NonEmptyNfc(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim().Normalize(NormalizationForm.FormC);

    private static CommandOutcome<T> OpenCache<T>(
        string? projectPath,
        QueryState state,
        string? assessmentId,
        Func<LcmCache, string, IReadOnlyList<AssessedWord>?, CommandOutcome<T>> use,
        CancellationToken cancellationToken) where T : class
    {
        if (state.Kind == QueryStateKind.File)
        {
            if (!File.Exists(state.Value))
                return CommandOutcome<T>.Refused(new Refusal(
                    RefusalCodes.ParadigmAnalysisUnavailable, FailureReason.NotFound,
                    $"The project file '{state.Value}' does not exist."));
            using var file = BaselineReadCache.Open(state.Value);
            return use(file.Cache, state.ToString(), null);
        }

        return ProjectStoreCommand.ReadExisting(projectPath ?? "",
            CommandOutcome<T>.Refused(new Refusal(
                RefusalCodes.ParadigmAnalysisUnavailable, FailureReason.NotFound,
                BaselineAdvice.Missing("There is no Baseline to read.", projectPath ?? ""))),
            (database, project) =>
            {
                AssessmentRecord? assessment = null;
                if (assessmentId is not null)
                {
                    var read = ReadAssessment(database, assessmentId);
                    if (!read.Succeeded) return CommandOutcome<T>.Refused(read.Refusal!);
                    assessment = read.Value!;
                }

                if (state.Kind == QueryStateKind.Proposal)
                {
                    if (assessment is not null && ValidateAssessmentState(assessment, state, baseline: null) is { } mismatch)
                        return CommandOutcome<T>.Refused(mismatch);
                    var traced = TracedGrammar.Resolve(database, project, state.Value, cancellationToken);
                    if (!traced.Succeeded) return CommandOutcome<T>.Refused(traced.Refusal!);
                    using var after = traced.Value!;
                    using var trial = BaselineReadCache.Open(after.FwDataPath);
                    return use(trial.Cache, after.TracedAgainst, assessment?.Words);
                }

                var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project));
                if (baseline is null)
                    return CommandOutcome<T>.Refused(BaselineAdvice.Unavailable(database, project,
                        RefusalCodes.ParadigmAnalysisUnavailable, "The project has no Baseline yet."));
                if (assessment is not null && ValidateAssessmentState(assessment, state, baseline) is { } baselineMismatch)
                    return CommandOutcome<T>.Refused(baselineMismatch);
                if (!File.Exists(baseline.FwDataPath))
                    return CommandOutcome<T>.Refused(BaselineAdvice.BusyIfCapturing(database, project)
                        ?? new Refusal(RefusalCodes.ParadigmAnalysisUnavailable, FailureReason.NotFound,
                            "The current Baseline file is missing. Capture a new Baseline before reading."));
                using var reader = BaselineReadCache.Open(baseline.FwDataPath);
                return use(reader.Cache, QueryState.BaselineText, assessment?.Words);
            });
    }

    private sealed class CellBuilder
    {
        public SortedSet<string> Features { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Slots { get; } = new(StringComparer.Ordinal);
        public List<string> Affixes { get; } = [];
        public SortedSet<string> Forms { get; } = new(StringComparer.Ordinal);
        public List<ParadigmCellForm> Attested { get; } = [];
    }
}
