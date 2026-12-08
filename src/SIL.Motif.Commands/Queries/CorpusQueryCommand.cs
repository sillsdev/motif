using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Phon;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;

namespace SIL.Motif.Commands.Queries;

/// <summary>Queries a plain corpus word list. It needs no project or Trial and reads only the files named.</summary>
public static class CorpusQueryCommand
{
    /// <summary>Finds the word pairs of the corpus that differ only by an affix.</summary>
    public static CommandOutcome<PairsQueryResponse> Pairs(PairsQueryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var differ = request.Differ?.Trim().ToLowerInvariant() switch { "suffix" => PairsDiffer.Suffix, "prefix" => PairsDiffer.Prefix, _ => (PairsDiffer?)null };
        if (differ is null) return Refuse(RefusalCodes.QueryCorpusInvalid, "differ must be 'suffix' or 'prefix'.");
        var resolved = ProjectSources.Resolve(request.CorpusPath, request.ProjectPath);
        if (!resolved.Succeeded) return CommandOutcome<PairsQueryResponse>.Refused(resolved.Refusal!);
        CorpusWordList corpus;
        try
        {
            var segments = request.SegmentsPath is { Length: > 0 } path ? CorpusSegments.Load(path) : CorpusSegments.None;
            corpus = CorpusWordList.LoadMany(CorpusWordList.SplitSources(resolved.Value!.Path), new CorpusOptions(request.FoldCase, segments, request.SplitHyphens), out _);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
        {
            return Refuse(RefusalCodes.QueryCorpusUnreadable, exception.Message);
        }
        var options = new PairsOptions(differ.Value, request.X, request.Having, request.MaxXLength ?? 4, request.MaxResults ?? 100, request.Examples ?? 5);
        try
        {
            var result = PairsAnalysis.Run(corpus, options);
            var summary = new CorpusSummary(resolved.Value!.Path, corpus.TypeCount, corpus.TokenCount, corpus.SegmentationLabel, request.FoldCase, Origin: resolved.Value.Origin);
            return CommandOutcome<PairsQueryResponse>.Success(PairsQueryResponse.From(summary, result));
        }
        catch (QueryRefusalException refused)
        {
            return CommandOutcome<PairsQueryResponse>.Refused(refused.Refusal);
        }
        catch (ArgumentException exception)
        {
            return Refuse(RefusalCodes.QueryCorpusInvalid, exception.Message);
        }
    }

    /// <summary>The default number of rows a corpus forms query returns.</summary>
    public const int DefaultLimit = 100;

    /// <summary>
    /// Finds the words of the corpus that satisfy a query expression. A <c>phon</c> or <c>env</c> predicate needs
    /// <see cref="CorpusFormsRequest.GrammarPath"/>: PanGloss, loading that grammar, segments the words and names the natural classes.
    /// </summary>
    public static CommandOutcome<CorpusFormsResponse> Forms(CorpusFormsRequest request, string? parserPath = null,
        CancellationToken cancellationToken = default, Action<string>? notice = null) =>
        Forms(request, parserPath, cancellationToken, indexBuilder: null, notice: notice);

    // A test passes the parser that replays recorded replies in place of the resident one.
    internal static CommandOutcome<CorpusFormsResponse> Forms(CorpusFormsRequest request, string? parserPath,
        CancellationToken cancellationToken,
        IRealizesIndexBuilder? indexBuilder = null, string? cacheRoot = null, Action<string>? notice = null, MorphCatalog? catalog = null,
        IRealizesGrammar? realizesGrammar = null, Func<MorphItem, string?>? entryOfForm = null, bool allowIndexBuild = true,
        IDictionary<string, double>? phases = null, CatalogRead? read = null, StructuralInputs? structural = null, Func<string, WordformInventory>? wordforms = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Every refusal that needs no grammar, project or parse comes first, so a bad flag or expression costs nothing.
        var early = CheckEarly(request, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, realizesGrammar, entryOfForm, allowIndexBuild, read, structural);
        if (!early.Succeeded) return early;
        var states = CorpusStates.Resolve(request, cancellationToken);
        if (!states.Succeeded) return CommandOutcome<CorpusFormsResponse>.Refused(states.Refusal!);
        using var resolved = states.Value!;
        if (resolved.Notes.Count == 0)
            return FormsAt(request, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, realizesGrammar, entryOfForm,
                allowIndexBuild, phases, read, structural, wordforms: wordforms);
        var timed = phases ?? new Dictionary<string, double>(StringComparer.Ordinal);
        var outcome = FormsAt(resolved.Request, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, realizesGrammar,
            entryOfForm, allowIndexBuild, timed, read, structural, wordforms: wordforms);
        if (!outcome.Succeeded) return outcome;
        var spent = (timed.TryGetValue("index-build", out var buildMs) ? buildMs : 0);
        var notes = resolved.Notes.Select(note => note.Label == "scratch"
            ? note with { Note = note.Note + (spent > 0 ? $"; building it took {spent / 1000:N1} s" : "; its parse index was already cached") }
            : note).ToList();
        return CommandOutcome<CorpusFormsResponse>.Success(outcome.Value! with { States = notes });
    }

    /// <summary>Runs the checks that need no grammar, project or parse over the request as it will read once its states resolve; the value of a success is not meaningful.</summary>
    internal static CommandOutcome<CorpusFormsResponse> CheckEarly(CorpusFormsRequest request, string? parserPath = null, CancellationToken cancellationToken = default,
        IRealizesIndexBuilder? indexBuilder = null, string? cacheRoot = null, Action<string>? notice = null, MorphCatalog? catalog = null,
        IRealizesGrammar? realizesGrammar = null, Func<MorphItem, string?>? entryOfForm = null, bool allowIndexBuild = true, CatalogRead? read = null,
        StructuralInputs? structural = null)
    {
        var preview = CorpusStates.Preview(request);
        if (!preview.Succeeded) return CommandOutcome<CorpusFormsResponse>.Refused(preview.Refusal!);
        if (request.At is null && request.Vs is null) return CommandOutcome<CorpusFormsResponse>.Success(null!);
        return FormsAt(preview.Value!, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, realizesGrammar, entryOfForm,
            allowIndexBuild, null, read, structural, validateOnly: true);
    }

    private static CommandOutcome<CorpusFormsResponse> FormsAt(CorpusFormsRequest request, string? parserPath,
        CancellationToken cancellationToken,
        IRealizesIndexBuilder? indexBuilder, string? cacheRoot, Action<string>? notice, MorphCatalog? catalog,
        IRealizesGrammar? realizesGrammar, Func<MorphItem, string?>? entryOfForm, bool allowIndexBuild,
        IDictionary<string, double>? phases, CatalogRead? read, StructuralInputs? structural, bool validateOnly = false,
        Func<string, WordformInventory>? wordforms = null)
    {
        var readLimits = new Lazy<ParseLimitsUsed>(() => ParseReadLimits.For(request.ProjectPath, request.At, parserPath));
        if (!allowIndexBuild)
        {
            var inner = indexBuilder;
            indexBuilder = new NoBuildIndexBuilder(() => inner ?? RealizesQuery.BatchBuilder(parserPath, readLimits.Value));
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Phase(string name, double since) { if (phases is not null) phases[name] = Math.Round((phases.TryGetValue(name, out var spent) ? spent : 0) + clock.Elapsed.TotalMilliseconds - since, 1); }
        QueryExpr? where;
        var limit = request.Limit ?? DefaultLimit;
        string segmentTest;
        var groupColumns = request.GroupBy is null ? null : request.GroupBy.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var wantsCauses = groupColumns is ["cause"];
        var retire = new List<ReadingTarget>();
        var listed = new RealizesListed();
        QueryExpr? printed = null;
        TwinSet? twins = null;
        if (request.CountBy is not null && !string.Equals(request.CountBy, "morph-seq", StringComparison.Ordinal)) return Invalid("count-by is 'morph-seq'.");
        var wantsMorphSeqs = request.CountBy is not null;
        if (request.GroupBy is not null)
        {
            if (groupColumns is not { Length: 1 or 2 } || groupColumns.Distinct(StringComparer.Ordinal).Count() != groupColumns.Length)
                return InvalidGroup(groupColumns?.Any(SuffixColumn.IsColumn) == true
                    ? "group-by is one or two different columns. A comma ends a column, so a suffix pattern cannot contain one."
                    : "group-by is 'cause' or one or two different columns, such as parse.state or parse.state,shape.");
            if (!wantsCauses && groupColumns.Select((column, index) => (column, index)).FirstOrDefault(pair => !CorpusFormsQuery.IsCorpusGroupColumn(pair.column)) is { column: not null } found)
            {
                var unknown = found.column;
                if (RemovedChange(unknown)) return RenamedChange(unknown);
                if (found.index > 0 && SuffixColumn.IsColumn(groupColumns[found.index - 1]))
                    return InvalidGroup($"'{unknown}' is not a column. A comma ends a --group-by column, so a suffix pattern cannot contain one (a{{1,2}} is split after 'a{{1'); write {{1}}|{{2}} alternatives instead.");
                return InvalidGroup($"group-by is 'cause' or a column of the words (form, tokens, parse.state, readings, shape, syllables, fold, initial:n, final:n, suffix:<pattern>, and with --vs change.kind, vs.parse.state, vs.readings, vs.signature), not '{unknown}'.");
            }
        }
        foreach (var suffixColumn in wantsCauses ? [] : groupColumns?.Where(SuffixColumn.IsColumn) ?? [])
            if (SuffixColumn.Problem(suffixColumn) is { } suffixProblem) return CommandOutcome<CorpusFormsResponse>.Refused(WithGroupNext(suffixProblem));
        if (request.Sum is not null && !string.Equals(request.Sum, "tokens", StringComparison.Ordinal)) return Invalid("sum is 'tokens'.");
        if (request.Sample is < 1) return Invalid("sample is a positive whole number.");
        if (request.Seed is not null && request.Sample is null) return Invalid("seed goes with sample.");
        if (request.WithCounts && request.WriteWords is null) return Invalid("with-counts goes with write-words.");
        if (request.WriteWords is { } target0 && string.IsNullOrWhiteSpace(target0)) return Invalid("write-words names a file.");
        var groupsColumns = wantsCauses ? null : groupColumns;
        // Refused before the slow parse index is built.
        if (request.WriteWords is { } early && File.Exists(early) && !request.Force) return WriteWordsExists(early);
        foreach (var text in request.WhatIfRetire ?? [])
        {
            if (ReadingTarget.TryParse(text, out var target)) retire.Add(target);
            else if (FormsMorphemeResolver.TryGuid(text, out var guid)) retire.Add(new ReadingTarget("id", guid));
            else return Invalid($"--at retire: takes entry:<id>, msa:<id> or form:<id>, or a bare id, not '{text}'.");
        }
        var wantsDraft = request.WhatIfDraft is not null;
        if (wantsDraft && (string.IsNullOrWhiteSpace(request.WhatIfDraft) || request.WhatIfRetire is not null)) return Invalid("--at draft: names a Draft or Proposal and is not combined with retire:.");
        if (request.Out is not null && string.IsNullOrWhiteSpace(request.Out)) return Invalid("--out names a file.");
        if (request.Format is not null && (request.Out is null || wantsDraft)) return Invalid("--format goes with --out and not with --at draft: (its structural-words file is fixed). Next: motif query corpus forms ... --out rows.tsv --format tsv");
        if (request.Format is not null and not ("tsv" or "jsonl")) return Invalid($"--format is tsv or jsonl, not {request.Format}. Next: motif query corpus forms ... --out rows.tsv --format tsv");
        if (request.Out is { } existing && !request.Force)
        {
            bool taken;
            try { taken = File.Exists(Path.GetFullPath(existing)); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            { return Invalid($"out: '{existing}' is not a usable file name: {exception.Message}"); }
            if (taken) return OutExists(existing);
        }
        if (wantsDraft && structural?.Steps is null && string.IsNullOrWhiteSpace(request.ProjectPath)) return Invalid("--at draft: reads the Draft from the project: give --project <fwdata>.");
        var readingsOnly = wantsCauses || wantsMorphSeqs || wantsDraft || request.WhatIfRetire is { Count: > 0 };
        if (request.WhatIfRetire is { Count: 0 }) return Invalid("--at retire: needs at least one id.");
        if ((request.Where is null) == (request.QueryJson is null) && !((readingsOnly || groupsColumns is not null || request.BaselineGrammarPath is not null || request.Approved is not null || request.ApprovedAnalyses is not null || request.Sum is not null || request.Sample is not null || request.WriteWords is not null) && request.Where is null && request.QueryJson is null))
            return Invalid("Give the query as --where <expression> or as --query-json, one of the two.");
        if (limit < 1) return Invalid("limit is a positive whole number.");
        if (!ResultPaging.TryOffset(request.Cursor, out var offset)) return Invalid("cursor must be the nextCursor a previous page returned.");
        IReadOnlyList<DraftStep>? draftSteps = structural?.Steps;
        ApprovedReadingsFile.Content? approvedWords = null;
        try
        {
            if (request.Approved is { } approvedPath)
            {
                if (string.IsNullOrWhiteSpace(approvedPath)) return Invalid("approved names a file of approved readings.");
                if (string.IsNullOrWhiteSpace(request.GrammarPath)) return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar("--approved").Refusal);
                approvedWords = ApprovedReadingsFile.Read(approvedPath, request.FoldCase);
            }
            else if (request.ApprovedAnalyses is { Count: > 0 } held)
            {
                if (string.IsNullOrWhiteSpace(request.GrammarPath)) return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar("the project's approved analyses").Refusal);
                approvedWords = new ApprovedReadingsFile.Content(request.FoldCase
                    ? held.GroupBy(pair => pair.Key.ToLowerInvariant(), StringComparer.Ordinal).ToDictionary(group => group.Key,
                        group => (IReadOnlyList<string>)[.. group.SelectMany(pair => pair.Value).Distinct(StringComparer.Ordinal)], StringComparer.Ordinal)
                    : held, 0, ApprovedAnalysisKey.Of);
            }
            if (request.Where is null && request.QueryJson is null) { where = null; segmentTest = PhonSegmentTest.Normalize(request.SegmentTest, "segment-test"); }
            else if (request.QueryJson is { } json)
            {
                if (!QueryDocument.TryParse(json, out var document, out var documentRefusal))
                    return CommandOutcome<CorpusFormsResponse>.Refused(documentRefusal);
                if (document.From != QuerySources.Forms)
                    return Invalid("A corpus holds forms only; the document's from must be forms.");
                where = document.Where;
                limit = request.Limit ?? document.Limit ?? DefaultLimit;
                segmentTest = PhonSegmentTest.Normalize(request.SegmentTest ?? document.SegmentTest, request.SegmentTest is null ? "segmentTest" : "segment-test");
            }
            else
            {
                if (!QueryExprText.TryParse(request.Where!, out where, out var textRefusal))
                    return CommandOutcome<CorpusFormsResponse>.Refused(textRefusal);
                segmentTest = PhonSegmentTest.Normalize(request.SegmentTest, "segment-test");
            }
            printed = where;
            var vsTerms = new List<QueryVs>();
            where = VsTerms.Extract(where, vsTerms);
            if (vsTerms.Count > 0)
            {
                if (request.BaselineGrammarPath is null)
                    return Invalid($"vs.{QueryExprText.Print(vsTerms[0].Item)} is a term of --vs; give the state to compare with, such as --vs baseline.");
                var sets = new List<IReadOnlyList<string>>();
                foreach (var term in vsTerms)
                {
                    var sub = request with
                    {
                        Where = QueryExprText.Print(term.Item), QueryJson = null, GrammarPath = request.BaselineGrammarPath, BaselineGrammarPath = null, At = null, Vs = null,
                        WhatIfDraft = null, WhatIfRetire = null, Limit = int.MaxValue, Cursor = null, GroupBy = null, Sample = null, Seed = null, Out = null, WriteWords = null,
                        WithCounts = false, Twin = null, Approved = null, Sum = null, CountBy = null, ByMorph = false, ApprovedAnalyses = null,
                    };
                    var inner = FormsAt(sub, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, null, entryOfForm, allowIndexBuild, null, read, structural, validateOnly);
                    if (!inner.Succeeded) return inner;
                    if (validateOnly) { sets.Add([]); continue; }
                    sets.Add([.. inner.Value!.Rows.Select(row => row.Form)]);
                }
                where = VsTerms.Substitute(where, sets);
            }
            if (RealizesFiles.Has(where)) where = RealizesFiles.Expand(where, listed);
            if (request.Twin is { Count: 0 }) return Invalid("twin takes a template such as '$1ில்'.");
            if (request.Twin is { Count: > 0 } templates)
            {
                try { twins = TwinSet.Compile(where, templates, request.FoldCase); }
                catch (ArgumentException exception) when (exception is not QueryRefusalException) { return Invalid(exception.Message); }
            }
            var twinColumns = QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Where(TwinSet.IsColumn).ToList();
            if (twinColumns.Count > 0 && twins is null) return Invalid($"{twinColumns[0]} is a column of --twin; give a template, such as --twin '$1ில்'.");
            if (twins is not null && twinColumns.FirstOrDefault(column => TwinSet.Template(column) > twins.Count) is { } beyond)
                return Invalid($"{beyond} names template {TwinSet.Template(beyond)}, and --twin was given {twins.Count}.");
            if (twinColumns.FirstOrDefault(TwinSet.NeedsParse) is { } needsParse && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar(needsParse).Refusal);
            if (request.Dispositions is null && QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Contains("disposition"))
                return Invalid("disposition joins the project's standing word type dispositions, which only the words subject reads: motif query words --project <fwdata> --where 'disposition exists'.");
            if (QueryExprTools.Leaves(where).Select(leaf => leaf.Field).FirstOrDefault(RemovedChange) is { } removed) return RenamedChange(removed);
            if (WhereColumnRefusal(where, request.BaselineGrammarPath is not null) is { } badWhere) return CommandOutcome<CorpusFormsResponse>.Refused(badWhere);
            var baselineColumns = QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Where(BaselineSet.IsColumn).ToList();
            if (request.BaselineGrammarPath is { } baselinePath)
            {
                if (string.IsNullOrWhiteSpace(baselinePath)) return Invalid("--vs names a grammar.");
                if (string.IsNullOrWhiteSpace(request.GrammarPath)) return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar("--vs").Refusal);
                if (SameFile(baselinePath, request.GrammarPath))
                    return CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryBaselineSameGrammar, FailureReason.InvalidArgument,
                        $"--vs and --at are the same file ('{request.GrammarPath}'), so every word would be unchanged. Compare two different grammars, such as the original and a copy you changed."));
            }
            else if (baselineColumns.Count > 0)
                return Invalid($"{baselineColumns[0]} is a column of --vs; give the grammar to compare with, such as --vs file:before.fwdata.");
            if (groupsColumns?.Contains(ReadingColumns.Realizes) == true && !RealizesLowering.Has(where))
                return CommandOutcome<CorpusFormsResponse>.Refused(SubjectEngine.RefusalFor(ReadSubjects.Words,
                    "--group realizes groups the rows of a realizes(...) query; the --where has none.", "group", [ReadingColumns.Realizes],
                    "motif query words --in corpus:words.tsv --at baseline --project <fwdata> --where 'realizes(<morpheme>, attested)' --group realizes"));
            if (request.ByMorph && !RealizesLowering.Has(where)) return Invalid("by-morph groups the rows of a realizes(...) query; the query has none.");
            if (QueryExprTools.HasPatterns(where) && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(QueryRefusalException.PhonNeedsGrammar().Refusal);
            if (RealizesLowering.Has(where) && string.IsNullOrWhiteSpace(request.GrammarPath) && string.IsNullOrWhiteSpace(request.ProjectPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(RealizesRefusals.NeedsProject().Refusal);
            if (groupsColumns?.Contains("readings") == true && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar("--group-by readings").Refusal);
            if (NamedReadingColumns(where, groupsColumns, request) is { Count: > 0 } named && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar(named[0]).Refusal);
            if ((readingsOnly || OnlyViaLowering.UsesReadings(where) || MorphSeqLowering.Has(where)) && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar(
                    wantsCauses ? "--group-by cause" : wantsMorphSeqs ? "--count-by morph-seq" : wantsDraft ? "--at draft:" : readingsOnly ? "--at retire:" : MorphSeqLowering.Has(where) ? "morph and seq" : "readings and only-via").Refusal);
        }
        catch (QueryRefusalException refused)
        {
            return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal);
        }
        // A validate-only pass stops here: nothing below is read or built.
        if (validateOnly)
        {
            try
            {
                if (where is not null && !RealizesLowering.Has(where) && !MorphSeqLowering.Has(where) && OnlyViaLowering.Find(where).Count == 0)
                    CorpusFormsQuery.CheckExpression(where);
            }
            catch (QueryRefusalException refused) { return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal); }
            catch (ArgumentException exception) { return Invalid(exception.Message); }
            return CommandOutcome<CorpusFormsResponse>.Success(null!);
        }
        if (wantsDraft && draftSteps is null)
        {
            var stepsRead = DraftSteps.Read(request.ProjectPath!, request.WhatIfDraft!);
            if (!stepsRead.Succeeded) return CommandOutcome<CorpusFormsResponse>.Refused(stepsRead.Refusal!);
            draftSteps = stepsRead.Value!;
        }
        var resolved = ProjectSources.Resolve(request.CorpusPath, request.ProjectPath);
        if (!resolved.Succeeded) return CommandOutcome<CorpusFormsResponse>.Refused(resolved.Refusal!);
        var corpusPath = resolved.Value!.Path;
        CorpusWordList corpus;
        IReadOnlyList<CorpusSourceInfo> sources;
        var loadStart = clock.Elapsed.TotalMilliseconds;
        try
        {
            var segments = request.SegmentsPath is { Length: > 0 } path ? CorpusSegments.Load(path) : CorpusSegments.None;
            corpus = CorpusWordList.LoadMany(CorpusWordList.SplitSources(corpusPath), new CorpusOptions(request.FoldCase, segments, request.SplitHyphens), out sources);
            if (request.Dispositions is not null) corpus = corpus.WithDispositions(request.Dispositions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
        {
            return CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryCorpusUnreadable, FailureReason.InvalidArgument,
                exception.Message));
        }
        Phase("corpus", loadStart);
        RealizesRun? realizes = null;
        if (RealizesLowering.Has(where))
        {
            // The project is streamed at most once however many ids ask, and only when one no parse carries does.
            var allomorphCatalog = new Lazy<MorphCatalog?>(() => catalog ?? (read ?? new CatalogRead()).Load(request.ProjectPath, request.GrammarPath, out _, false));
            var context = new RealizesContext(corpus, string.IsNullOrWhiteSpace(request.GrammarPath) ? null : request.GrammarPath,
                string.IsNullOrWhiteSpace(request.ProjectPath) ? null : request.ProjectPath, request.FoldCase,
                () => indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, readLimits.Value), cacheRoot ?? RealizesParseIndexCache.DefaultRoot,
                notice ?? (_ => { }),
                string.IsNullOrWhiteSpace(request.GrammarPath) && realizesGrammar is null ? null
                    : () => realizesGrammar ?? new ResidentRealizesGrammar(request.GrammarPath!, parserPath), request.Thorough, catalog is null ? null : catalog.MsasOf, request.NoWait,
                IsAllomorph: id => allomorphCatalog.Value?.HasAllomorph(id) == true);
            try { realizes = RealizesQuery.Prepare(where!, context, cancellationToken, listed); }
            catch (QueryRefusalException refused) { return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal); }
        }
        ParsedReadings? readings = null;
        var unparsedRetire = new List<string>();
        ReadingsReport? readingsReport = null;
        ReadingsReport? baselineReport = null;
        BaselineCells? baseline = null;
        CorpusPairing? pairingInfo = null;
        var liveState = !string.IsNullOrWhiteSpace(request.GrammarPath) && QueryExprTools.Leaves(where).Any(leaf => leaf.Field == CorpusFormsQuery.ParseStateColumn);
        var groupsRead = !string.IsNullOrWhiteSpace(request.GrammarPath) && groupsColumns?.Any(column => column is "readings" or CorpusFormsQuery.ParseStateColumn) == true;
        var seqItems = MorphSeqSupport.ItemsOf(where);
        var twinParse = twins is not null && !string.IsNullOrWhiteSpace(request.GrammarPath);
        var comparing = request.BaselineGrammarPath is not null;
        var readingColumns = NamedReadingColumns(where, groupsColumns, request);
        var usesReadings = comparing || readingColumns.Count > 0 || request.ReadParse && !string.IsNullOrWhiteSpace(request.GrammarPath) || approvedWords is not null || readingsOnly || OnlyViaLowering.UsesReadings(where) || liveState || groupsRead || seqItems.Count > 0 || twinParse;
        MorphSeqPlan? seqPlan = null;
        StructureMap? draftStructure = null;
        MorphCatalog? draftCatalog = null;
        IReadingIdentity? targetIdentity = null;
        SignatureForms.TryParse(request.Signature, out var signatureForm);
        if (usesReadings)
        {
            try
            {
                var needsEntries = OnlyViaLowering.Find(where).Select(via => new ReadingTarget(via.Kind, via.Id)).Concat(retire).Where(target => target.Kind == "entry").ToList();
                var needsClasses = wantsCauses || readingColumns.Any(column => column is ReadingColumns.Cause or ReadingColumns.CauseDetail) || wantsDraft || approvedWords is not null || retire.Count > 0 || OnlyViaLowering.Find(where).Count > 0 || seqItems.Any(item => item.NeedsProject);
                string? catalogFailure = null;
                var loaded = catalog;
                var formEntries = new Dictionary<string, string?>(StringComparer.Ordinal);
                var projectStart = clock.Elapsed.TotalMilliseconds;
                if (needsClasses && loaded is null)
                {
                    var withForms = seqItems.Any(item => item.NeedsLexiconForm);
                    loaded = read is null ? MorphCatalog.Load(request.ProjectPath, request.GrammarPath, out catalogFailure, withForms)
                        : read.Load(request.ProjectPath, request.GrammarPath, out catalogFailure, withForms);
                }
                if (loaded?.Forms is { } lexicon)
                    foreach (var item in seqItems.Where(item => item.NeedsLexiconForm))
                        formEntries[item.Kind + ":" + item.Value] = lexicon.EntryOf(item.Value, item.Kind == "root");
                Phase("project", projectStart);
                if (loaded is null && seqItems.FirstOrDefault(item => item.NeedsProject) is { } needy) throw MorphSeqRefusals.NeedsProject(needy, catalogFailure);
                if (loaded is not null && seqItems.FirstOrDefault(item => item.Kind == MorphItem.RootClassKind && !loaded.HasCategory(item.Value)) is { } noCategory)
                    throw RootClassRefusals.Unknown(noCategory, loaded);
                if (loaded is not null)
                    foreach (var item in seqItems.Where(item => item.Kind == MorphItem.RootClassKind))
                        if (loaded.AmbiguousCategories(item.Value) is { Count: > 0 } both) throw RootClassAmbiguity.Of(item, both);
                if ((wantsCauses || readingColumns.Any(column => column is ReadingColumns.Cause or ReadingColumns.CauseDetail)) && loaded is null) throw ReadingsIdRefusals.CausesNeedProject(catalogFailure);
                if (needsEntries.Count > 0 && loaded is null) throw ReadingsRefusals.NeedsProject(needsEntries[0], catalogFailure);
                var catalogUsed = loaded;
                draftCatalog = loaded;
                if (wantsDraft && catalogUsed is null) throw new QueryRefusalException(new Refusal(RefusalCodes.QueryReadingsNeedsProject, FailureReason.InvalidArgument,
                    "--at draft: follows the Draft's objects through the project's lexicon, which could not be read. Pass --project <fwdata>." + (catalogFailure is null ? "" : " " + catalogFailure)));
                if (wantsDraft)
                {
                    string? structureFailure = null;
                    draftStructure = structural?.Structure ?? (string.IsNullOrWhiteSpace(request.ProjectPath) ? null : StructureMap.Load(request.ProjectPath, out structureFailure));
                    if (draftStructure is null && structureFailure is not null)
                        throw new QueryRefusalException(new Refusal(RefusalCodes.QueryDraftUnreadable, FailureReason.InvalidArgument, structureFailure));
                }
                // A bare id is an entry when the project says so, else an analysis or a form id: both are exact.
                for (var at = 0; at < retire.Count; at++)
                    if (retire[at].Kind == "id" && catalogUsed is not null && catalogUsed.HasEntry(retire[at].Id)) retire[at] = retire[at] with { Kind = "entry" };
                var words = corpus.Words.Select(word => word.Form).ToList();
                WordformPairing? pairing = null;
                if (comparing) (pairing, pairingInfo) = PairWords(request.GrammarPath!, request.BaselineGrammarPath!, corpus, wordforms ?? WordformInventory.Read);
                var atWords = pairing is null ? words : [.. words.Select(pairing.AtForm).Distinct(StringComparer.Ordinal)];
                ParseIndexAt built;
                var indexStart = clock.Elapsed.TotalMilliseconds;
                try
                {
                    built = RealizesParseIndexCache.GetOrBuild(cacheRoot ?? RealizesParseIndexCache.DefaultRoot, request.GrammarPath!, atWords,
                        indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, readLimits.Value), notice ?? (_ => { }), cancellationToken, request.ProjectPath,
                        waiting: Waiting(request));
                }
                catch (RealizesIndexException failed) { throw RealizesRefusals.IndexFailed(failed.Message); }
                Phase(built.Built ? "index-build" : "index-load", indexStart);
                targetIdentity = comparing ? ReadingIdentities.OpenOrRefuse(request.GrammarPath!) : null;
                readings = new ParsedReadings(built.Index, catalogUsed, targetIdentity, signatureForm) { IndexKey = pairing is null ? null : pairing.AtForm };
                var reported = words;
                if (twins is not null)
                    reported = [.. words, .. BindTwins(twins, corpus, readings, catalogUsed, request.GrammarPath!, cacheRoot, indexBuilder, parserPath, readLimits.Value, notice, cancellationToken, request.NoWait)];
                readingsReport = readings.Report(reported, needsClasses);
                targetIdentity?.Dispose();
                targetIdentity = null;
                if (comparing)
                {
                    ParseIndexAt before;
                    try
                    {
                        before = RealizesParseIndexCache.GetOrBuild(cacheRoot ?? RealizesParseIndexCache.DefaultRoot, request.BaselineGrammarPath!,
                            pairing is null ? words : [.. words.Select(pairing.VsForm).Distinct(StringComparer.Ordinal)],
                            indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, readLimits.Value), notice ?? (_ => { }), cancellationToken, request.ProjectPath,
                            waiting: Waiting(request));
                    }
                    catch (RealizesIndexException failed) { throw RealizesRefusals.IndexFailed("The baseline grammar: " + failed.Message); }
                    using var baselineIdentity = ReadingIdentities.OpenOrRefuse(request.BaselineGrammarPath!);
                    var beforeReadings = new ParsedReadings(before.Index, null, baselineIdentity, signatureForm) { IndexKey = pairing is null ? null : pairing.VsForm };
                    baselineReport = beforeReadings.Report(words, false);
                    baseline = pairing is null ? BaselineCells.Bind(words, beforeReadings, readings)
                        : BaselineCells.Bind(words, beforeReadings, readings, word => (pairing.IsPaired(word), pairing.AtForm(word), pairing.VsForm(word)));
                    readingsReport = WithBaseline(readingsReport, baselineReport, words.Count(word => baseline.Cell(word)?.ChangeKind == BaselineSet.Unknown));
                }
                if (seqItems.Count > 0)
                {
                    seqPlan = MorphSeqSupport.Compile(realizes is null ? where! : realizes.Lowered!, request.Adjacent, item =>
                        formEntries.TryGetValue(item.Kind + ":" + item.Value, out var resolved) ? resolved : entryOfForm?.Invoke(item));
                    if (seqItems.FirstOrDefault(item => item.NeedsLexiconForm && !formEntries.ContainsKey(item.Kind + ":" + item.Value) && entryOfForm?.Invoke(item) is null) is { } unresolved)
                        throw MorphSeqRefusals.NeedsProject(unresolved, catalogFailure);
                    if (MorphSeqLowering.Find(where).Any(found => found.Negated) && !readingsReport.Complete) throw MorphSeqRefusals.NegationIncomplete(readingsReport);
                    if (MorphSeqSupport.FirstUnmatched(seqPlan, readings, words) is { } unmatched) throw MorphSeqRefusals.ItemUnknown(unmatched, catalogUsed is not null);
                }
                var asked = OnlyViaLowering.Find(where).Select(via => new ReadingTarget(via.Kind, via.Id)).Concat(retire);
                foreach (var target in asked)
                {
                    var known = target.Kind switch
                    {
                        "entry" => catalogUsed!.HasEntry(target.Id),
                        "msa" => readings.Mentions(target.Id) || catalogUsed?.Of(target.Id) is not null,
                        "form" => readings.Mentions(target.Id) || catalogUsed?.HasAllomorph(target.Id) == true,
                        _ => readings.Mentions(target.Id) || catalogUsed?.HasAllomorph(target.Id) == true || catalogUsed?.Of(target.Id) is not null,
                    };
                    if (!known) throw ReadingsIdRefusals.Unknown(target, catalogUsed is not null);
                }
                foreach (var target in retire)
                {
                    var carried = target.Kind == "entry"
                        ? (catalogUsed!.MsasOf(target.Id) ?? []).Any(readings.Mentions)
                        : readings.Mentions(target.Id);
                    if (!carried) unparsedRetire.Add(target.ToString());
                }
            }
            catch (QueryRefusalException refused) { return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal); }
            finally { targetIdentity?.Dispose(); }
        }
        if (twins is not null && !twinParse) twins.Bind(corpus, null);
        PhonSession? phon = null;
        if (QueryExprTools.HasPatterns(realizes is null ? where : realizes.Lowered))
        {
            var matcher = PhonMatchers.ForGrammar(request.GrammarPath!, parserPath);
            if (!matcher.Succeeded) return CommandOutcome<CorpusFormsResponse>.Refused(matcher.Refusal!);
            phon = new PhonSession(matcher.Value!, segmentTest: segmentTest);
        }
        var queryStart = clock.Elapsed.TotalMilliseconds;
        try
        {
            var lowered = OnlyViaLowering.Lower(realizes is null ? where : realizes.Lowered);
            if (seqPlan is not null) lowered = OnlyViaLowering.Lower(seqPlan.Lowered);
            var rows = CorpusFormsQuery.Run(corpus, lowered, phon, readings, seqPlan?.Tests, twins, baseline, request.WithParses, request.WithCause, request.WithMorphSeq);
            if (realizes is not null) rows = [.. rows.Select(row => row with { Realizes = realizes.HitsFor(row.Form) })];
            var summary = new CorpusSummary(sources.Count > 1 ? string.Join(",", sources.Select(source => source.Path)) : corpusPath, corpus.TypeCount, corpus.TokenCount,
                phon is { Ran: true } ? "grammar" : corpus.SegmentationLabel, request.FoldCase, sources.Count > 1 ? sources : null, resolved.Value.Origin);
            var matched = rows.Count;
            var matchedRows = rows;
            ValueGroups? groups = groupsColumns is null ? null : CorpusFormsQuery.Group(corpus, rows, groupsColumns, readings, twins, baseline);
            if (groups is not null && realizes is not null && groupsColumns is [ReadingColumns.Realizes])
                groups = groups with { Groups = [.. groups.Groups, .. realizes.Sets.Select(set => set.Morpheme).Distinct(StringComparer.Ordinal)
                    .Where(morpheme => groups.Groups.All(group => group.Key != morpheme)).Order(StringComparer.Ordinal).Select(morpheme => new ValueGroup(morpheme, [morpheme], 0, 0, null))] };
            TypesTokens? totals = groups is not null || request.Sum is not null ? new TypesTokens(rows.Count, rows.Sum(row => row.Tokens)) : null;
            SampleInfo? sample = null;
            if (request.Sample is { } sampleSize)
            {
                var seed = request.Seed ?? 0;
                rows = CorpusFormsQuery.Sample(rows, sampleSize, seed);
                sample = new SampleInfo(rows.Count, seed, matched);
                if (request.Limit is null) limit = Math.Max(limit, sampleSize);
            }
            // A grouping is a summary: it lists no rows unless --limit asks for some.
            if ((groups is not null || wantsMorphSeqs || approvedWords is not null) && request.Sample is null && request.Limit is null && request.QueryJson is null) limit = 0;
            WordsWritten? written = null;
            if (request.WriteWords is { } writePath)
            {
                if (File.Exists(writePath) && !request.Force) return WriteWordsExists(writePath);
                try { WriteWords(writePath, rows, request.WithCounts); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                { return Invalid($"write-words: '{writePath}' cannot be written: {exception.Message}"); }
                written = new WordsWritten(writePath, rows.Count, request.WithCounts, request.Where is null && request.QueryJson is null && request.Sample is null);
            }
            WordsWritten? rowsWritten = null;
            if (request.Out is { } rowsPath && !wantsDraft)
            {
                // A limit or cursor cuts the file as it cuts the page; with neither, the file holds every match.
                var fileRows = request.Limit is null && offset == 0 ? matchedRows : [.. rows.Skip(offset).Take(request.Limit ?? int.MaxValue)];
                try { if (!WriteRows(rowsPath, fileRows, request.Force, request.Format == "tsv")) return OutExists(rowsPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                { return Invalid($"out: '{rowsPath}' cannot be written: {exception.Message}"); }
                rowsWritten = new WordsWritten(rowsPath, fileRows.Count, true, request.Where is null && request.QueryJson is null);
            }
            CauseReport? causes = null;
            WhatIfReport? whatIf = null;
            if (readings is not null && wantsCauses)
            {
                var builder = new CauseGroupBuilder();
                var tokens = 0L;
                var count = 0;
                foreach (var row in matchedRows)
                    if (readings.Get(row.Form) is { Readings.Count: > 1 } word) { builder.Add(row.Form, row.Tokens, word); count++; tokens += row.Tokens; }
                causes = new CauseReport(readingsReport!.Complete, count, tokens, builder.Build());
            }
            MorphSeqReport? morphSeqs = null;
            if (readings is not null && wantsMorphSeqs)
            {
                var keep = seqPlan is null ? (_ => true) : seqPlan.Tests.ReadingFilter(seqPlan.Lowered);
                morphSeqs = MorphSeqSupport.Count(matchedRows, readings, keep, readingsReport!.Complete, request.Limit ?? DefaultLimit);
            }
            IReadOnlyList<MorphemeGroup>? byMorph = null;
            if (request.ByMorph && realizes is not null) byMorph = ByMorphemes(realizes, matchedRows);
            if (readings is not null && retire.Count > 0)
            {
                whatIf = Retirement.Estimate(readings, [.. matchedRows.Select(row => (row.Form, row.Tokens))], retire, readingsReport!.Complete, limit);
                if (unparsedRetire.Count > 0) whatIf = whatIf with { Note = whatIf.Note + "; " + ReadingSetRetire.UnparsedNote(unparsedRetire) };
            }
            StructuralWhatIfReport? draftReport = null;
            if (readings is not null && wantsDraft && draftCatalog is not null)
            {
                IReadOnlyList<StructuralWord> all = [];
                draftReport = StructuralWhatIf.Run(request.WhatIfDraft!, draftSteps!, draftStructure, readings, [.. matchedRows.Select(row => (row.Form, row.Tokens))],
                    readingsReport!.Complete, limit, sink: found => all = found);
                if (request.Out is { } outPath)
                {
                    try { if (!StructuralWhatIf.Write(outPath, all, request.Force)) return OutExists(outPath); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    { return Invalid($"out: '{outPath}' cannot be written: {exception.Message}"); }
                    draftReport = draftReport with { Written = new StructuralWordsWritten(outPath, all.Count) };
                }
            }
            ApprovedReport? approvedReport = null;
            if (readings is not null && approvedWords is not null)
                approvedReport = ApprovedReadingsComparison.Compare(approvedWords, corpus, readings, readingsReport!.Complete);
            Phase("query", queryStart);
            // A limit of 0 is a summary that lists no rows on purpose; any other cut names what it left out.
            int? cutBy = limit > 0 && (long)offset + limit < rows.Count ? offset + limit : null;
            return CommandOutcome<CorpusFormsResponse>.Success(new CorpusFormsResponse(CorpusFormsResponse.SchemaName, summary,
                printed is null ? null : QueryExprText.Print(printed), matched, [.. rows.Skip(offset).Take(limit)], phon is { Ran: true } ? phon.Report : null,
                realizes?.Sets, readingsReport, causes, whatIf, groups, totals, sample, written, morphSeqs, byMorph, baselineReport, approvedReport, draftReport,
                Pairing: pairingInfo,
                Truncated: cutBy is { } cut ? new RowsTruncated(rows.Count - cut, cut - offset, rows.Count, ResultPaging.Cursor(cut)) : null,
                NextCursor: cutBy is { } next ? ResultPaging.Cursor(next) : null)
                { RowsWritten = rowsWritten, ParseLimits = readings is null ? null : readLimits.Value });
        }
        catch (QueryRefusalException refused)
        {
            return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal);
        }
        catch (ArgumentException exception)
        {
            return Invalid(exception.Message);
        }
    }

    // Pairs the sides by wordform when spellings or the default writing system changed, else by form.
    private static (WordformPairing? Pairing, CorpusPairing Info) PairWords(string atPath, string vsPath, CorpusWordList corpus, Func<string, WordformInventory> read)
    {
        var types = corpus.Words.Count;
        CorpusPairing ByForm(string reason) => new(PairingKinds.Form, reason, types, 0, 0);
        WordformInventory at, vs;
        try { (at, vs) = (read(atPath), read(vsPath)); }
        catch (NotAProjectFileException) { return (null, ByForm("a side is not a FieldWorks project file, so it has no wordforms to pair by")); }
        var pairing = WordformPairing.Decide(at, vs, corpus.Words.Select(word => word.Form));
        if (pairing is null) return (null, ByForm("wordforms are spelled alike on both sides"));
        var unpaired = corpus.Words.Where(word => !pairing.IsPaired(word.Form)).ToList();
        return (pairing, new CorpusPairing(PairingKinds.Wordform, pairing.Reason, types - unpaired.Count, unpaired.Count, unpaired.Sum(word => (long)word.Tokens), pairing.ViaTransduction));
    }

    private static bool SameFile(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // The target report, incomplete when the baseline has a word that did not finish.
    private static ReadingsReport WithBaseline(ReadingsReport target, ReadingsReport baseline, int unknownWords)
    {
        if (baseline.Complete && unknownWords == 0) return target;
        var note = $"The baseline grammar's parse: {baseline.Capped} words stopped at the work limit, {baseline.TimedOut} at the word timeout and {baseline.Failed} got no answer. " +
            $"{unknownWords} word types therefore have change.kind = unknown: they are neither gained nor lost.";
        return target with { Complete = target.Complete && baseline.Complete, Note = target.Note is null ? note : target.Note + " " + note };
    }

    /// <summary>The most word types the twins may add to the corpus parse: one batch parses the ones the corpus lacks.</summary>
    internal static int MaxAbsentTwins { get; set; } = 100_000;

    private static BuildWaiting? Waiting(CorpusFormsRequest request) => request.NoWait ? BuildWaiting.Default with { NoWait = true } : null;

    // A twin of a corpus word reads the corpus index; one the corpus lacks is parsed by a cached batch of its own.
    private static IReadOnlyList<string> BindTwins(TwinSet twins, CorpusWordList corpus, ParsedReadings readings, MorphCatalog? catalog, string grammarPath, string? cacheRoot,
        IRealizesIndexBuilder? indexBuilder, string? parserPath, ParseLimitsUsed limits, Action<string>? notice, CancellationToken cancellationToken, bool noWait = false)
    {
        var absent = twins.AbsentForms(corpus);
        if (absent.Count > MaxAbsentTwins)
            throw new QueryRefusalException(new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument,
                $"--twin makes {absent.Count} forms the corpus lacks; parsing more than {MaxAbsentTwins} of them is refused. Narrow the where."));
        ParsedReadings? extra = null;
        if (absent.Count > 0)
        {
            try
            {
                // Their own folder, so a run of twin batches never evicts the corpus index.
                var built = RealizesParseIndexCache.GetOrBuild(Path.Combine(cacheRoot ?? RealizesParseIndexCache.DefaultRoot, RealizesParseIndexCache.TwinsFolder), grammarPath, absent,
                    indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, limits), notice ?? (_ => { }), cancellationToken,
                    waiting: noWait ? BuildWaiting.Default with { NoWait = true } : null);
                extra = new ParsedReadings(built.Index, catalog);
            }
            catch (RealizesIndexException failed) { throw RealizesRefusals.IndexFailed(failed.Message); }
        }
        readings.Extra = extra;
        twins.Bind(corpus, readings.Get);
        return absent;
    }

    // The cause and morphSeq columns the expression, the groups or the rows name, each once.
    private static List<string> NamedReadingColumns(QueryExpr? where, IReadOnlyList<string>? groupColumns, CorpusFormsRequest request) =>
    [
        .. QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupColumns ?? [])
            .Concat(request.WithCause ? [ReadingColumns.Cause] : []).Concat(request.WithMorphSeq ? [ReadingColumns.MorphSeq] : [])
            .Where(ReadingColumns.IsColumn).Distinct(StringComparer.Ordinal),
    ];

    // One group per morpheme set, including the ones no word carries, so a stem list shows its zeros.
    private static IReadOnlyList<MorphemeGroup> ByMorphemes(RealizesRun run, IReadOnlyList<CorpusFormRow> rows)
    {
        var found = new Dictionary<string, List<CorpusFormRow>>(StringComparer.Ordinal);
        foreach (var set in run.Sets) found.TryAdd(set.Morpheme, []);
        foreach (var row in rows)
            foreach (var hit in row.Realizes ?? [])
                if (found.TryGetValue(hit.Morpheme, out var list) && !list.Contains(row)) list.Add(row);
        return [.. found.Select(pair => new MorphemeGroup(pair.Key, pair.Value.Count, pair.Value.Sum(row => row.Tokens),
                [.. pair.Value.OrderByDescending(row => row.Tokens).ThenBy(row => row.Form, StringComparer.Ordinal).Take(5).Select(row => row.Form)]))
            .OrderByDescending(group => group.Tokens).ThenBy(group => group.Morpheme, StringComparer.Ordinal)];
    }

    private static CommandOutcome<CorpusFormsResponse> OutExists(string path) =>
        CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryWriteWordsExists, FailureReason.InvalidArgument,
            $"out: '{path}' exists; nothing was written. Give --force to overwrite it or name another file."));

    private static CommandOutcome<CorpusFormsResponse> WriteWordsExists(string path) =>
        CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryWriteWordsExists, FailureReason.InvalidArgument,
            $"write-words: '{path}' exists; nothing was written. Give --force to overwrite it or name another file."));

    // Written beside the target and moved into place, so a failed write never leaves half a word list.
    private static readonly System.Text.Json.JsonSerializerOptions RowJson = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new SIL.Motif.Contract.Responses.NfcStringJsonConverter(), new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    /// <summary>Writes every matched row as one JSON line; false when the file exists and force is off.</summary>
    private static bool WriteRows(string path, IReadOnlyList<CorpusFormRow> rows, bool force, bool tsv = false)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(full) && !force) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using (var writer = new StreamWriter(temp, false, new System.Text.UTF8Encoding(false)) { NewLine = "\n" })
            {
                if (tsv) CorpusRowsTsv.Write(writer, rows.Select(row => (System.Text.Json.Nodes.JsonObject)System.Text.Json.JsonSerializer.SerializeToNode(row, RowJson)!));
                else foreach (var row in rows) writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(row, RowJson));
            }
            File.Move(temp, full, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return true;
    }

    private static void WriteWords(string path, IReadOnlyList<CorpusFormRow> rows, bool withCounts)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            // LF on every platform: WriteAllLines would use CRLF on Windows.
            File.WriteAllText(temp, string.Concat(rows.Select(row => (withCounts ? row.Form + "\t" + row.Tokens.ToString(System.Globalization.CultureInfo.InvariantCulture) : row.Form) + "\n")),
                new System.Text.UTF8Encoding(false));
            File.Move(temp, full, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /// <summary>The estimator behind <c>--at retire:</c>; PanGloss's exact retire pass replaces it.</summary>
    private static readonly IRetireEstimator Retirement = new ReadingSetRetire();

    // The comparison column was named change before it was change.kind; the old name is refused, never read.
    private static bool RemovedChange(string column) => BaselineSet.IsRemovedChangeColumn(column);

    // An unknown --where column or change.kind value is refused listing the valid ones, never read as no rows.
    private static Refusal? WhereColumnRefusal(QueryExpr? where, bool withVs)
    {
        var columns = new List<string> { "form", "tokens", CorpusFormsQuery.ParseStateColumn, "readings", "signature", "shape", "syllables", "fold", "initial:n", "final:n" };
        if (withVs) columns.AddRange(BaselineSet.Columns);
        const string next = "motif query --corpus words.tsv forms --at <proposal> --vs baseline --where 'change.kind not same'";
        foreach (var leaf in QueryExprTools.Leaves(where))
        {
            if (!CorpusFormsQuery.IsWhereColumn(leaf.Field))
                return SubjectEngine.RefusalFor(ReadSubjects.Words, $"'{leaf.Field}' is not a column of the words. --where reads: {string.Join(", ", columns)}.", "where", columns, next);
            if (leaf.Field != BaselineSet.ChangeKindColumn) continue;
            var values = leaf.Value switch { string one => [one], IEnumerable<string> many => many.ToArray(), _ => [] };
            if (leaf.Op is QueryOps.Eq or QueryOps.Ne or QueryOps.In or QueryOps.Nin or QueryOps.Has && values.FirstOrDefault(value => !BaselineSet.Kinds.Contains(value)) is { } unknownKind)
                return SubjectEngine.RefusalFor(ReadSubjects.Words, $"'{unknownKind}' is not a kind of change. change.kind is one of: {string.Join(", ", BaselineSet.Kinds)}.", "where", BaselineSet.Kinds, next);
        }
        return null;
    }

    private static CommandOutcome<CorpusFormsResponse> RenamedChange(string column) =>
        CommandOutcome<CorpusFormsResponse>.Refused(SubjectEngine.RefusalFor(ReadSubjects.Words,
            $"'{column}' is not a column. The kind of change from --vs to --at is change.kind.", "where",
            [BaselineSet.ChangeKindColumn],
            "motif query --corpus words.tsv forms --at <proposal> --vs baseline --group-by change.kind --sum tokens"));

    private const string SuffixNext = "motif query --corpus words.tsv forms --at baseline --project <fwdata> --group-by suffix:aan|an|in,parse.state";

    private static Refusal WithGroupNext(Refusal refusal) => new(refusal.Code, refusal.Reason, refusal.Message,
        new Dictionary<string, string>(refusal.Facts, StringComparer.Ordinal) { ["argument"] = "group-by", ["next"] = SuffixNext });

    private static CommandOutcome<CorpusFormsResponse> InvalidGroup(string message) => CommandOutcome<CorpusFormsResponse>.Refused(WithGroupNext(
        new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument, message)));

    private static CommandOutcome<CorpusFormsResponse> Invalid(string message) =>
        CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument, message));

    private static CommandOutcome<PairsQueryResponse> Refuse(string code, string message) =>
        CommandOutcome<PairsQueryResponse>.Refused(new Refusal(code, FailureReason.InvalidArgument, message));
}
