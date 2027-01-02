using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Platform;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Phon;
using SIL.Motif.Contract.Query.Readings;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Host.Corpus;

namespace SIL.Motif.Commands.Queries;

/// <summary>Queries a plain corpus word list. It needs no project or Trial and reads only the files named.</summary>
public static class CorpusQueryCommand
{
    /// <summary>The default number of rows a corpus forms query returns.</summary>
    public const int DefaultLimit = 100;

    /// <summary>
    /// Finds the words of the corpus that satisfy a query expression. A <c>phon</c> or <c>env</c> predicate needs
    /// <see cref="CorpusFormsRequest.GrammarPath"/>: PanGloss, loading that grammar, segments the words and names the natural classes.
    /// </summary>
    public static CommandOutcome<CorpusFormsResponse> Forms(CorpusFormsRequest request, Actor actor, string? parserPath = null,
        CancellationToken cancellationToken = default, Action<string>? notice = null) =>
        Forms(request, actor, parserPath, cancellationToken, indexBuilder: null, notice: notice);

    // A test passes the parser that replays recorded replies in place of the resident one.
    internal static CommandOutcome<CorpusFormsResponse> Forms(CorpusFormsRequest request, Actor actor, string? parserPath,
        CancellationToken cancellationToken,
        IRealizesIndexBuilder? indexBuilder = null, string? cacheRoot = null, Action<string>? notice = null, MorphCatalog? catalog = null,
        IRealizesGrammar? realizesGrammar = null, Func<MorphItem, string?>? entryOfForm = null, bool allowIndexBuild = true,
        IDictionary<string, double>? phases = null, CatalogRead? read = null, StructuralInputs? structural = null, Func<string, WordformInventory>? wordforms = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        // Every refusal that needs no grammar, project or parse comes first, so a bad flag or expression costs nothing.
        var early = CheckEarly(request, actor, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, realizesGrammar, entryOfForm, allowIndexBuild, read, structural);
        if (!early.Succeeded) return early;
        var states = CorpusStates.Resolve(request, cancellationToken);
        if (!states.Succeeded) return CommandOutcome<CorpusFormsResponse>.Refused(states.Refusal!);
        using var resolved = states.Value!;
        if (resolved.Notes.Count == 0)
            return FormsAt(request, actor, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, realizesGrammar, entryOfForm,
                allowIndexBuild, phases, read, structural, wordforms: wordforms);
        var timed = phases ?? new Dictionary<string, double>(StringComparer.Ordinal);
        var outcome = FormsAt(resolved.Request, actor, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, realizesGrammar,
            entryOfForm, allowIndexBuild, timed, read, structural, wordforms: wordforms);
        if (!outcome.Succeeded) return outcome;
        var built = timed.TryGetValue("index-build", out var buildMs);
        var indexRead = built || timed.ContainsKey("index-load");
        // A read that selects no parse column reads no index, so it says nothing about one.
        var notes = resolved.Notes.Select(note => CorpusStates.TellsCost(note)
            ? note with { Note = indexRead ? note.Note + (built ? $"; building it took {buildMs / 1000:N1} s" : "; its parse index was already cached") : null }
            : note).ToList();
        return CommandOutcome<CorpusFormsResponse>.Success(outcome.Value! with { States = notes });
    }

    /// <summary>Runs the checks that need no grammar, project or parse over the request as it will read once its states resolve; the value of a success is not meaningful.</summary>
    internal static CommandOutcome<CorpusFormsResponse> CheckEarly(CorpusFormsRequest request, Actor actor, string? parserPath = null, CancellationToken cancellationToken = default,
        IRealizesIndexBuilder? indexBuilder = null, string? cacheRoot = null, Action<string>? notice = null, MorphCatalog? catalog = null,
        IRealizesGrammar? realizesGrammar = null, Func<MorphItem, string?>? entryOfForm = null, bool allowIndexBuild = true, CatalogRead? read = null,
        StructuralInputs? structural = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var preview = CorpusStates.Preview(request);
        if (!preview.Succeeded) return CommandOutcome<CorpusFormsResponse>.Refused(preview.Refusal!);
        if (request.At is null && request.Vs is null) return CommandOutcome<CorpusFormsResponse>.Success(null!);
        return FormsAt(preview.Value!, actor, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, realizesGrammar, entryOfForm,
            allowIndexBuild, null, read, structural, validateOnly: true);
    }

    /// <summary>Picks the glossing writing systems for +parse: those named, else the first of the project.</summary>
    internal static IReadOnlyList<string> ChooseGlossWritingSystems(IReadOnlyList<string>? named, MorphCatalog loaded)
    {
        var known = loaded.AnalysisWritingSystems.Count > 0 ? loaded.AnalysisWritingSystems : loaded.GlossWritingSystem is { } only ? [only] : [];
        var example = ReadSubjects.Words.Example + " --project <fwdata> --at baseline --select form,+parse";
        if (named is { Count: > 0 } && known.Count == 0)
            throw new QueryRefusalException(SubjectEngine.RefusalFor(ReadSubjects.Words,
                $"{named[0]} cannot be used: the project names no analysis writing system. Add one in FieldWorks, or drop @<ws> from +parse to read the senses without glosses.", "select", known, example));
        IReadOnlyList<string> chosen = named is { Count: > 0 } ? named : [.. known.Take(1)];
        if (chosen.FirstOrDefault(ws => !known.Contains(ws)) is { } missing)
            throw new QueryRefusalException(SubjectEngine.RefusalFor(ReadSubjects.Words,
                $"{missing} is not an analysis writing system of the project; +parse@<ws> names one of: {string.Join(", ", known)}.", "select", known, example + "@" + known[0]));
        return chosen;
    }

    private static CommandOutcome<CorpusFormsResponse> FormsAt(CorpusFormsRequest request, Actor actor, string? parserPath,
        CancellationToken cancellationToken,
        IRealizesIndexBuilder? indexBuilder, string? cacheRoot, Action<string>? notice, MorphCatalog? catalog,
        IRealizesGrammar? realizesGrammar, Func<MorphItem, string?>? entryOfForm, bool allowIndexBuild,
        IDictionary<string, double>? phases, CatalogRead? read, StructuralInputs? structural, bool validateOnly = false,
        Func<string, WordformInventory>? wordforms = null)
    {
        var readLimits = new Lazy<ParseLimitsUsed>(() => ParseReadLimits.For(request.ProjectPath, request.At, parserPath));
        SIL.Motif.Contract.Assess.MaxWordsLimit maxWords;
        try { maxWords = ParseReadLimits.ResolveMaxWords(request.ProjectPath, request.MaxWords); }
        catch (QueryRefusalException refused) { return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal); }
        var effectiveAllowBuild = allowIndexBuild && !request.NoParse;
        if (!effectiveAllowBuild)
        {
            var inner = indexBuilder;
            indexBuilder = new NoBuildIndexBuilder(() => inner ?? RealizesQuery.BatchBuilder(parserPath, readLimits.Value, request.ProjectPath));
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Phase(string name, double since) { if (phases is not null) phases[name] = Math.Round((phases.TryGetValue(name, out var spent) ? spent : 0) + clock.Elapsed.TotalMilliseconds - since, 1); }
        QueryExpr? where;
        var limit = request.Limit ?? DefaultLimit;
        string segmentTest;
        var groupColumns = request.GroupBy is null ? null : request.GroupBy.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var retire = new List<ReadingTarget>();
        var listed = new RealizesListed();
        QueryExpr? printed = null;
        TwinSet? twins = null;
        if (request.GroupBy is not null)
        {
            if (groupColumns is not { Length: 1 or 2 } || groupColumns.Distinct(StringComparer.Ordinal).Count() != groupColumns.Length)
                return InvalidGroup("group-by is one or two different columns, such as parse.state or parse.state,shape.");
            if (groupColumns.FirstOrDefault(column => !CorpusFormsQuery.IsGroupColumn(column)) is { } unknown)
            {
                if (RemovedChange(unknown)) return RenamedChange(unknown);
                return InvalidGroup($"group-by is a column of the words ({string.Join(", ", ReadSubjects.Words.Groupable.Select(column => column.Name))}), not '{unknown}'.");
            }
        }
        if (request.Sum is not null && !string.Equals(request.Sum, "tokens", StringComparison.Ordinal)) return Invalid("sum is 'tokens'.");
        if (request.Sample is < 1) return Invalid("sample is a positive whole number.");
        if (request.Seed is not null && request.Sample is null) return Invalid("seed goes with sample.");
        if (request.WithCounts && request.WriteWords is null) return Invalid("with-counts goes with write-words.");
        if (request.WriteWords is { } target0 && string.IsNullOrWhiteSpace(target0)) return Invalid("write-words names a file.");
        var groupsColumns = groupColumns;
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
        if (request.Format is not null && (request.Out is null || wantsDraft)) return Invalid("--format goes with --out and not with --at draft: (its structural-words file is fixed). Next: motif query words ... --out rows.tsv --format tsv");
        if (request.Format is not null and not ("tsv" or "jsonl")) return Invalid($"--format is tsv or jsonl, not {request.Format}. Next: motif query words ... --out rows.tsv --format tsv");
        if (request.Out is { } existing && !request.Force)
        {
            bool taken;
            try { taken = File.Exists(MachineScope.FullPath(existing)); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            { return Invalid($"out: '{existing}' is not a usable file name: {exception.Message}"); }
            if (taken) return OutExists(existing);
        }
        if (wantsDraft && structural?.Steps is null && string.IsNullOrWhiteSpace(request.ProjectPath)) return Invalid("--at draft: reads the Draft from the project: give --project <fwdata>.");
        var readingsOnly = wantsDraft || request.WhatIfRetire is { Count: > 0 };
        if (request.WhatIfRetire is { Count: 0 }) return Invalid("--at retire: needs at least one id.");
        if (request.Where is null && !(readingsOnly || groupsColumns is not null || request.BaselineGrammarPath is not null || request.BaselineExportPath is not null || request.Approved is not null || request.ApprovedAnalyses is not null || request.Sum is not null || request.Sample is not null || request.WriteWords is not null))
            return Invalid("Give the query as --where <expression>.");
        if (limit < 1) return Invalid("limit is a positive whole number.");
        if (!ResultPaging.TryOffset(request.Cursor, out var offset)) return Invalid("cursor must be the nextCursor a previous page returned.");
        // A later page shows what the first one read, so it parses nothing.
        var laterPage = request.LaterPage || !string.IsNullOrEmpty(request.Cursor);
        var markStates = new List<string>();
        string? listKey = null, pageMark = null;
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
            segmentTest = PhonSegmentTest.Default;
            if (request.Where is null) where = null;
            else if (!QueryExprText.TryParse(request.Where, out where, out var textRefusal))
                return CommandOutcome<CorpusFormsResponse>.Refused(textRefusal);
            if (SubjectEngine.CheckValues(ReadSubjects.Words, where, request.FoldCase) is { } invalidValue)
                return CommandOutcome<CorpusFormsResponse>.Refused(invalidValue);
            printed = where;
            var vsTerms = new List<QueryVs>();
            where = VsTerms.Extract(where, vsTerms);
            if (vsTerms.Count > 0)
            {
                if (request.BaselineGrammarPath is null)
                    return Invalid(request.BaselineExportPath is not null
                        ? $"vs.{QueryExprText.Print(vsTerms[0].Item)} reads the --vs grammar, and an export holds readings, not a grammar; compare with --vs baseline instead."
                        : $"vs.{QueryExprText.Print(vsTerms[0].Item)} is a term of --vs; give the state to compare with, such as --vs baseline.");
                var sets = new List<IReadOnlyList<string>>();
                foreach (var term in vsTerms)
                {
                    var sub = request with
                    {
                        Where = QueryExprText.Print(term.Item), GrammarPath = request.BaselineGrammarPath, BaselineGrammarPath = null, At = null, Vs = null,
                        WhatIfDraft = null, WhatIfRetire = null, Limit = int.MaxValue, Cursor = null, GroupBy = null, Sample = null, Seed = null, Out = null, WriteWords = null,
                        WithCounts = false, Twin = null, Approved = null, Sum = null, ApprovedAnalyses = null, LaterPage = laterPage, PageMark = null, InnerRead = true,
                    };
                    var inner = FormsAt(sub, actor, parserPath, cancellationToken, indexBuilder, cacheRoot, notice, catalog, null, entryOfForm, allowIndexBuild, null, read, structural, validateOnly);
                    if (!inner.Succeeded) return inner;
                    if (validateOnly) { sets.Add([]); continue; }
                    sets.Add([.. inner.Value!.Rows.Select(row => row.Form)]);
                    if (inner.Value!.PageMark is { } innerMark) markStates.Add(innerMark);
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
            if (request.Guides is null && QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Contains("guide"))
                return Invalid("guide joins the project's Grammar Guide, which only the words subject reads: motif query words --project <fwdata> --where 'guide exists'.");
            var dictColumnUsed = request.WithDictionaryMeaning || QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Contains(CorpusFormsQuery.DictionaryMeaningColumn);
            if (request.DictionaryLookup is not null && (wantsDraft || request.WhatIfRetire is not null))
                return CommandOutcome<CorpusFormsResponse>.Refused(SubjectEngine.RefusalFor(ReadSubjects.Words,
                    "--dictionary does not apply with --at draft: or --at retire: (those what-if modes replace rows with whatIf/whatIfDraft).",
                    "dictionary", [], ReadSubjects.Words.Example + " --at baseline --no-parse --dictionary headwords.tsv"));
            if (dictColumnUsed && request.DictionaryLookup is null)
                return CommandOutcome<CorpusFormsResponse>.Refused(SubjectEngine.RefusalFor(ReadSubjects.Words,
                    "dictionary-meaning reads meanings from --dictionary <file>; pass --dictionary <file> to use it.",
                    "dictionary", [], ReadSubjects.Words.Example + " --dictionary headwords.tsv --select form,tokens,dictionary-meaning"));
            var wholeEntryUsed = request.WithWholeEntry || QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Contains(CorpusFormsQuery.WholeEntryColumn);
            if (wholeEntryUsed && request.WholeEntries is null && catalog is null && MorphCatalog.LexiconPath(request.ProjectPath, request.GrammarPath) is null)
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsIdRefusals.MorphsNeedProject(null).Refusal);
            if (QueryExprTools.Leaves(where).Select(leaf => leaf.Field).FirstOrDefault(RemovedChange) is { } removed) return RenamedChange(removed);
            if (WhereColumnRefusal(where, request.BaselineGrammarPath is not null || request.BaselineExportPath is not null) is { } badWhere) return CommandOutcome<CorpusFormsResponse>.Refused(badWhere);
            var baselineColumns = QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Where(BaselineSet.IsColumn).ToList();
            if (request.BaselineExportPath is not null && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar("--vs export:").Refusal);
            if (request.WithExport && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar("--format export").Refusal);
            if (request.BaselineGrammarPath is { } baselinePath)
            {
                if (string.IsNullOrWhiteSpace(baselinePath)) return Invalid("--vs names a grammar.");
                if (string.IsNullOrWhiteSpace(request.GrammarPath)) return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar("--vs").Refusal);
                if (SameFile(baselinePath, request.GrammarPath))
                    return CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryBaselineSameGrammar, FailureReason.InvalidArgument,
                        $"--vs and --at are the same file ('{request.GrammarPath}'), so every word would be unchanged. Compare two different grammars, such as the original and a copy you changed."));
            }
            else if (baselineColumns.Count > 0 && request.BaselineExportPath is null)
                return Invalid($"{baselineColumns[0]} is a column of --vs; give the grammar to compare with, such as --vs file:before.fwdata.");
            if (groupsColumns?.Contains(ReadingColumns.Realizes) == true && !RealizesLowering.Has(where))
                return CommandOutcome<CorpusFormsResponse>.Refused(SubjectEngine.RefusalFor(ReadSubjects.Words,
                    "--group realizes groups the rows of a realizes(...) query; the --where has none.", "group", [ReadingColumns.Realizes],
                    "motif query words --in corpus:words.tsv --at baseline --project <fwdata> --where 'realizes(<morpheme>, attested)' --group realizes"));
            if (QueryExprTools.HasPatterns(where) && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(QueryRefusalException.PhonNeedsGrammar().Refusal);
            if (RealizesLowering.Has(where) && string.IsNullOrWhiteSpace(request.GrammarPath) && string.IsNullOrWhiteSpace(request.ProjectPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(RealizesRefusals.NeedsProject().Refusal);
            if (groupsColumns?.Contains(CorpusFormsQuery.ReadingsColumn) == true && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar("--group-by readings").Refusal);
            if (NamedReadingColumns(where, groupsColumns, request) is { Count: > 0 } named && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar(named[0]).Refusal);
            if ((readingsOnly || OnlyViaLowering.UsesReadings(where) || MorphSeqLowering.Has(where)) && string.IsNullOrWhiteSpace(request.GrammarPath))
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsRefusals.NeedsGrammar(
                    wantsDraft ? "--at draft:" : readingsOnly ? "--at retire:" : MorphSeqLowering.Has(where) ? "morph and seq" : "readings and only-via").Refusal);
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
        // Reading the Sources loads the Baseline, which must not stay loaded through a parse.
        if (request.GrammarPath is not null) SIL.Motif.Host.Baselines.BaselineReadScope.ReleaseActiveCache();
        CorpusWordList corpus;
        IReadOnlyList<CorpusSourceInfo> sources;
        var loadStart = clock.Elapsed.TotalMilliseconds;
        try
        {
            corpus = CorpusWordList.LoadMany(CorpusWordList.SplitSources(corpusPath),
                FieldWorksWordSplitter.For(request.SplitAs ?? request.ProjectPath, new CorpusOptions(request.FoldCase)), out sources);
            if (request.Dispositions is not null) corpus = corpus.WithDispositions(request.Dispositions);
            if (request.Guides is not null) corpus = corpus.WithGuides(request.Guides);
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
                () => indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, readLimits.Value, request.ProjectPath), cacheRoot ?? RealizesParseIndexCache.DefaultRoot,
                notice ?? (_ => { }),
                request.NoParse
                    ? () => throw new QueryRefusalException(new Refusal(RefusalCodes.QueryParseIndexCold, FailureReason.Refused,
                        "no parse run (--no-parse): realizes possible/generated requires launching PanGloss.",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["side"] = "realizes",
                            ["next"] = "rerun without --no-parse",
                        }))
                    : string.IsNullOrWhiteSpace(request.GrammarPath) && realizesGrammar is null ? null
                        : () => realizesGrammar ?? new ResidentRealizesGrammar(request.GrammarPath!, parserPath),
                false, catalog is null ? null : catalog.MsasOf, request.NoWait,
                IsAllomorph: id => allomorphCatalog.Value?.HasAllomorph(id) == true, StoredOnly: laterPage, NoParse: request.NoParse);
            try { realizes = RealizesQuery.Prepare(where!, context, cancellationToken, listed); }
            catch (QueryRefusalException refused) { return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal); }
            markStates.AddRange(realizes.States);
        }
        string? readInPart = null;
        ParsedReadings? readings = null;
        var unparsedRetire = new List<string>();
        ReadingsReport? readingsReport = null;
        ReadingsReport? baselineReport = null;
        BaselineCells? baseline = null;
        CorpusPairing? pairingInfo = null;
        var liveState = !string.IsNullOrWhiteSpace(request.GrammarPath) && QueryExprTools.Leaves(where).Any(leaf => leaf.Field == CorpusFormsQuery.ParseStateColumn);
        var groupsRead = !string.IsNullOrWhiteSpace(request.GrammarPath) && groupsColumns?.Any(column => column is CorpusFormsQuery.ReadingsColumn or CorpusFormsQuery.ParseStateColumn) == true;
        var seqItems = MorphSeqSupport.ItemsOf(where);
        var twinParse = twins is not null && !string.IsNullOrWhiteSpace(request.GrammarPath);
        var comparing = request.BaselineGrammarPath is not null || request.BaselineExportPath is not null;
        var readingColumns = NamedReadingColumns(where, groupsColumns, request);
        var readsForMore = comparing || readingColumns.Count > 0 || request.ReadParse && !string.IsNullOrWhiteSpace(request.GrammarPath) || request.WithExport || readingsOnly || OnlyViaLowering.UsesReadings(where) || liveState || groupsRead || seqItems.Count > 0 || twinParse;
        // Fail fast under --no-parse when phon/env requires launching PanGloss.
        if (request.NoParse && QueryExprTools.HasPatterns(realizes is null ? where : realizes.Lowered))
            return CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryParseIndexCold, FailureReason.Refused,
                "no parse run (--no-parse): phon/env pattern matching requires launching PanGloss.",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["side"] = "phon",
                    ["next"] = "rerun without --no-parse",
                }));
        var usesReadings = readsForMore || approvedWords is not null;
        // An approved comparison reads no other word's parse, so it parses no other word unless something else does.
        var approvedOnly = approvedWords is not null && !readsForMore && !request.ParseAllWords && request.Out is null
            && !QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Contains(CorpusFormsQuery.SignatureColumn);
        MorphSeqPlan? seqPlan = null;
        StructureMap? draftStructure = null;
        MorphCatalog? draftCatalog = null;
        MorphCatalog? loadedCatalog = catalog;
        LowercasePass? lookupCasing = null;
        IReadingIdentity? targetIdentity = null;
        WordsExportBody? exportBody = null;
        ExportHeader? vsExport = null;
        ParseInfo? parseInfo = null;
        SIL.Motif.Contract.Assess.MaxWordsReport? maxWordsReport = null;
        SignatureForms.TryParse(request.Signature, out var signatureForm);
        if (usesReadings)
        {
            try
            {
                var needsEntries = OnlyViaLowering.Find(where).Select(via => new ReadingTarget(via.Kind, via.Id)).Concat(retire).Where(target => target.Kind == "entry").ToList();
                var namesMorphs = readingColumns.Count > 0 || request.WithParse;
                var needsClasses = namesMorphs || wantsDraft || approvedWords is not null || retire.Count > 0 || OnlyViaLowering.Find(where).Count > 0 || seqItems.Any(item => item.NeedsProject);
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
                if (namesMorphs && loaded is null) throw ReadingsIdRefusals.MorphsNeedProject(catalogFailure);
                if (request.WithParse && loaded is not null)
                {
                    var chosen = ChooseGlossWritingSystems(request.GlossWritingSystems, loaded);
                    // A one-line view such as morph-seq shows the first writing system asked for.
                    if (chosen.Count > 0) loaded = loaded.GlossingIn(chosen[0]);
                    parseInfo = new ParseInfo(chosen, loaded.VernacularWritingSystem, loaded.File, loaded.FromParseState);
                }
                if (needsEntries.Count > 0 && loaded is null) throw ReadingsRefusals.NeedsProject(needsEntries[0], catalogFailure);
                var catalogUsed = loaded;
                loadedCatalog = loaded;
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
                var allCorpusWords = approvedOnly
                    ? [.. approvedWords!.Words.Keys.Select(word => corpus.TryGet(word, out var held) ? held!.Form : null).OfType<string>().Distinct(StringComparer.Ordinal)]
                    : corpus.Words.Select(word => word.Form).ToList();
                var effectiveMaxWords = approvedOnly ? SIL.Motif.Contract.Assess.MaxWordsLimit.All : maxWords;
                var explicitWords = CollectExplicitWords(where, request.ExplicitWords, approvedWords?.Words.Keys, allCorpusWords);
                var budgetSeed = request.MaxWordsSeed ?? request.Seed ?? 0;
                var activeCacheRoot = cacheRoot ?? RealizesParseIndexCache.DefaultRoot;
                // A parsed first page always marks its cursor, so an unmarked one is refused before the parser is looked for.
                if (laterPage && !request.InnerRead && !string.IsNullOrWhiteSpace(request.GrammarPath) &&
                    (request.PageMark ?? ResultPaging.StampOf(request.Cursor)) is null)
                    return CommandOutcome<CorpusFormsResponse>.Refused(PageMark.Changed(null));
                var activeBuilder = indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, readLimits.Value, request.ProjectPath);
                HashSet<string>? ambiguousFromCache = null;
                HashSet<string>? parsedFromCache = null;
                if (!effectiveMaxWords.IsAll && allCorpusWords.Count > effectiveMaxWords.Count!.Value)
                {
                    // Read tier (d) and tier (b) parsed status from any cached full index.
                    var peeked = RealizesParseIndexCache.TryPeek(activeCacheRoot, request.GrammarPath!, allCorpusWords,
                        activeBuilder, cancellationToken, catalogUsed?.VernacularWritingSystem)
                        ?? (comparing && request.BaselineGrammarPath is { } vsPeekPath
                            ? RealizesParseIndexCache.TryPeek(activeCacheRoot, vsPeekPath, allCorpusWords,
                                activeBuilder, cancellationToken,
                                RealizesParseIndexCache.TryReadDefaultVernacular(vsPeekPath) ?? catalogUsed?.VernacularWritingSystem)
                            : null);
                    if (peeked is not null)
                    {
                        ambiguousFromCache = [];
                        parsedFromCache = [];
                        foreach (var w in allCorpusWords)
                        {
                            var entry = peeked.Get(w);
                            if (entry is { Analyses.Count: >= 1 }) parsedFromCache.Add(w);
                            if (entry is { Analyses.Count: >= 2 }) ambiguousFromCache.Add(w);
                        }
                    }
                }
                var changedMatch = request.ChangedMatch;
                var changeBias = request.ChangeBias switch
                {
                    "unparsed-first" => WordBudgetChangeBias.UnparsedFirst,
                    "parsed-first" => WordBudgetChangeBias.ParsedFirst,
                    _ => WordBudgetChangeBias.None,
                };
                if (!effectiveMaxWords.IsAll && allCorpusWords.Count > effectiveMaxWords.Count!.Value &&
                    changedMatch is null && !string.IsNullOrWhiteSpace(request.ProjectPath) &&
                    request.At is not null &&
                    QueryState.TryParse("at", request.At, [QueryStateKind.Proposal, QueryStateKind.Draft], "", out var atState, out _) &&
                    atState is not null)
                {
                    var hints = TryReadChangeHints(request.ProjectPath, atState.Value, allCorpusWords);
                    changedMatch = hints.ChangedMatch;
                    if (changeBias == WordBudgetChangeBias.None) changeBias = hints.Bias;
                }
                // What --vs compares, and what a vs. term reads, is chosen as if nothing were stored.
                var fresh = comparing || request.InnerRead;
                var limited = !effectiveMaxWords.IsAll && allCorpusWords.Count > effectiveMaxWords.Count!.Value;
                var lendable = !fresh && limited
                    ? RealizesParseIndexCache.StoredWords(activeCacheRoot, request.GrammarPath!, allCorpusWords, activeBuilder, cancellationToken,
                        catalogUsed?.VernacularWritingSystem, request.ProjectPath,
                        laterPage ? PageMark.ListKey(request.PageMark ?? ResultPaging.StampOf(request.Cursor)) : null)
                    : null;
                var stored = lendable is null ? null
                    : allCorpusWords.Where(word => lendable.Words.ContainsKey(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word))).ToHashSet(StringComparer.Ordinal);
                var budgetSelection = WordBudgetSelector.Select(
                    [.. allCorpusWords.Select(word => (word, corpus.TryGet(word, out var held) ? held!.Tokens : 0L))],
                    effectiveMaxWords,
                    explicitWords: explicitWords,
                    changedMatch: changedMatch,
                    changeBias: changeBias,
                    currentlyParsed: request.CurrentlyParsed ?? parsedFromCache,
                    screenDiffers: request.ScreenDiffers,
                    ambiguous: ambiguousFromCache,
                    freeWords: stored,
                    freeOnly: laterPage && !fresh && limited,
                    seed: budgetSeed);
                var words = budgetSelection.Selected;
                WordformPairing? pairing = null;
                if (request.BaselineGrammarPath is not null) (pairing, pairingInfo) = PairWords(request.GrammarPath!, request.BaselineGrammarPath, corpus, wordforms ?? WordformInventory.Read);
                else if (comparing) pairingInfo = new CorpusPairing(PairingKinds.Form, "an export holds each word under the spelling it was parsed as", allCorpusWords.Count, 0, 0);
                var atWords = pairing is null ? words : [.. words.Select(pairing.AtForm).Distinct(StringComparer.Ordinal)];
                var atCasing = CasingFor(request.GrammarPath!, catalogUsed?.VernacularWritingSystem, atWords);
                lookupCasing = atCasing;
                var atParseWords = atCasing.Expand(atWords).Words;
                var coveringWords = budgetSelection.IsLimited ? allCorpusWords : (approvedOnly ? [.. corpus.Words.Select(word => word.Form)] : null);
                var needsSpans = NeedsSpans(where, groupsColumns, request, signatureForm);
                var requirements = new ReadingRequirements(needsSpans, IncludeTransient: request.NoParse);
                ParseIndexAt built;
                var indexStart = clock.Elapsed.TotalMilliseconds;
                try
                {
                    built = WordReadingStore.Resolve(activeCacheRoot, request.GrammarPath!, atParseWords,
                        activeBuilder, requirements,
                        new ReadingBuildPolicy(
                            ProjectPath: request.ProjectPath,
                            Waiting: Waiting(request),
                            Covering: coveringWords,
                            VernacularWritingSystem: catalogUsed?.VernacularWritingSystem,
                            Known: laterPage ? null : lendable,
                            StoredOnly: laterPage,
                            ForNoParse: request.NoParse,
                            Side: "at"),
                        notice ?? (_ => { }), cancellationToken);
                }
                catch (RealizesIndexException failed) { throw RealizesRefusals.IndexFailed(failed.Message); }
                Phase(built.Built ? "index-build" : "index-load", indexStart);
                listKey = RealizesParseIndexCache.ListKey(request.GrammarPath!, atParseWords, catalogUsed?.VernacularWritingSystem, request.ProjectPath);
                markStates.AddRange(PageMark.States("at", built.GrammarDigest, atParseWords, built.Index));
                var budgetNotParsed = budgetSelection.IsLimited ? budgetSelection.NotParsed : null;
                var atNotParsed = budgetNotParsed?
                    .Where(word => built.Index.Get(pairing is null ? word : pairing.AtForm(word)) is null)
                    .ToHashSet(StringComparer.Ordinal);
                if (atNotParsed is { Count: 0 }) atNotParsed = null;
                var notParsedSet = atNotParsed;
                string? NotParsedNoteFor(HashSet<string>? set) => set is null ? null
                    : $"{set.Count} words were not parsed (max-words {effectiveMaxWords.ToArgument()}; seed {budgetSeed}).";
                var notParsedNote = NotParsedNoteFor(notParsedSet);
                targetIdentity = comparing || request.WithExport ? ReadingIdentities.OpenOrRefuse(request.GrammarPath!) : null;
                IReadingIdentity? activeIdentity = targetIdentity is null ? null
                    : ReadingIdentities.Freeze(targetIdentity, built.Index, needEntries: signatureForm == SignatureForm.Morphs || request.WithExport);
                if (activeIdentity is not null && !ReferenceEquals(activeIdentity, targetIdentity))
                {
                    targetIdentity!.Dispose();
                    targetIdentity = null;
                }
                readings = new ParsedReadings(built.Index, catalogUsed, activeIdentity, signatureForm, request.FoldCase)
                {
                    IndexKey = pairing is null ? null : pairing.AtForm,
                    LowercaseOf = atCasing.LowercaseOf,
                    NotParsedWords = notParsedSet,
                    NotParsedNote = notParsedNote,
                };
                if (request.WithExport)
                {
                    if (notParsedSet is { Count: > 0 })
                        return CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryExportGrammarPartial, FailureReason.Refused,
                            $"The words export is not written because {notParsedSet.Count} words were not parsed (max-words {effectiveMaxWords.ToArgument()}). Pass --max-words all to export every word."));
                    // An export's layout holds no note, so a comparison would trust a partial grammar's parse.
                    if (built.Note is { } partial)
                        return CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryExportGrammarPartial, FailureReason.Refused,
                            "The words export is not written. " + partial));
                    var byAllomorphs = new ParsedReadings(built.Index, null, activeIdentity, SignatureForm.Allomorphs)
                    {
                        IndexKey = readings.IndexKey,
                        LowercaseOf = readings.LowercaseOf,
                    };
                    var byMorphs = new ParsedReadings(built.Index, null, activeIdentity, SignatureForm.Morphs)
                    {
                        IndexKey = readings.IndexKey,
                        LowercaseOf = readings.LowercaseOf,
                    };
                    exportBody = new WordsExportBody(built.GrammarDigest, [.. corpus.Words.Select(word => ExportWordOf(word.Form, word.Tokens, byAllomorphs, byMorphs))]);
                }
                var reported = allCorpusWords;
                if (twins is not null)
                    reported = [.. allCorpusWords, .. BindTwins(twins, corpus, readings, catalogUsed, request.GrammarPath!, cacheRoot, indexBuilder, parserPath, readLimits.Value, notice, cancellationToken, request.NoWait, request.FoldCase, laterPage, markStates, request.ProjectPath, request.NoParse, needsSpans)];
                if (request.BaselineExportPath is { } exportPath)
                {
                    var exported = WordsExportFile.Read(exportPath, string.IsNullOrWhiteSpace(request.ProjectPath) ? null : FwDataProjectGuid.TryRead(request.ProjectPath));
                    var exportReadings = new ExportReadings(exported, signatureForm);
                    baselineReport = exportReadings.Report(allCorpusWords);
                    readingsReport = ReadInPart(readings.Report(reported, needsClasses), built.Note ?? readings.Extra?.Note);
                    baseline = BaselineCells.Bind(allCorpusWords, exportReadings, readings);
                    readingsReport = WithBaseline(readingsReport, baselineReport, allCorpusWords.Count(word => baseline.Cell(word)?.ChangeKind == BaselineSet.Unknown));
                    vsExport = exported.Header;
                }
                else if (comparing)
                {
                    // Never widen --vs beyond budgetSelection.Selected just because --at hit a cached full index.
                    var vsSelected = budgetSelection.IsLimited ? budgetSelection.Selected : allCorpusWords;
                    IReadOnlyList<string> vsWords = pairing is null ? vsSelected : [.. vsSelected.Select(pairing.VsForm).Distinct(StringComparer.Ordinal)];
                    var vsWritingSystem = RealizesParseIndexCache.TryReadDefaultVernacular(request.BaselineGrammarPath!) ?? catalogUsed?.VernacularWritingSystem;
                    var vsCasing = CasingFor(request.BaselineGrammarPath!, vsWritingSystem, vsWords);
                    var vsParseWords = vsCasing.Expand(vsWords).Words;
                    ParseIndexAt before;
                    try
                    {
                        before = WordReadingStore.Resolve(activeCacheRoot, request.BaselineGrammarPath!, vsParseWords,
                            activeBuilder, requirements,
                            new ReadingBuildPolicy(
                                ProjectPath: request.ProjectPath,
                                Waiting: Waiting(request),
                                Covering: budgetSelection.IsLimited ? allCorpusWords : null,
                                VernacularWritingSystem: vsWritingSystem,
                                StoredOnly: laterPage,
                                ForNoParse: request.NoParse,
                                Side: "vs"),
                            notice ?? (_ => { }), cancellationToken);
                    }
                    catch (RealizesIndexException failed) { throw RealizesRefusals.IndexFailed("The baseline grammar: " + failed.Message); }
                    markStates.AddRange(PageMark.States("vs", before.GrammarDigest, vsParseWords, before.Index));
                    var vsNotParsed = budgetNotParsed?
                        .Where(word => before.Index.Get(pairing is null ? word : pairing.VsForm(word)) is null)
                        .ToHashSet(StringComparer.Ordinal);
                    if (vsNotParsed is { Count: 0 }) vsNotParsed = null;
                    if (vsNotParsed is not null)
                    {
                        notParsedSet = atNotParsed is null
                            ? vsNotParsed
                            : new HashSet<string>(atNotParsed.Concat(vsNotParsed), StringComparer.Ordinal);
                        notParsedNote = NotParsedNoteFor(notParsedSet);
                        readings.NotParsedWords = notParsedSet;
                        readings.NotParsedNote = notParsedNote;
                    }
                    using var baselineIdentity = ReadingIdentities.OpenOrRefuse(request.BaselineGrammarPath!);
                    var beforeReadings = new ParsedReadings(before.Index, null, baselineIdentity, signatureForm)
                    {
                        IndexKey = pairing is null ? null : pairing.VsForm,
                        LowercaseOf = vsCasing.LowercaseOf,
                        NotParsedWords = notParsedSet,
                        NotParsedNote = notParsedNote,
                    };
                    readingsReport = ReadInPart(readings.Report(reported, needsClasses), built.Note ?? readings.Extra?.Note);
                    baselineReport = beforeReadings.Report(allCorpusWords, false);
                    baseline = pairing is null ? BaselineCells.Bind(allCorpusWords, beforeReadings, readings)
                        : BaselineCells.Bind(allCorpusWords, beforeReadings, readings, word => (pairing.IsPaired(word), pairing.AtForm(word), pairing.VsForm(word)));
                    readingsReport = WithBaseline(readingsReport, baselineReport, allCorpusWords.Count(word => baseline.Cell(word)?.ChangeKind == BaselineSet.Unknown));
                    if (before.Note is { } unread) readingsReport = ReadInPart(readingsReport, "The baseline grammar: " + unread);
                    readingsReport = Noted(readingsReport, WordReadingStore.AssessmentReuseNote(before, "The baseline grammar: "));
                }
                else
                {
                    readingsReport = ReadInPart(readings.Report(reported, needsClasses), built.Note ?? readings.Extra?.Note);
                }
                var repeatsNote = baseline is not null
                    ? ParsedReadings.UntoldRepeats(allCorpusWords.Count(word => baseline.Cell(word)?.RepeatsUnknown == true))
                    : ParsedReadings.UnrecordedRepeats(Unrecorded(readings, request.NamedList ? allCorpusWords
                        : allCorpusWords.Where(CollectExplicitWords(where, request.ExplicitWords, null, allCorpusWords).Contains)));
                readingsReport = Noted(readingsReport, repeatsNote);
                readingsReport = Noted(readingsReport, WordReadingStore.AssessmentReuseNote(built));
                if (approvedOnly)
                {
                    const string scope = "This covers only the approved words that occur in the source, and no others.";
                    readingsReport = Noted(readingsReport, scope);
                }
                maxWordsReport = new SIL.Motif.Contract.Assess.MaxWordsReport(
                    effectiveMaxWords.ToArgument(), budgetSeed,
                    allCorpusWords.Count - (notParsedSet?.Count ?? 0),
                    notParsedSet?.Count ?? 0,
                    allCorpusWords.Count,
                    budgetSelection.ExplicitCount,
                    notParsedSet is not null,
                    Saved: true) { Reused = built.Borrowed };
                if (seqItems.Count > 0)
                {
                    seqPlan = MorphSeqSupport.Compile(realizes is null ? where! : realizes.Lowered!, item =>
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
                readInPart = built.Note;
            }
            catch (QueryRefusalException refused) { return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal); }
            finally { targetIdentity?.Dispose(); }
        }
        if (markStates.Count > 0)
        {
            pageMark = PageMark.Of(listKey ?? string.Empty, markStates);
            if (laterPage && !request.InnerRead && pageMark != (request.PageMark ?? ResultPaging.StampOf(request.Cursor)))
                return CommandOutcome<CorpusFormsResponse>.Refused(PageMark.Changed(readInPart));
        }
        if (twins is not null && !twinParse) twins.Bind(corpus, null);
        PhonSession? phon = null;
        if (QueryExprTools.HasPatterns(realizes is null ? where : realizes.Lowered))
        {
            if (request.NoParse)
                return CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryParseIndexCold, FailureReason.Refused,
                    "no parse run (--no-parse): phon/env pattern matching requires launching PanGloss.",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["side"] = "phon",
                        ["next"] = "rerun without --no-parse",
                    }));
            var matcher = PhonMatchers.ForGrammar(request.GrammarPath!, parserPath);
            if (!matcher.Succeeded) return CommandOutcome<CorpusFormsResponse>.Refused(matcher.Refusal!);
            phon = new PhonSession(matcher.Value!, segmentTest: segmentTest);
        }
        var wantsWholeEntry = request.WithWholeEntry || QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupsColumns ?? []).Contains(CorpusFormsQuery.WholeEntryColumn);
        if (wantsWholeEntry && request.WholeEntries is null && loadedCatalog is null)
        {
            var projectStart = clock.Elapsed.TotalMilliseconds;
            loadedCatalog = (read ?? new CatalogRead()).Load(request.ProjectPath, request.GrammarPath, out var wholeEntryFailure, withForms: false);
            Phase("project", projectStart);
            if (loadedCatalog is null)
                return CommandOutcome<CorpusFormsResponse>.Refused(ReadingsIdRefusals.MorphsNeedProject(wholeEntryFailure).Refusal);
        }
        if ((wantsWholeEntry || request.DictionaryLookup is not null) && lookupCasing is null)
        {
            try
            {
                var lexPath = MorphCatalog.LexiconPath(request.ProjectPath, request.GrammarPath) ?? "";
                lookupCasing = CasingFor(lexPath, loadedCatalog?.VernacularWritingSystem, [.. corpus.Words.Select(word => word.Form)]);
            }
            catch (QueryRefusalException refused) { return CommandOutcome<CorpusFormsResponse>.Refused(refused.Refusal); }
        }
        Func<string, bool>? isWholeEntry = null;
        if (request.WholeEntries is { } providedWholeEntries)
            isWholeEntry = word => providedWholeEntries.Contains(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word))
                || (lookupCasing?.LowercaseOf(word) is { } lower && providedWholeEntries.Contains(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(lower)));
        else if (wantsWholeEntry && loadedCatalog is not null)
            isWholeEntry = word => loadedCatalog.HasWholeEntry(word)
                || (lookupCasing?.LowercaseOf(word) is { } lower && loadedCatalog.HasWholeEntry(lower));
        Func<string, string?>? lowercaseOf = lookupCasing is null ? null : lookupCasing.LowercaseOf;
        Func<string, string?>? dictionaryLookup = request.DictionaryLookup is { } rawDictionary
            ? word => rawDictionary(word, lowercaseOf)
            : null;
        var queryStart = clock.Elapsed.TotalMilliseconds;
        try
        {
            var lowered = OnlyViaLowering.Lower(realizes is null ? where : realizes.Lowered);
            if (seqPlan is not null) lowered = OnlyViaLowering.Lower(seqPlan.Lowered);
            // Rows of a narrowed parse would call every other word absent, so they carry no readings.
            var rowReadings = approvedOnly ? null : readings;
            var selected = CorpusFormsQuery.Run(corpus, lowered, phon, rowReadings, seqPlan?.Tests, twins, baseline, request.WithParse, request.WithCause, request.WithMorphSeq, request.WithAmbiguity,
                request.WithBuilt, request.WithPartsGloss, request.WithWholeEntry, request.WithDictionaryMeaning, isWholeEntry, dictionaryLookup, request.WithStubOnly);
            // Rows are built as they are read, so these stay lazy and no list of every row exists.
            if (realizes is not null) selected = selected.Map(row => row with { Realizes = realizes.HitsFor(row.Form) });
            if (request.PatternOf is { } patternOf && readings is not null)
                selected = selected.Map(row => readings.Get(row.Form) is { } word && patternOf(word) is { Count: > 0 } covering ? row with { Pattern = covering } : row);
            IReadOnlyList<CorpusFormRow> rows = selected;
            var summary = new CorpusSummary(sources.Count > 1 ? string.Join(",", sources.Select(source => source.Path)) : corpusPath, corpus.TypeCount, corpus.TokenCount,
                phon is { Ran: true } ? "grammar" : corpus.SegmentationLabel, request.FoldCase, sources.Count > 1 ? sources : null, resolved.Value.Origin,
                corpus.Options.Splitter is null && sources.Any(source => source.Kind == "texts") ? CorpusWordList.ApproximateSplitting
                    : corpus.Warnings.Count > 0 ? string.Join(" ", corpus.Warnings) : null, corpus.WritingSystemSource);
            var matched = rows.Count;
            var matchedRows = rows;
            ValueGroups? groups = groupsColumns is null ? null : CorpusFormsQuery.Group(corpus, rows, groupsColumns, rowReadings, twins, baseline,
                seqPlan is null ? null : seqPlan.Tests.ReadingFilter(seqPlan.Lowered), isWholeEntry, dictionaryLookup);
            if (groups is not null && realizes is not null && groupsColumns is [ReadingColumns.Realizes])
                groups = groups with { Groups = [.. groups.Groups, .. realizes.Sets.Select(set => set.Morpheme).Distinct(StringComparer.Ordinal)
                    .Where(morpheme => groups.Groups.All(group => group.Key != morpheme)).Order(StringComparer.Ordinal).Select(morpheme => new ValueGroup(morpheme, [morpheme], 0, 0, null))] };
            TypesTokens? totals = groups is not null || request.Sum is not null ? new TypesTokens(rows.Count, selected.TokenSum()) : null;
            SampleInfo? sample = null;
            if (request.Sample is { } sampleSize)
            {
                var seed = request.Seed ?? 0;
                rows = CorpusFormsQuery.Sample(rows, sampleSize, seed);
                sample = new SampleInfo(rows.Count, seed, matched);
                if (request.Limit is null) limit = Math.Max(limit, sampleSize);
            }
            // A grouping is a summary: it lists no rows unless --limit asks for some.
            if ((groups is not null || approvedWords is not null) && request.Sample is null && request.Limit is null) limit = 0;
            WordsWritten? written = null;
            if (request.WriteWords is { } writePath)
            {
                if (File.Exists(writePath) && !request.Force) return WriteWordsExists(writePath);
                try { if (WriteWords(writePath, rows, request.WithCounts, request.Force, request.ProjectPath, actor) is { } confinedWords) return CommandOutcome<CorpusFormsResponse>.Refused(confinedWords); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                { return Invalid($"write-words: '{writePath}' cannot be written: {exception.Message}"); }
                written = new WordsWritten(writePath, rows.Count, request.WithCounts, request.Where is null && request.Sample is null);
            }
            WordsWritten? rowsWritten = null;
            if (request.Out is { } rowsPath && !wantsDraft)
            {
                // A limit or cursor cuts the file as it cuts the page; with neither, the file holds every match.
                var fileTake = request.Limit ?? int.MaxValue;
                IEnumerable<CorpusFormRow> fileRows = request.Limit is null && offset == 0 ? matchedRows : PageOf(rows, offset, fileTake);
                var fileCount = request.Limit is null && offset == 0 ? matchedRows.Count : (int)Math.Clamp((long)rows.Count - offset, 0, fileTake);
                if (File.Exists(rowsPath) && !request.Force) return OutExists(rowsPath);
                try { if (WriteRows(rowsPath, fileRows, request.Force, request.ProjectPath, actor, request.Format == "tsv") is { } confinedRows) return CommandOutcome<CorpusFormsResponse>.Refused(confinedRows); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                { return Invalid($"out: '{rowsPath}' cannot be written: {exception.Message}"); }
                rowsWritten = new WordsWritten(rowsPath, fileCount, true, request.Where is null);
            }
            WhatIfReport? whatIf = null;
            if (readings is not null && retire.Count > 0)
            {
                whatIf = Retirement.Estimate(readings, selected.FormsAndTokens, retire, readingsReport!.Complete, limit);
                if (unparsedRetire.Count > 0) whatIf = whatIf with { Note = whatIf.Note + "; " + ReadingSetRetire.UnparsedNote(unparsedRetire) };
            }
            StructuralWhatIfReport? draftReport = null;
            if (readings is not null && wantsDraft && draftCatalog is not null)
            {
                IReadOnlyList<StructuralWord> all = [];
                draftReport = StructuralWhatIf.Run(request.WhatIfDraft!, draftSteps!, draftStructure, readings, selected.FormsAndTokens,
                    readingsReport!.Complete, limit, sink: found => all = found);
                if (request.Out is { } outPath)
                {
                    if (File.Exists(outPath) && !request.Force) return OutExists(outPath);
                    try { if (StructuralWhatIf.Write(outPath, all, request.Force, request.ProjectPath, actor) is { } confinedDraft) return CommandOutcome<CorpusFormsResponse>.Refused(confinedDraft); }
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
            string Cursor(int at) => pageMark is null ? ResultPaging.Cursor(at) : ResultPaging.StampedCursor(at, pageMark);
            IReadOnlyList<CorpusFormRow> responseRows = request.LazyRows && offset == 0 && limit >= rows.Count ? rows : [.. PageOf(rows, offset, limit)];
            return CommandOutcome<CorpusFormsResponse>.Success(new CorpusFormsResponse(CorpusFormsResponse.SchemaName, summary,
                printed is null ? null : QueryExprText.Print(printed), matched, responseRows, phon is { Ran: true } ? phon.Report : null,
                realizes?.Sets, readingsReport, whatIf, groups, totals, sample, written, baselineReport, approvedReport, draftReport,
                Pairing: pairingInfo,
                Truncated: cutBy is { } cut ? new RowsTruncated(rows.Count - cut, cut - offset, rows.Count, Cursor(cut)) : null,
                NextCursor: cutBy is { } next ? Cursor(next) : null)
                { PageMark = pageMark, RowsWritten = rowsWritten, ParseLimits = readings is null ? null : readLimits.Value, MaxWords = maxWordsReport, Export = exportBody, VsExport = vsExport, ParseInfo = parseInfo,
                    SplittingWarnings = corpus.Warnings.Count > 0 ? corpus.Warnings : null });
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

    // One corpus word as the export holds it, each reading under both signatures.
    private static WordsExportWord ExportWordOf(string form, long tokens, ParsedReadings byAllomorphs, ParsedReadings byMorphs)
    {
        var allomorphs = byAllomorphs.Get(form);
        var morphs = byMorphs.Get(form);
        if (allomorphs is null || morphs is null) return new WordsExportWord(form, tokens, ReadingStates.Failed, []);
        return new WordsExportWord(form, tokens, allomorphs.State, [.. allomorphs.Readings.Select((reading, index) =>
            new WordsExportReading(reading, morphs.Readings[index].Identity ?? "",
                [.. morphs.Readings[index].Morphs.Select(morph => morph.Entry)]))]);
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
        string.Equals(MachineScope.FullPath(first), MachineScope.FullPath(second), HostPaths.Comparison);

    // The target report, incomplete when the baseline has a word that did not finish.
    private static ReadingsReport WithBaseline(ReadingsReport target, ReadingsReport baseline, int unknownWords)
    {
        if (baseline.Complete && unknownWords == 0) return target;
        var parts = new List<string>();
        if (baseline.Capped + baseline.MemoryCapped + baseline.TimedOut + baseline.CappedAndTimedOut + baseline.Failed > 0 || unknownWords > 0)
            parts.Add((baseline.MemoryCapped == 0 && baseline.CappedAndTimedOut == 0
                ? $"The baseline grammar's parse: {baseline.Capped} words stopped at the work limit or compound depth, {baseline.TimedOut} at the word timeout and {baseline.Failed} got no answer. "
                : $"The baseline grammar's parse: {baseline.Capped} words stopped at the work limit or compound depth, {baseline.MemoryCapped} at the memory limit, {baseline.TimedOut} at the word timeout, {baseline.CappedAndTimedOut} at both the work limit and the word timeout and {baseline.Failed} got no answer. ") +
                $"{unknownWords} word types therefore have change.kind = unknown: they are neither gained nor lost.");
        if (baseline.NotParsed > 0)
            parts.Add($"The baseline grammar left {baseline.NotParsed} words not-parsed due to the max-words limit.");
        var note = string.Join(" ", parts);
        return target with { Complete = target.Complete && baseline.Complete, Note = target.Note is null ? note : target.Note + " " + note };
    }

    private static WordBudgetChangeHints.Hints TryReadChangeHints(string projectPath, string proposalOrDraft, IReadOnlyList<string> candidateWords)
    {
        try
        {
            var outcome = ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<WordBudgetChangeHints.Hints>.Success(WordBudgetChangeHints.Empty),
                (database, project) =>
                {
                    var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database)
                        .GetCurrent(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project));
                    if (baseline is null || !File.Exists(baseline.FwDataPath))
                        return CommandOutcome<WordBudgetChangeHints.Hints>.Success(WordBudgetChangeHints.Empty);
                    using var before = SIL.Motif.Host.Baselines.BaselineReadCache.Open(baseline.FwDataPath);
                    var ops = Affected.AffectedRunner.OperationsOf(database, proposalOrDraft, before.Cache);
                    if (!ops.Succeeded)
                        return CommandOutcome<WordBudgetChangeHints.Hints>.Success(WordBudgetChangeHints.Empty);
                    return CommandOutcome<WordBudgetChangeHints.Hints>.Success(
                        WordBudgetChangeHints.From(ops.Value!, candidateWords, before: before.Cache));
                });
            return outcome.Succeeded && outcome.Value is not null ? outcome.Value : WordBudgetChangeHints.Empty;
        }
        catch (Exception)
        {
            return WordBudgetChangeHints.Empty;
        }
    }

    private static HashSet<string> CollectExplicitWords(QueryExpr? where, IReadOnlySet<string>? callerExplicit,
        IEnumerable<string>? approvedKeys, IReadOnlyList<string> corpusWords)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (callerExplicit is not null) result.UnionWith(callerExplicit);
        if (approvedKeys is not null) result.UnionWith(approvedKeys);
        if (where is not null)
            CollectPositiveFormLeaves(where, result);
        if (result.Count == 0) return result;
        // Also match NFD-canonical keys against corpus word forms.
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in corpusWords)
            byKey.TryAdd(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word), word);
        var expanded = new HashSet<string>(result, StringComparer.Ordinal);
        foreach (var item in result)
            if (byKey.TryGetValue(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(item), out var canonical))
                expanded.Add(canonical);
        return expanded;
    }

    // Walks positive form predicates only; negated forms are never explicit.
    private static void CollectPositiveFormLeaves(QueryExpr expr, HashSet<string> result)
    {
        switch (expr)
        {
            case QueryField leaf when leaf.Field == "form":
                if (leaf.Op == QueryOps.Eq && leaf.Value is string one) result.Add(one);
                else if (leaf.Op == QueryOps.In && leaf.Value is IEnumerable<string> many) result.UnionWith(many);
                break;
            case QueryAnd and:
                foreach (var item in and.Items) CollectPositiveFormLeaves(item, result);
                break;
            case QueryOr or:
                foreach (var item in or.Items) CollectPositiveFormLeaves(item, result);
                break;
            case QueryNot:
                break;
        }
    }

    /// <summary>The most word types the twins may add to the corpus parse: one batch parses the ones the corpus lacks.</summary>
    internal static readonly TestHook<int?> MaxAbsentTwins = new();

    private static int AbsentTwinLimit => MaxAbsentTwins.Value ?? 100_000;

    private static BuildWaiting? Waiting(CorpusFormsRequest request) => request.NoWait ? BuildWaiting.Default with { NoWait = true } : null;

    // A twin of a corpus word reads the corpus index; one the corpus lacks is parsed by a cached batch of its own.
    private static IReadOnlyList<string> BindTwins(TwinSet twins, CorpusWordList corpus, ParsedReadings readings, MorphCatalog? catalog, string grammarPath, string? cacheRoot,
        IRealizesIndexBuilder? indexBuilder, string? parserPath, ParseLimitsUsed limits, Action<string>? notice, CancellationToken cancellationToken, bool noWait, bool foldCase, bool storedOnly, List<string> markStates,
        string? projectPath, bool noParse = false, bool needsSpans = false)
    {
        var absent = twins.AbsentForms(corpus);
        if (absent.Count > AbsentTwinLimit)
            throw new QueryRefusalException(new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument,
                $"--twin makes {absent.Count} forms the corpus lacks; parsing more than {AbsentTwinLimit} of them is refused. Narrow the where."));
        ParsedReadings? extra = null;
        if (absent.Count > 0)
        {
            try
            {
                // Their own folder, so a run of twin batches never evicts the corpus index.
                var twinCasing = CasingFor(grammarPath, catalog?.VernacularWritingSystem, absent);
                var absentParseWords = twinCasing.Expand(absent).Words;
                var innerTwinBuilder = indexBuilder ?? RealizesQuery.BatchBuilder(parserPath, limits, projectPath);
                var twinBuilder = noParse && innerTwinBuilder.CanBuild
                    ? new NoBuildIndexBuilder(() => innerTwinBuilder)
                    : innerTwinBuilder;
                var built = WordReadingStore.Resolve(
                    Path.Combine(cacheRoot ?? RealizesParseIndexCache.DefaultRoot, RealizesParseIndexCache.TwinsFolder),
                    grammarPath, absentParseWords, twinBuilder,
                    new ReadingRequirements(needsSpans, IncludeTransient: noParse),
                    new ReadingBuildPolicy(
                        ProjectPath: projectPath,
                        Waiting: noWait ? BuildWaiting.Default with { NoWait = true } : null,
                        VernacularWritingSystem: catalog?.VernacularWritingSystem,
                        StoredOnly: storedOnly,
                        ForNoParse: noParse,
                        Side: "twin"),
                    notice ?? (_ => { }), cancellationToken);
                markStates.AddRange(PageMark.States("twin", built.GrammarDigest, absentParseWords, built.Index));
                extra = new ParsedReadings(built.Index, catalog, foldCase: foldCase) { Note = built.Note, LowercaseOf = twinCasing.LowercaseOf };
            }
            catch (RealizesIndexException failed) { throw RealizesRefusals.IndexFailed(failed.Message); }
        }
        readings.Extra = extra;
        twins.Bind(corpus, readings.Get);
        return absent;
    }

    // Answers over a grammar read only in part are not complete, whatever the words did.
    private static ReadingsReport ReadInPart(ReadingsReport report, string? note) =>
        note is null ? report : Noted(report, note) with { Complete = false };

    private static int Unrecorded(ParsedReadings readings, IEnumerable<string> words) =>
        words.Count(word => readings.Get(word)?.Readings.Any(reading => reading.Occurrences is null) == true);

    private static ReadingsReport Noted(ReadingsReport report, string? note) => note is null || report.Note?.Contains(note, StringComparison.Ordinal) == true
        ? report
        : report with { Note = report.Note is { } told ? told + " " + note : note };

    private static bool NeedsSpans(QueryExpr? where, IReadOnlyList<string>? groupColumns, CorpusFormsRequest request, SignatureForm signatureForm) =>
        signatureForm == SignatureForm.Morphs ||
        request.WithExport ||
        (RealizesLowering.Has(where) && !request.NoParse) ||
        NamedReadingColumns(where, groupColumns, request).Any(ReadingColumns.RequiresSpans);

    // The cause and morphSeq columns the expression, the groups or the rows name, each once.
    private static List<string> NamedReadingColumns(QueryExpr? where, IReadOnlyList<string>? groupColumns, CorpusFormsRequest request) =>
    [
        .. QueryExprTools.Leaves(where).Select(leaf => leaf.Field).Concat(groupColumns ?? [])
            .Concat(request.WithCause ? [ReadingColumns.Cause] : [])
            .Concat(request.WithMorphSeq ? [ReadingColumns.MorphSeq] : [])
            .Concat(request.WithAmbiguity ? [ReadingColumns.Ambiguity] : [])
            .Concat(request.WithBuilt ? [ReadingColumns.Built] : [])
            .Concat(request.WithPartsGloss ? [ReadingColumns.PartsGloss] : [])
            .Concat(request.WithStubOnly ? [ReadingColumns.StubOnly] : [])
            .Where(ReadingColumns.IsColumn).Distinct(StringComparer.Ordinal),
    ];

    private static CommandOutcome<CorpusFormsResponse> OutExists(string path) =>
        CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryWriteWordsExists, FailureReason.InvalidArgument,
            $"out: '{path}' exists; nothing was written. Give --force to overwrite it or name another file."));

    private static CommandOutcome<CorpusFormsResponse> WriteWordsExists(string path) =>
        CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryWriteWordsExists, FailureReason.InvalidArgument,
            $"write-words: '{path}' exists; nothing was written. Give --force to overwrite it or name another file."));

    /// <summary>Writes every matched row to the file as it is read; a refusal when the guard stops it.</summary>
    private static Refusal? WriteRows(string path, IEnumerable<CorpusFormRow> rows, bool force, string? project, Actor actor, bool tsv = false) =>
        OutFileGuard.WriteWith(path, force, project, actor, temp =>
        {
            using var writer = new StreamWriter(temp, false, new System.Text.UTF8Encoding(false)) { NewLine = "\n" };
            CorpusRowsOut.Write(writer, rows, tsv);
        });

    // A page of the rows; a lazy selection builds only the rows of the page.
    private static IEnumerable<CorpusFormRow> PageOf(IReadOnlyList<CorpusFormRow> rows, int skip, int take) =>
        rows is CorpusFormSelection selection ? selection.Page(skip, take) : rows.Skip(skip).Take(take);

    // LF on every platform: WriteAllLines would use CRLF on Windows.
    private static Refusal? WriteWords(string path, IReadOnlyList<CorpusFormRow> rows, bool withCounts, bool force, string? project, Actor actor) =>
        OutFileGuard.WriteWith(path, force, project, actor, temp =>
        {
            using var writer = new StreamWriter(temp, false, new System.Text.UTF8Encoding(false)) { NewLine = "\n" };
            CorpusRowsOut.WriteWords(writer, rows, withCounts);
        });

    /// <summary>The estimator behind <c>--at retire:</c>; PanGloss's exact retire pass replaces it.</summary>
    private static readonly IRetireEstimator Retirement = new ReadingSetRetire();

    // The comparison column was named change before it was change.kind; the old name is refused, never read.
    private static bool RemovedChange(string column) => BaselineSet.IsRemovedChangeColumn(column);

    // An unknown --where column or change.kind value is refused listing the valid ones, never read as no rows.
    private static Refusal? WhereColumnRefusal(QueryExpr? where, bool withVs)
    {
        var columns = ReadSubjects.Words.Filterable
            .Where(column => withVs || !BaselineSet.IsColumn(column.Name))
            .Select(column => column.Name)
            .ToList();
        const string next = "motif query words --in corpus:words.tsv --at <proposal> --vs baseline --where 'change.kind not same'";
        foreach (var leaf in QueryExprTools.Leaves(where))
        {
            if (!CorpusFormsQuery.IsWhereColumn(leaf.Field))
                return SubjectEngine.RefusalFor(ReadSubjects.Words, $"'{leaf.Field}' is not a column of the words. --where reads: {string.Join(", ", columns)}{(withVs ? "" : $", and {BaselineSet.ChangeKindColumn} with --vs")}.", "where", columns, next);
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
            "motif query words --in corpus:words.tsv --at <proposal> --vs baseline --group change.kind"));

    private const string GroupNext = "motif query words --in corpus:words.tsv --at baseline --group parse.state,readings";

    private static CommandOutcome<CorpusFormsResponse> InvalidGroup(string message) => CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(
        RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument, message,
        new Dictionary<string, string>(StringComparer.Ordinal) { ["argument"] = "group", ["next"] = GroupNext }));

    // Uses the grammar's ICU lowercase casing when any word could change, matching check and ADR 0019 (#2619).
    private static LowercasePass CasingFor(string grammarPath, string? vernacularWritingSystem, IReadOnlyList<string> words)
    {
        if (!words.Any(word => word.Any(ch => ch >= 0x80 || char.IsAsciiLetterUpper(ch))))
            return LowercasePass.None;
        if (File.Exists(grammarPath) && grammarPath.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase))
        {
            var lookup = LowercasePass.TryForOwnCopyIfNeeded(grammarPath, words);
            if (lookup is LowercasePassLookup.Unavailable unavailable)
                throw RealizesRefusals.IndexFailed(
                    $"Could not read the project's lowercase rules from '{Path.GetFileName(grammarPath)}': {unavailable.Reason}");
            var pass = ((LowercasePassLookup.Resolved)lookup).Pass;
            if (pass.CasingLocale is not null) return pass;
        }
        return !string.IsNullOrWhiteSpace(vernacularWritingSystem)
            ? LowercasePass.ForTag(vernacularWritingSystem)
            : LowercasePass.ForTag("und");
    }

    private static CommandOutcome<CorpusFormsResponse> Invalid(string message) =>
        CommandOutcome<CorpusFormsResponse>.Refused(new Refusal(RefusalCodes.QueryCorpusInvalid, FailureReason.InvalidArgument, message));
}
