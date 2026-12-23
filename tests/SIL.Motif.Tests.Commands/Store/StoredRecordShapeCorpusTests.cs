using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Query;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// Every JSON record the store persists must still read in every shape a lane's store holds. The samples under
/// <c>Store/StoredShapes/&lt;Table&gt;.&lt;Column&gt;/</c> are real stored rows with words, glosses and identifiers replaced
/// (<c>tools/StoredShapes/stored-shapes.cs</c> makes them). Adding a required member, or removing or renaming one, fails here
/// until the old shape still reads: the store is never migrated.
/// </summary>
public sealed class StoredRecordShapeCorpusTests
{
    private static readonly JsonSerializerOptions Motif = MotifJson.CreateOptions();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Plain = new();
    private static readonly JsonSerializerOptions Phonology = PhonologyJson.CreateOptions();

    private static Func<string, object?> J<T>(JsonSerializerOptions options) =>
        json => JsonSerializer.Deserialize<T>(json, options) ?? throw new JsonException("The stored value is null.");

    private static Func<string, object?> Named(string typeName, JsonSerializerOptions options) => json =>
    {
        var type = ResolveType(typeName);
        return JsonSerializer.Deserialize(json, type, options) ?? throw new JsonException("The stored value is null.");
    };

    private static Func<string, object?> Static(string typeName, string method, params object?[] extra) => json =>
    {
        var target = ResolveType(typeName).GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{typeName}.{method} is gone.");
        try { return target.Invoke(null, [json, .. extra]); }
        catch (TargetInvocationException e) { throw e.InnerException ?? e; }
    };

    private static readonly Assembly[] ProductAssemblies =
    [
        typeof(MotifJson).Assembly, typeof(MotifSchema).Assembly, typeof(AssessmentRepository).Assembly,
        typeof(BoundDryRunAnchor).Assembly, typeof(ProposalCommands).Assembly,
    ];

    // "Outer+Inner" names a nested type, a bare name a top-level one; either may be private or internal.
    private static Type ResolveType(string name) => name.EndsWith("[]", StringComparison.Ordinal) ? ResolveType(name[..^2]).MakeArrayType() : ResolveOne(name);

    private static Type ResolveOne(string name)
    {
        var matches = ProductAssemblies.SelectMany(a => a.GetTypes())
            .Where(t => t.FullName!.EndsWith("." + name, StringComparison.Ordinal) || t.FullName == name).ToList();
        return matches.Count == 1 ? matches[0] : throw new InvalidOperationException($"{name} resolves to {matches.Count} types.");
    }

    private static JsonSerializerOptions ProductOptions(string type, string field) =>
        (JsonSerializerOptions)(ResolveType(type).GetField(field, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{type}.{field} is gone; point the corpus at the options the product reads with.")).GetValue(null)!;

    // The product's own private options, read by reflection so a change to them reaches the corpus.
    private static readonly JsonSerializerOptions Invocation = ProductOptions("AssessmentRepository", "InvocationJsonOptions");
    private static readonly JsonSerializerOptions TextWords = ProductOptions("BaselineRepository", "TextWordsJson");
    private static readonly JsonSerializerOptions MorphEntries = ProductOptions("WordLayers", "EntryJson");

    private sealed record Column(string Key, params Func<string, object?>[] AnyOf);

    // How the product reads each JSON column; a column read by several record types lists each, one must read.
    private static readonly Column[] Columns =
    [
        new("Morphs.MorphJson", Named("WordLayers+MorphEntry", MorphEntries),
            J<ParseAnalysis>(ParseMorphEvidence.StoredJsonOptions)),
        new("Judgements.JudgementJson", Named("WordLayers+Judgement", ParseMorphEvidence.JsonOptions)),
        new("WordResults.ExtraJson", Named("WordLayers+Extra", ParseMorphEvidence.StoredJsonOptions)),
        new("AssessedWords.MorphologyJson", J<ParseWordEvidence>(ParseMorphEvidence.StoredJsonOptions)),
        new("AssessedWords.CorrectnessJson", J<WordCorrectness>(ParseMorphEvidence.JsonOptions)),
        new("AssessedWords.ReadingGradesJson", J<string[]>(Plain)),
        new("AssessedWords.AnalysisComparisonJson", J<WordAnalysisComparison>(ParseMorphEvidence.JsonOptions)),
        new("AssessedWords.MissedApprovedJson", J<ParserReading[]>(ParseMorphEvidence.JsonOptions)),
        new("AssessmentInvocations.EvidenceJson", J<BatchInvocationEvidence>(Invocation)),
        new("AssessmentInvocations.InputProfileJson", J<BatchInputProfile>(Invocation)),
        new("Assessments.BaselineToken", J<BaselineToken>(Motif)),
        new("Assessments.ScopeJson", Static("ScopeCodec", "ReadTrial", "trial"),
            Static("ScopeCodec", "ReadPhonologyExamples", "phonology")),
        new("Assessments.SelectionWordsJson", J<List<string>>(Plain)),
        new("Assessments.SelectionProvenanceJson", J<CorpusProvenance>(Plain)),
        new("Assessments.SubjectJson", J<PhonologyRevisionReference>(PhonologyJson.CreateOptions())),
        new("BaselineSummaries.SummaryJson", J<ProjectSummarySnapshot>(Motif)),
        new("BaselineTextReadIndex.IndexJson", J<BaselineTextReadIndex>(TextWords)),
        new("BaselineTextWords.TextJson", J<TextWordsProjectedText>(TextWords)),
        new("BaselineTextWordforms.WordformJson", J<TextWordsProjectedWordform>(TextWords)),
        new("BeforeAssessmentBinding.SemanticIdentityJson", J<BaselineSemanticIdentity>(Plain)),
        new("GrammarChecks.BaselineToken", J<BaselineToken>(Motif)),
        new("GrammarChecks.ResponseGzip", J<GrammarCheckResponse>(Motif)),
        new("JobPayloads.DryRunJson", Named("DryRunJobHandler+PublishedDryRun", Motif)),
        new("JobPayloads.InputJson"),
        new("Jobs.ProgressJson"),
        new("Jobs.ResultJson"),
        new("BacklogItems.WordsJson", J<List<BacklogWord>>(Web)),
        new("BacklogItems.RungTriedJson", J<List<int>>(Web)),
        new("BacklogItems.CitesJson", J<List<string>>(Web)),
        new("Hypotheses.PredictionsJson", J<List<string>>(Web)),
        new("Hypotheses.QuestionsJson", J<List<HypothesisQuestion>>(Web)),
        new("HypothesisTests.ControlHitsJson", J<Dictionary<string, int>>(Web)),
        new("Corpora.ProvenanceJson", J<CorpusProvenance>(Plain)),
        new("CorpusDocuments.CapabilitiesJson", J<LicenceCapabilities>(Plain)),
        new("CorpusDocuments.AttributesJson", J<IReadOnlyDictionary<string, string>>(Plain)),
        new("CorpusScreenSummaries.SummaryJson", J<CorpusScreenResponse>(Web)),
        new("IndexedCorpusGenerations.BindingJson", Named("CorpusSourceBinding", Plain)),
        new("IndexedCorpusGenerations.InventoryJson", Named("CorpusFileVersion[]", Plain)),
        new("PendingChangeFits.FitSummaryJson", J<IReadOnlyList<ChangeFit>>(Motif)),
        new("PhonologyAssessmentBindings.HeaderJson", J<PhonologyAssessmentHeader>(Phonology)),
        new("PhonologyAssessmentRows.EvidenceJson", J<PhonologyExampleDetail>(Phonology)),
        new("PhonologyAssessmentRows.SummaryJson", J<PhonologyExampleSummary>(Phonology)),
        new("PhonologyExamples.ExpectedJson", J<string[]>(Phonology)),
        new("PhonologyExamples.ContextJson", J<PhonologyGenerationContext>(Phonology)),
        new("PhonologyExamples.CitationJson", J<CitationView>(Phonology)),
        new("ProposalDifferences.SummaryJson", J<ProposalDifferenceSummary>(Motif)),
        new("ProposalDifferenceCases.FactsJson", J<ProposalDifferenceCaseFacts>(Motif)),
        new("Proposals.DraftJson", J<DraftDocument>(Web)),
        new("Proposals.BlackJson", J<BlackRecordView>(Web)),
        new("ReadOccurrences.FingerprintJson", Named("ReadOccurrenceFingerprint", Web)),
        new("NamedSelections.TextIdsJson", J<Guid[]>(Plain)),
        new("NamedSelections.AddedWordsJson", J<string[]>(Plain)),
        new("NamedSelections.WordListJson", J<SelectionWordList>(Motif)),
        new("NamedSelections.ExcludedTextIdsJson", J<Guid[]>(Plain)),
        new("ParserRefusals.RefusalJson", J<Refusal>(Plain)),
        new("ParsedAnalyses.MorphemeGuidsJson", J<List<string>>(Plain)),
        new("ParsimonyBundles.BaselineTokenJson", J<BaselineToken>(Web)),
        new("ParsimonyFrozenViews.ResultJson", Named("FrozenParsimonyView+FrozenResult", Motif)),
        new("ProgressState.ExcludedJson", J<Dictionary<string, int>>(Motif)),
        new("ProgressState.SourceIdentityJson", Named("Baselines.ProgressSourceIdentity", Plain)),
        new("ProgressState.TotalsJson", Named("Worker.Baselines.ProgressCounts", Motif)),
        new("ProgressTexts.CountsJson", Named("Worker.Baselines.ProgressCounts", Motif)),
        new("ProgressTexts.ExcludedJson", J<Dictionary<string, int>>(Motif)),
        new("ProgressTexts.IncidenceJson", Named("Baselines.ProgressIncidence[]", Motif)),
        new("Proposals.AnchorJson", J<BoundDryRunAnchor>(Motif)),
        new("Receipts.ReceiptJson", Static("ProposalAppliedRecord", "ReadReceipt")),
        new("RetainedInvocations.BaselineToken", J<BaselineToken>(Motif)),
        new("RetainedInvocations.ExpectedKindsJson", J<string[]>(Plain)),
        new("RetainedInvocations.ScopeJson", Static("ScopeCodec", "ReadTrial", "trial")),
        new("RetainedInvocations.SelectionDescriptorJson", J<SelectionDescriptor>(Plain)),
        new("ReviewReportCases.FactsJson", Named("ReviewReportRepository+CaseIndexFacts", ReviewJson.Options)),
        new("ReviewReportMemberships.FactsJson", J<ReviewMembership>(ReviewJson.Options)),
        new("ReviewReports.InputReferencesJson", J<string[]>(Plain)),
        new("ReviewReports.ProvenanceJson", J<ReviewReportProvenance>(ReviewJson.Options)),
        new("ReviewReports.SummaryJson", J<ReportView>(ReviewJson.Options)),
        new("SourceIndexState.IdentityJson", Named("SourceIndexIdentity", Plain)),
        new("query_forms.RowJson", J<QueryForm>(Plain)),
        new("query_snapshot.GraphemesJson", J<string[]>(Plain)),
    ];

    // Each job kind's input, progress and result is read as the one type its handler reads.
    private static readonly Dictionary<string, Func<string, object?>[]> JobReaders = new()
    {
        ["JobPayloads.InputJson/trial"] = [J<TrialJobInput>(Motif)],
        ["JobPayloads.InputJson/dry-run"] = [J<DryRunJobInput>(Motif)],
        ["JobPayloads.InputJson/phonology-check"] = [J<PhonologyCheckJobInput>(Motif)],
        ["JobPayloads.InputJson/parsimony-report"] = [J<ParsimonyJobInput>(Motif)],
        ["JobPayloads.InputJson/parsimony-candidate"] = [J<ParsimonyCandidateJobInput>(Motif)],
        ["Jobs.ProgressJson/trial"] = [J<TrialWordProgress>(Motif)],
        ["Jobs.ProgressJson/parsimony-report"] = [J<JobStageProgress>(Motif)],
        ["Jobs.ProgressJson/parsimony-candidate"] = [J<JobStageProgress>(Motif)],
        ["Jobs.ResultJson/trial"] = [Named("Trials+TrialCompletion", Motif)],
    };

    // Job kinds whose input, progress or result no record type reads whole, each with why.
    private static readonly Dictionary<string, string> JobKindsNotReadWhole = new()
    {
        ["JobPayloads.InputJson/baseline-refresh"] = "The input is an empty object.",
        ["JobPayloads.InputJson/source-index"] = "The input is a retry marker the handler reads as a bare integer property.",
        ["Jobs.ResultJson/source-index"] = "The result is a refusal reason and retry marker read by property name.",
        ["Jobs.ResultJson/dry-run"] = "The result is a retry marker the handler reads by property name.",
        ["Jobs.ResultJson/parsimony-report"] = "The result is a detail message the job runner stores on failure.",
        ["Jobs.ResultJson/parsimony-candidate"] = "The result is a detail message the job runner stores on failure.",
    };

    // Columns kept as JSON that no one record type reads whole; each has a reason.
    private static readonly Dictionary<string, string> NotReadWhole = new()
    {
        ["ReviewReportEvents.FactsJson"] = "A mix of row kinds read only through json_extract.",
        ["query_objects.RowJson"] = "Read by the query snapshot's own row parser.",
        ["query_stems.RowJson"] = "Read by the query snapshot's own row parser.",
        ["query_uses.RowJson"] = "Read by the query snapshot's own row parser.",
        ["query_snapshot.CoverageJson"] = "Read by the query snapshot's own coverage parser.",
        ["Reports.ReportJson"] = "One column for every report kind, each read by its own report contract.",
        ["Reports.EvidenceJson"] = "One column for every report kind, each read by its own evidence contract.",
        ["ProposalRevisions.ProposalJson"] = "The authored Proposal document, parsed by the Proposal reader and the Runner, not one record.",
    };

    // Columns with a reader above but no stored row in any lane store copy yet; the first sample removes the entry.
    private static readonly HashSet<string> NoSampleYet =
    [
        "HypothesisTests.ControlHitsJson", "Proposals.BlackJson", "BacklogItems.WordsJson", "BacklogItems.RungTriedJson", "BacklogItems.CitesJson",
        "NamedSelections.TextIdsJson", "NamedSelections.AddedWordsJson", "NamedSelections.WordListJson",
        "NamedSelections.ExcludedTextIdsJson",
        "ParserRefusals.RefusalJson", "ParsedAnalyses.MorphemeGuidsJson",
        "Morphs.MorphJson", "Judgements.JudgementJson", "WordResults.ExtraJson",
        "Assessments.SubjectJson", "Assessments.SelectionProvenanceJson",
        "ProposalDifferences.SummaryJson", "ProposalDifferenceCases.FactsJson", "ReadOccurrences.FingerprintJson",
        "PendingChangeFits.FitSummaryJson", "PhonologyAssessmentBindings.HeaderJson", "PhonologyAssessmentRows.EvidenceJson",
        "PhonologyAssessmentRows.SummaryJson", "PhonologyExamples.ExpectedJson", "PhonologyExamples.ContextJson",
        "PhonologyExamples.CitationJson",
        "ReviewReports.ProvenanceJson",
        "Corpora.ProvenanceJson", "CorpusDocuments.CapabilitiesJson", "CorpusDocuments.AttributesJson",
        "CorpusScreenSummaries.SummaryJson", "IndexedCorpusGenerations.BindingJson", "IndexedCorpusGenerations.InventoryJson",
    ];

    private static void AssertNone(IEnumerable<string> problems)
    {
        var list = problems.ToList();
        Assert.True(list.Count == 0, string.Join(Environment.NewLine, list));
    }

    private static readonly Assembly Test = typeof(StoredRecordShapeCorpusTests).Assembly;

    private static IEnumerable<(string Key, string Name)> Samples() =>
        Test.GetManifestResourceNames().Where(n => n.StartsWith("StoredShapes/", StringComparison.Ordinal))
            .Select(n => (SampleKey(n), n));

    // A Windows build names the resource with a backslash after the folder.
    internal static string SampleKey(string resourceName) => resourceName.Split('/', '\\')[1];

    internal static string SampleFile(string resourceName) => resourceName.Split('/', '\\')[2];

    [Theory]
    [InlineData("StoredShapes/Reports.ReportJson/b38d5dc03ae6.json", "Reports.ReportJson")]
    [InlineData("StoredShapes/Reports.ReportJson\\b38d5dc03ae6.json", "Reports.ReportJson")]
    [InlineData("StoredShapes\\Jobs.ResultJson\\source-index.json", "Jobs.ResultJson")]
    public void ASampleKeyIsTheTableAndColumnWhicheverSeparatorTheBuildUsed(string resourceName, string key) =>
        Assert.Equal(key, SampleKey(resourceName));

    [Theory]
    [InlineData("StoredShapes/Jobs.ResultJson/trial.json", "trial.json")]
    [InlineData("StoredShapes/Jobs.ResultJson\\trial.json", "trial.json")]
    public void ASampleFileIsTheNameAfterTheFolderWhicheverSeparatorTheBuildUsed(string resourceName, string file) =>
        Assert.Equal(file, SampleFile(resourceName));

    public static IEnumerable<object[]> SampleCases() => Samples().OrderBy(s => s.Name, StringComparer.Ordinal)
        .Select(s => new object[] { s.Key, s.Name });

    [Theory]
    [MemberData(nameof(SampleCases))]
    public void AStoredSampleReadsWithTheCurrentType(string key, string resource)
    {
        var column = Columns.FirstOrDefault(c => c.Key == key);
        if (column is null)
        {
            Assert.True(NotReadWhole.ContainsKey(key), $"{key} has samples but no reader is registered for it.");
            return;
        }
        var readers = column.AnyOf;
        if (key.StartsWith("Jobs.", StringComparison.Ordinal) || key == "JobPayloads.InputJson")
        {
            var name = SampleFile(resource);
            var byKind = $"{key}/{name[..name.IndexOf('.')]}";
            if (JobKindsNotReadWhole.ContainsKey(byKind)) return;
            Assert.True(JobReaders.TryGetValue(byKind, out readers!), $"{byKind} has a sample but no reader; register it in JobReaders or JobKindsNotReadWhole.");
        }
        using var stream = Test.GetManifestResourceStream(resource)!;
        var json = new StreamReader(stream).ReadToEnd();
        var errors = new List<string>();
        foreach (var read in readers)
        {
            try { read(json); return; }
            catch (Exception e) when (e is JsonException or InvalidOperationException or InvalidDataException or ArgumentException
                or KeyNotFoundException or FormatException or NullReferenceException)
            {
                errors.Add(e.Message.Split('\n')[0]);
            }
        }
        Assert.Fail($"{resource} no longer reads as {key}: {string.Join(" | ", errors)}");
    }

    [Fact]
    public void TheRetainedInvocationReaderIsStrictInTheSameWayAsTheAssessmentReader()
    {
        var retained = ProductOptions("RetainedInvocationRepository", "JsonOptions");
        Assert.Equal(Invocation.UnmappedMemberHandling, retained.UnmappedMemberHandling);
        Assert.Equal(Invocation.RespectRequiredConstructorParameters, retained.RespectRequiredConstructorParameters);
    }

    [Fact]
    public void EveryRegisteredColumnHasASampleOrIsListedAsMissingOne()
    {
        var counts = Samples().GroupBy(s => s.Key).ToDictionary(g => g.Key, g => g.Count());
        var without = Columns.Where(c => !counts.ContainsKey(c.Key)).Select(c => c.Key).Order().ToList();
        AssertNone(without.Where(k => !NoSampleYet.Contains(k)).Select(k => k + " has no sample; add one with tools/StoredShapes/stored-shapes.cs or list it in NoSampleYet"));
        AssertNone(NoSampleYet.Where(k => counts.ContainsKey(k)).Select(k => k + " has a sample now; remove it from NoSampleYet"));
        AssertNone(NoSampleYet.Where(k => Columns.All(c => c.Key != k)).Select(k => k + " is listed in NoSampleYet but has no reader"));
    }

    [Fact]
    public void EveryJsonColumnOfTheCurrentSchemaIsRegisteredOrSaidNotToBeReadWhole()
    {
        var known = Columns.Select(c => c.Key).Concat(NotReadWhole.Keys).ToHashSet(StringComparer.Ordinal);
        var root = MachineScope.Scratch("motif-shape-corpus", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "motif.db");
            using (MotifDatabase.OpenOwned(path, new Contract.Projects.ProjectLocator(Path.Combine(root, "p.fwdata"), "corpus"),
                MotifSchema.CurrentSchema, new Version(1, 0))) { }
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            // The suffix names the JSON columns; the rest are JSON the schema does not name so.
            command.CommandText = """
                SELECT m.name || '.' || c.name FROM sqlite_master m, pragma_table_info(m.name) c
                WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite_%'
                  AND (c.name LIKE '%Json' OR m.name || '.' || c.name IN
                    ('GrammarChecks.ResponseGzip',
                     'GrammarChecks.BaselineToken', 'Assessments.BaselineToken', 'RetainedInvocations.BaselineToken'));
                """;
            var schemaColumns = new List<string>();
            using (var reader = command.ExecuteReader())
                while (reader.Read()) schemaColumns.Add(reader.GetString(0));
            AssertNone(schemaColumns.Where(c => !known.Contains(c)).Order()
                .Select(c => c + " holds JSON but is neither registered in Columns nor listed in NotReadWhole"));
            var live = schemaColumns.ToHashSet(StringComparer.Ordinal);
            AssertNone(known.Where(k => !live.Contains(k)).Order().Select(k => k + " is registered but the schema has no such column"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
