using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Worker.ParsimonyFactsSessionHarness;

namespace SIL.Motif.Tests.Worker;

/// <summary>
/// Tests P-allo-same-shape-stem-name and P-allo-lexeme-equal-stem-name over schema-v9 facts files
/// (with evidence attached) and over plain inputs covering every safety guard and edge case.
/// </summary>
[Collection(LcmCacheTestCollection.Name)]
public sealed class StemAlternatesMeasureTests(PristineProjectFixture pristine) : IDisposable
{
    private const string SameShapeMeasure = "P-allo-same-shape-stem-name";
    private const string LexemeEqualMeasure = "P-allo-lexeme-equal-stem-name";
    private static readonly string[] SameShapeSections = ["allomorphs", "environments"];
    private static readonly string[] LexemeEqualSections = [.. ParsimonyQuerySession.StatementReferenceSections, "features"];
    private readonly ParsimonyFactsSessionHarness _harness = new(pristine);

    public void Dispose() => _harness.Dispose();

    private static string Id(int number) => $"b0000000-0000-0000-0000-{number:D12}";

    private static void StemAllomorphRow(SqliteConnection connection, string guid, string entry, int ordinal,
        string form, string? stemName = null, string morphType = "stem", bool isAbstract = false,
        string[]? environments = null, string[]? inflectionClasses = null, string? secondWsForm = null)
    {
        Insert(connection,
            "INSERT INTO allomorph(guid, entry_guid, ordinal, morph_type, form_class, is_abstract, stem_name_guid) " +
            "VALUES ($p0, $p1, $p2, $p3, 'stem', $p4, $p5);",
            guid, entry, ordinal, morphType, isAbstract ? 1 : 0, (object?)stemName ?? DBNull.Value);
        Insert(connection,
            "INSERT INTO allomorph_form(allomorph_guid, ordinal, writing_system, form) VALUES ($p0, 0, 'qaa', $p1);",
            guid, form);
        if (secondWsForm is not null)
        {
            WritingSystem(connection, "qab");
            Insert(connection,
                "INSERT INTO allomorph_form(allomorph_guid, ordinal, writing_system, form) VALUES ($p0, 1, 'qab', $p1);",
                guid, secondWsForm);
        }
        if (environments is not null)
            for (var index = 0; index < environments.Length; index++)
                Insert(connection,
                    "INSERT INTO allomorph_environment(allomorph_guid, role, ordinal, environment_guid) " +
                    "VALUES ($p0, 'phone', $p1, $p2);",
                    guid, index, environments[index]);
        if (inflectionClasses is not null)
            for (var index = 0; index < inflectionClasses.Length; index++)
                Insert(connection,
                    "INSERT INTO allomorph_gate(allomorph_guid, gate_kind, ordinal, target_guid, fs_id, parser_effect) " +
                    "VALUES ($p0, 'inflection_class', $p1, $p2, NULL, 'applied');",
                    guid, index, inflectionClasses[index]);
    }

    private static void StemNameWithClosedRegion(SqliteConnection connection, string stemNameGuid, string name,
        int fsId, params (string FeatureGuid, string ValueGuid)[] assignments)
    {
        Insert(connection,
            "INSERT INTO stem_name(guid, category_guid, name, abbreviation, nonempty_region_count) " +
            "VALUES ($p0, $p1, $p2, $p2, 1);",
            stemNameGuid, Id(900), name);
        Insert(connection,
            "INSERT INTO feature_structure(fs_id, system, owner_kind, owner_guid, role, path) " +
            "VALUES ($p0, 'morphosyntactic', 'stemName', $p1, 'region', '0');",
            fsId, stemNameGuid);
        Insert(connection,
            "INSERT INTO stem_name_region(stem_name_guid, ordinal, fs_id) VALUES ($p0, 0, $p1);",
            stemNameGuid, fsId);
        for (var index = 0; index < assignments.Length; index++)
            Insert(connection,
                "INSERT INTO feature_assignment(fs_id, ordinal, feature_guid, value_kind, value_guid, child_fs_id) " +
                "VALUES ($p0, $p1, $p2, 'closed', $p3, NULL);",
                fsId, index, assignments[index].FeatureGuid, assignments[index].ValueGuid);
    }

    private Task<ParsimonyMeasureResult> RunMeasure(string measureId, string[] sections,
        Action<SqliteConnection> seed) =>
        _harness.RunAsync(path => EditFacts(path, sections, seed),
            (session, bundle) => MeasureRunner.Execute(measureId, session, bundle));

    [Fact]
    public async Task SameShapeStemNameAlternatesAreFlaggedOverRealFacts()
    {
        var result = await RunMeasure(SameShapeMeasure, SameShapeSections, connection =>
        {
            WritingSystem(connection);
            Environment(connection, Id(801), "/ _ [V]");
            Environment(connection, Id(802), "/ [C] _");
            StemNameWithClosedRegion(connection, Id(701), "sg-nom", 10, (Id(601), Id(501)));
            StemNameWithClosedRegion(connection, Id(702), "pl-nom", 11, (Id(601), Id(502)));

            // Entry 1: two matching alternates differing only in stem name (merge candidate).
            Entry(connection, Id(1), 1, "stem");
            StemAllomorphRow(connection, Id(11), Id(1), 0, "kala", stemName: Id(701),
                environments: [Id(801), Id(802)], inflectionClasses: [Id(401)], secondWsForm: "kala-b");
            StemAllomorphRow(connection, Id(12), Id(1), 1, "kala", stemName: Id(702),
                environments: [Id(801), Id(802)], inflectionClasses: [Id(401)], secondWsForm: "kala-b");
            StemAllomorphRow(connection, Id(13), Id(1), 2, "kalo", stemName: null);

            // Entry 2: different environment order (not a match).
            Entry(connection, Id(2), 2, "stem");
            StemAllomorphRow(connection, Id(21), Id(2), 0, "pata", stemName: Id(701),
                environments: [Id(801), Id(802)]);
            StemAllomorphRow(connection, Id(22), Id(2), 1, "pata", stemName: Id(702),
                environments: [Id(802), Id(801)]);
            StemAllomorphRow(connection, Id(23), Id(2), 2, "pato", stemName: null);

            // Entry 3: different inflection classes (not a match).
            Entry(connection, Id(3), 3, "stem");
            StemAllomorphRow(connection, Id(31), Id(3), 0, "tama", stemName: Id(701), inflectionClasses: [Id(401)]);
            StemAllomorphRow(connection, Id(32), Id(3), 1, "tama", stemName: Id(702), inflectionClasses: [Id(402)]);
            StemAllomorphRow(connection, Id(33), Id(3), 2, "tamo", stemName: null);
        });

        Assert.Equal(ParsimonyMeasureStatus.Computed, result.Run.Status);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(ParsimonyGroupKind.StemNameSameShape, finding.AttachesTo.GroupKind);
        Assert.True(ParsimonyFindingIdentity.GroupIdentityIsConsistent(finding));
        Assert.Equal(ParsimonyFindingIdentity.EntryGroupKey(Id(1)), finding.GroupKey);
        Assert.Equal(new ParsimonyMeasureNumber(1, 2, "allomorphs"), finding.Number);
        Assert.Equal(2, finding.EvidenceObjects.Count);
        Assert.Contains(finding.Limitations, line => line.Contains("sg-nom") && line.Contains("pl-nom"));
        Assert.Contains(finding.Limitations, line => line.Contains("§3.7.1") && line.Contains("compose-batch"));
    }

    [Fact]
    public async Task LexemeEqualStemNameAlternateFlagsSafeDropAndHonorsFactsReferrersOverRealFacts()
    {
        var result = await RunMeasure(LexemeEqualMeasure, LexemeEqualSections, connection =>
        {
            WritingSystem(connection);
            Environment(connection, Id(801), "/ _ [V]");
            // Disjoint stem names on feature Id(601): val Id(501) vs val Id(502).
            StemNameWithClosedRegion(connection, Id(701), "sg", 20, (Id(601), Id(501)));
            StemNameWithClosedRegion(connection, Id(702), "pl", 21, (Id(601), Id(502)));
            // Overlapping stem name on orthogonal feature Id(602).
            StemNameWithClosedRegion(connection, Id(703), "acc", 22, (Id(602), Id(503)));

            // Entry 1: safe to drop (all 4 guards pass).
            Entry(connection, Id(1), 1, "stem");
            StemAllomorphRow(connection, Id(11), Id(1), 0, "mina", stemName: Id(701),
                environments: [Id(801)], inflectionClasses: [Id(401)]);
            StemAllomorphRow(connection, Id(12), Id(1), 1, "mino", stemName: Id(702));
            StemAllomorphRow(connection, Id(13), Id(1), 2, "mina", stemName: null,
                environments: [Id(801)], inflectionClasses: [Id(401)]);

            // Entry 2: blocked by Guard (c) (sibling stem name overlaps orthogonally).
            Entry(connection, Id(2), 2, "stem");
            StemAllomorphRow(connection, Id(21), Id(2), 0, "suna", stemName: Id(701));
            StemAllomorphRow(connection, Id(22), Id(2), 1, "suno", stemName: Id(703));
            StemAllomorphRow(connection, Id(23), Id(2), 2, "suna", stemName: null);

            // Entry 3: blocked by Guard (d) (adhoc prohibition references the alternate).
            Entry(connection, Id(3), 3, "stem");
            StemAllomorphRow(connection, Id(31), Id(3), 0, "tala", stemName: Id(701));
            StemAllomorphRow(connection, Id(32), Id(3), 1, "tala", stemName: null);
            Insert(connection,
                "INSERT INTO adhoc_prohibition(prohibition_guid, kind, disabled, adjacency, primary_guid, target_kind) " +
                "VALUES ($p0, 'allomorph', 1, 'anywhere', $p1, 'allomorph');",
                Id(999), Id(31));

            // Entry 4: blocked by Guard (d) (statement_reference references the alternate).
            Entry(connection, Id(4), 4, "stem");
            StemAllomorphRow(connection, Id(41), Id(4), 0, "nora", stemName: Id(701));
            StemAllomorphRow(connection, Id(42), Id(4), 1, "nora", stemName: null);
            Insert(connection,
                "INSERT INTO statement_reference(target_kind, target_guid, referrer_kind, referrer_guid, role, ordinal, parser_effect) " +
                "VALUES ('allomorph', $p0, 'adhocProhibition', $p1, 'other', 0, 'applied');",
                Id(41), Id(998));

            // Entry 5: blocked by Guard (b) (lexeme form carries a stem name).
            Entry(connection, Id(5), 5, "stem");
            StemAllomorphRow(connection, Id(51), Id(5), 0, "vera", stemName: Id(701));
            StemAllomorphRow(connection, Id(52), Id(5), 1, "vera", stemName: Id(702));

            // Entry 6: blocked by Guard (d) (adhoc_other references the alternate).
            Entry(connection, Id(6), 6, "stem");
            StemAllomorphRow(connection, Id(61), Id(6), 0, "pila", stemName: Id(701));
            StemAllomorphRow(connection, Id(62), Id(6), 1, "pila", stemName: null);
            Insert(connection,
                "INSERT INTO adhoc_prohibition(prohibition_guid, kind, disabled, adjacency, primary_guid, target_kind) " +
                "VALUES ($p0, 'allomorph', 0, 'anywhere', $p1, 'allomorph');",
                Id(997), Id(996));
            Insert(connection,
                "INSERT INTO adhoc_other(prohibition_guid, ordinal, target_guid, target_kind) " +
                "VALUES ($p0, 0, $p1, 'allomorph');",
                Id(997), Id(61));

            // Entry 7: blocked by Guard (d) (derivational affix requires the alternate's stem name).
            StemNameWithClosedRegion(connection, Id(704), "deriv-sn", 23, (Id(601), Id(504)));
            Entry(connection, Id(7), 7, "stem");
            StemAllomorphRow(connection, Id(71), Id(7), 0, "kora", stemName: Id(704));
            StemAllomorphRow(connection, Id(72), Id(7), 1, "kora", stemName: null);
            Entry(connection, Id(8), 8, "suffix");
            Msa(connection, Id(80), Id(8), "derivational");
            Insert(connection,
                "INSERT INTO msa_stem_name(msa_guid, role, stem_name_guid) VALUES ($p0, 'from_stem_name', $p1);",
                Id(80), Id(704));
        });

        Assert.Equal(ParsimonyMeasureStatus.Computed, result.Run.Status);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(ParsimonyGroupKind.StemNameLexemeEqual, finding.AttachesTo.GroupKind);
        Assert.True(ParsimonyFindingIdentity.GroupIdentityIsConsistent(finding));
        Assert.Equal(ParsimonyFindingIdentity.EntryGroupKey(Id(1)), finding.GroupKey);
        Assert.Equal(ParsimonyFindingIdentity.LexemeEqualStemNameIdentity(Id(1), Id(11)), finding.AttachesTo.Identity);
        Assert.Contains(finding.Limitations, line => line.Contains(Id(11)) && line.Contains(Id(13)));
        Assert.Contains(finding.Limitations, line => line.Contains("All four safety guards hold"));
    }

    [Fact]
    public async Task LexemeEqualStemNameAlternateBlockedByAnalysisMorphsOverRealEvidence()
    {
        var result = await _harness.RunAsync(
            path => EditFacts(path, LexemeEqualSections, connection =>
            {
                WritingSystem(connection);
                StemNameWithClosedRegion(connection, Id(701), "sg", 30, (Id(601), Id(501)));
                Entry(connection, Id(1), 1, "stem");
                StemAllomorphRow(connection, Id(11), Id(1), 0, "loma", stemName: Id(701));
                StemAllomorphRow(connection, Id(12), Id(1), 1, "loma", stemName: null);
            }),
            (session, bundle) => MeasureRunner.Execute(LexemeEqualMeasure, session, bundle),
            evidencePath =>
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.GetFullPath(evidencePath),
                    Pooling = false,
                    ForeignKeys = true,
                }.ToString());
                connection.Open();
                using var transaction = connection.BeginTransaction();
                Insert(connection, "INSERT INTO wordforms(wordform_guid, spelling_status) VALUES ($p0, 0);", Id(950));
                Insert(connection,
                    "INSERT INTO analyses(analysis_guid, wordform_guid, opinion, source_kind, content_sha256) " +
                    "VALUES ($p0, $p1, 'approved', 'human', $p2);",
                    Id(951), Id(950), new string('a', 64));
                Insert(connection,
                    "INSERT INTO analysis_morphs(analysis_guid, ordinal, morph_guid, msa_guid, infl_type_guid, entry_guid, sense_guid) " +
                    "VALUES ($p0, 0, $p1, NULL, NULL, $p2, NULL);",
                    Id(951), Id(11), Id(1));
                Insert(connection,
                    "UPDATE artifact_metadata SET wordform_count = wordform_count + 1, analysis_count = analysis_count + 1;");
                transaction.Commit();
            });

        Assert.Equal(ParsimonyMeasureStatus.Computed, result.Run.Status);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task LexemeEqualStemNameNestedComplexRegionsOverRealFacts()
    {
        var result = await RunMeasure(LexemeEqualMeasure, LexemeEqualSections, connection =>
        {
            WritingSystem(connection);
            // Helper for a stem name with one nested complex feature structure: agr -> {num, per/gen}.
            void ComplexStemName(string guid, string name, int rootFs, int childFs,
                params (string Feature, string Value)[] childPairs)
            {
                Insert(connection,
                    "INSERT INTO stem_name(guid, category_guid, name, abbreviation, nonempty_region_count) " +
                    "VALUES ($p0, $p1, $p2, $p2, 1);",
                    guid, Id(900), name);
                Insert(connection,
                    "INSERT INTO feature_structure(fs_id, system, owner_kind, owner_guid, role, path) " +
                    "VALUES ($p0, 'morphosyntactic', 'stemName', $p1, 'region', '0');",
                    rootFs, guid);
                Insert(connection,
                    "INSERT INTO feature_structure(fs_id, system, owner_kind, owner_guid, role, path) " +
                    "VALUES ($p0, 'morphosyntactic', 'stemName', $p1, 'region', '0/agr');",
                    childFs, guid);
                Insert(connection,
                    "INSERT INTO stem_name_region(stem_name_guid, ordinal, fs_id) VALUES ($p0, 0, $p1);",
                    guid, rootFs);
                Insert(connection,
                    "INSERT INTO feature_assignment(fs_id, ordinal, feature_guid, value_kind, value_guid, child_fs_id) " +
                    "VALUES ($p0, 0, $p1, 'complex', NULL, $p2);",
                    rootFs, Id(610), childFs);
                for (var i = 0; i < childPairs.Length; i++)
                    Insert(connection,
                        "INSERT INTO feature_assignment(fs_id, ordinal, feature_guid, value_kind, value_guid, child_fs_id) " +
                        "VALUES ($p0, $p1, $p2, 'closed', $p3, NULL);",
                        childFs, i, childPairs[i].Feature, childPairs[i].Value);
            }

            ComplexStemName(Id(711), "c-alt", 100, 101, (Id(611), Id(511)), (Id(612), Id(512)));
            ComplexStemName(Id(712), "c-disjoint", 102, 103, (Id(611), Id(511)), (Id(612), Id(513)));
            ComplexStemName(Id(713), "c-overlap", 104, 105, (Id(613), Id(514)));

            // Entry 1: disjoint nested complex sibling -> safe to drop.
            Entry(connection, Id(1), 1, "stem");
            StemAllomorphRow(connection, Id(11), Id(1), 0, "bano", stemName: Id(711));
            StemAllomorphRow(connection, Id(12), Id(1), 1, "banu", stemName: Id(712));
            StemAllomorphRow(connection, Id(13), Id(1), 2, "bano", stemName: null);

            // Entry 2: overlapping nested complex sibling -> NOT safe to drop.
            Entry(connection, Id(2), 2, "stem");
            StemAllomorphRow(connection, Id(21), Id(2), 0, "dano", stemName: Id(711));
            StemAllomorphRow(connection, Id(22), Id(2), 1, "danu", stemName: Id(713));
            StemAllomorphRow(connection, Id(23), Id(2), 2, "dano", stemName: null);
        });

        Assert.Equal(ParsimonyMeasureStatus.Computed, result.Run.Status);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(ParsimonyFindingIdentity.EntryGroupKey(Id(1)), finding.GroupKey);
    }

    // ---- Pure decision unit tests covering every guard and edge case ----

    private static MeasureContext Context() => MeasureContext.For("bundle",
        new MeasureDigestContext(1, 1, ParsimonyEvidenceScopeKind.ProjectApproved, null, null));

    private static StemAllomorphFact Stem(string guid, int ordinal, string form = "kato", string? stemName = null,
        string morphType = "stem", bool isAbstract = false, string formClass = "stem",
        string[]? phoneEnvs = null, string[]? inflClasses = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? forms = null) =>
        new(guid, "entry-1", ordinal, formClass, morphType, isAbstract, stemName,
            forms ?? new Dictionary<string, IReadOnlyList<string>> { ["qaa"] = [form] },
            phoneEnvs ?? [],
            inflClasses ?? []);

    private static StemNameFact ClosedStemName(string guid, string name, params (string Feature, string Value)[] pairs) =>
        new(guid, name, 1, [new StemFeatureNodeFact(pairs.Select(pair =>
            new StemFeatureAssignmentFact(pair.Feature, "closed", pair.Value, null)).ToArray())]);

    private static ParsimonyMeasureResult RunSameShape(IReadOnlyList<StemAllomorphFact> allomorphs,
        IReadOnlyDictionary<string, StemNameFact>? stemNames = null) =>
        MeasureRunner.DecideSameShapeStemNameAlternates(
            MeasureCatalog.Find(SameShapeMeasure)!,
            new StemAlternatesInput([new StemAlternateEntryFact("entry-1", allomorphs)],
                stemNames ?? new Dictionary<string, StemNameFact>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                false, false, false, false),
            Context());

    private static ParsimonyMeasureResult RunLexemeEqual(IReadOnlyList<StemAllomorphFact> allomorphs,
        IReadOnlyDictionary<string, StemNameFact> stemNames,
        IReadOnlySet<string>? referrers = null,
        IReadOnlySet<string>? affixStemNames = null,
        bool hasAnalysisEvidence = true,
        bool hasStatementReferenceTable = true,
        bool hasMsaStemNameTable = true,
        bool hasCompleteRegionTables = true) =>
        MeasureRunner.DecideLexemeEqualStemNameAlternates(
            MeasureCatalog.Find(LexemeEqualMeasure)!,
            new StemAlternatesInput([new StemAlternateEntryFact("entry-1", allomorphs)],
                stemNames,
                referrers ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                affixStemNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                hasAnalysisEvidence,
                hasStatementReferenceTable,
                hasMsaStemNameTable,
                hasCompleteRegionTables),
            Context());

    [Fact]
    public void SameShapeDetectsThreeAlternatesAcrossTwoDistinctStemNames()
    {
        var result = RunSameShape(
        [
            Stem("alt-1", 0, "kato", "sn-a"),
            Stem("alt-2", 1, "kato", "sn-a"),
            Stem("alt-3", 2, "kato", "sn-b"),
            Stem("lex", 3, "katu", null),
        ]);

        var finding = Assert.Single(result.Findings);
        Assert.Equal(new ParsimonyMeasureNumber(1, 3, "allomorphs"), finding.Number);
        Assert.Equal(3, finding.EvidenceObjects.Count);
    }

    [Theory]
    [InlineData("different-form")]
    [InlineData("different-second-ws")]
    [InlineData("different-env-set")]
    [InlineData("different-env-order")]
    [InlineData("different-abstract")]
    [InlineData("different-morph-type")]
    [InlineData("different-infl-class")]
    [InlineData("same-stem-name")]
    [InlineData("affix-class")]
    [InlineData("lexeme-not-alternate")]
    public void SameShapeRejectsEveryMismatch(string variant)
    {
        StemAllomorphFact[] allomorphs = variant switch
        {
            "different-form" => [Stem("a", 0, "kato", "sn-1"), Stem("b", 1, "katu", "sn-2"), Stem("lex", 2, "x")],
            "different-second-ws" =>
            [
                Stem("a", 0, stemName: "sn-1", forms: new Dictionary<string, IReadOnlyList<string>> { ["qaa"] = ["k"], ["qab"] = ["1"] }),
                Stem("b", 1, stemName: "sn-2", forms: new Dictionary<string, IReadOnlyList<string>> { ["qaa"] = ["k"], ["qab"] = ["2"] }),
                Stem("lex", 2, "x"),
            ],
            "different-env-set" => [Stem("a", 0, stemName: "sn-1", phoneEnvs: ["e1"]), Stem("b", 1, stemName: "sn-2", phoneEnvs: ["e2"]), Stem("lex", 2, "x")],
            "different-env-order" => [Stem("a", 0, stemName: "sn-1", phoneEnvs: ["e1", "e2"]), Stem("b", 1, stemName: "sn-2", phoneEnvs: ["e2", "e1"]), Stem("lex", 2, "x")],
            "different-abstract" => [Stem("a", 0, stemName: "sn-1", isAbstract: true), Stem("b", 1, stemName: "sn-2", isAbstract: false), Stem("lex", 2, "x")],
            "different-morph-type" => [Stem("a", 0, stemName: "sn-1", morphType: "stem"), Stem("b", 1, stemName: "sn-2", morphType: "boundStem"), Stem("lex", 2, "x")],
            "different-infl-class" => [Stem("a", 0, stemName: "sn-1", inflClasses: ["c1"]), Stem("b", 1, stemName: "sn-2", inflClasses: ["c2"]), Stem("lex", 2, "x")],
            "same-stem-name" => [Stem("a", 0, stemName: "sn-1"), Stem("b", 1, stemName: "sn-1"), Stem("lex", 2, "x")],
            "affix-class" => [Stem("a", 0, stemName: "sn-1", formClass: "affix"), Stem("b", 1, stemName: "sn-2", formClass: "affix"), Stem("lex", 2, "x")],
            _ => [Stem("a", 0, stemName: "sn-1"), Stem("lex", 1, stemName: "sn-2")],
        };

        Assert.Empty(RunSameShape(allomorphs).Findings);
    }

    [Theory]
    [InlineData("phone-env")]
    [InlineData("is-abstract")]
    [InlineData("morph-type")]
    [InlineData("infl-class")]
    public void LexemeEqualGuardA_RejectsEveryShapeMismatch(string mismatch)
    {
        var stemNames = new Dictionary<string, StemNameFact>
        {
            ["sn-1"] = ClosedStemName("sn-1", "sg", ("f-num", "v-sg")),
        };
        var alt = mismatch switch
        {
            "phone-env" => Stem("alt", 0, "kato", "sn-1", phoneEnvs: ["e1"]),
            "is-abstract" => Stem("alt", 0, "kato", "sn-1", isAbstract: true),
            "morph-type" => Stem("alt", 0, "kato", "sn-1", morphType: "boundStem"),
            _ => Stem("alt", 0, "kato", "sn-1", inflClasses: ["c1"]),
        };
        var lex = Stem("lex", 1, "kato", null);

        Assert.Empty(RunLexemeEqual([alt, lex], stemNames).Findings);
    }

    [Fact]
    public void LexemeEqualGuardB_RejectsTaggedLexemeForm()
    {
        var stemNames = new Dictionary<string, StemNameFact>
        {
            ["sn-1"] = ClosedStemName("sn-1", "sg", ("f-num", "v-sg")),
            ["sn-2"] = ClosedStemName("sn-2", "pl", ("f-num", "v-pl")),
        };

        Assert.Empty(RunLexemeEqual([Stem("alt", 0, "kato", "sn-1"), Stem("lex", 1, "kato", "sn-2")], stemNames).Findings);
    }

    [Fact]
    public void LexemeEqualGuardC_HandlesClosedMultiRegionAndNestedComplexOverlap()
    {
        var stemNames = new Dictionary<string, StemNameFact>
        {
            ["sn-sg-nom"] = ClosedStemName("sn-sg-nom", "sg-nom", ("num", "sg"), ("case", "nom")),
            ["sn-sg-acc"] = ClosedStemName("sn-sg-acc", "sg-acc", ("num", "sg"), ("case", "acc")),
            ["sn-case-nom"] = ClosedStemName("sn-case-nom", "nom", ("case", "nom")),
            ["sn-multi-overlap"] = new("sn-multi-overlap", "multi", 2,
            [
                new StemFeatureNodeFact([new StemFeatureAssignmentFact("num", "closed", "pl", null)]),
                new StemFeatureNodeFact([new StemFeatureAssignmentFact("case", "closed", "nom", null)]),
            ]),
            ["sn-empty-region"] = new("sn-empty-region", "empty-reg", 1, [new StemFeatureNodeFact([])]),
            ["sn-no-regions"] = new("sn-no-regions", "no-reg", 0, []),
            ["sn-incomplete"] = new("sn-incomplete", "inc", 2,
                [new StemFeatureNodeFact([new StemFeatureAssignmentFact("num", "closed", "pl", null)])]),
            ["sn-complex-1"] = new("sn-complex-1", "c1", 1,
            [
                new StemFeatureNodeFact([new StemFeatureAssignmentFact("agr", "complex", null,
                    new StemFeatureNodeFact([new StemFeatureAssignmentFact("num", "closed", "sg", null),
                                         new StemFeatureAssignmentFact("per", "closed", "3", null)]))]),
            ]),
            ["sn-complex-disjoint"] = new("sn-complex-disjoint", "c2", 1,
            [
                new StemFeatureNodeFact([new StemFeatureAssignmentFact("agr", "complex", null,
                    new StemFeatureNodeFact([new StemFeatureAssignmentFact("num", "closed", "sg", null),
                                         new StemFeatureAssignmentFact("per", "closed", "2", null)]))]),
            ]),
            ["sn-complex-overlap"] = new("sn-complex-overlap", "c3", 1,
            [
                new StemFeatureNodeFact([new StemFeatureAssignmentFact("agr", "complex", null,
                    new StemFeatureNodeFact([new StemFeatureAssignmentFact("gen", "closed", "f", null)]))]),
            ]),
        };

        // Positive: disjoint closed sibling.
        Assert.Single(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-sg-nom"), Stem("sib", 1, "katu", "sn-sg-acc"), Stem("lex", 2, "kato")],
            stemNames).Findings);

        // Positive: disjoint nested complex sibling.
        Assert.Single(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-complex-1"), Stem("sib", 1, "katu", "sn-complex-disjoint"), Stem("lex", 2, "kato")],
            stemNames).Findings);

        // Negative: orthogonal closed overlap.
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-sg-nom"), Stem("sib", 1, "katu", "sn-case-nom"), Stem("lex", 2, "kato")],
            stemNames).Findings);

        // Negative: multi-region sibling where second region overlaps.
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-sg-nom"), Stem("sib", 1, "katu", "sn-multi-overlap"), Stem("lex", 2, "kato")],
            stemNames).Findings);

        // Negative: nested complex sibling overlaps on unconstrained nested feature.
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-complex-1"), Stem("sib", 1, "katu", "sn-complex-overlap"), Stem("lex", 2, "kato")],
            stemNames).Findings);

        // Negative: sibling shares the same stem name GUID.
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-sg-nom"), Stem("sib", 1, "katu", "sn-sg-nom"), Stem("lex", 2, "kato")],
            stemNames).Findings);

        // Negative: sibling has empty region (unifies with everything).
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-sg-nom"), Stem("sib", 1, "katu", "sn-empty-region"), Stem("lex", 2, "kato")],
            stemNames).Findings);

        // Negative: sibling stem name metadata missing or incomplete.
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-sg-nom"), Stem("sib", 1, "katu", "sn-missing"), Stem("lex", 2, "kato")],
            stemNames).Findings);
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-sg-nom"), Stem("sib", 1, "katu", "sn-incomplete"), Stem("lex", 2, "kato")],
            stemNames).Findings);

        // Negative: alternate's own stem name has no regions.
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-no-regions"), Stem("lex", 1, "kato")],
            stemNames).Findings);

        // Negative: empty region does not satisfy NonEmptyRegionCount = 1.
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-empty-region"), Stem("lex", 1, "kato")],
            stemNames).Findings);

        // Negative: nested incomplete child blocks safe drop even beside a conflicting closed feature.
        var nestedIncomplete = new Dictionary<string, StemNameFact>(stemNames)
        {
            ["sn-nested-incomplete"] = new("sn-nested-incomplete", "nested-inc", 1,
            [
                new StemFeatureNodeFact(
                [
                    new StemFeatureAssignmentFact("num", "closed", "sg", null),
                    new StemFeatureAssignmentFact("agr", "complex", null,
                        new StemFeatureNodeFact([], IsComplete: false)),
                ]),
            ]),
        };
        Assert.Empty(RunLexemeEqual(
            [Stem("alt", 0, "kato", "sn-nested-incomplete"), Stem("sib", 1, "katu", "sn-sg-acc"), Stem("lex", 2, "kato")],
            nestedIncomplete).Findings);
    }

    [Fact]
    public void LexemeEqualGuardD_RejectsAnyExternalReferrerOrMissingEvidence()
    {
        var stemNames = new Dictionary<string, StemNameFact>
        {
            ["sn-1"] = ClosedStemName("sn-1", "sg", ("num", "sg")),
        };
        var allomorphs = new[] { Stem("alt", 0, "kato", "sn-1"), Stem("lex", 1, "kato") };

        Assert.Empty(RunLexemeEqual(allomorphs, stemNames,
            referrers: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ALT" }).Findings);

        Assert.Empty(RunLexemeEqual(allomorphs, stemNames,
            affixStemNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SN-1" }).Findings);

        var noEvidence = RunLexemeEqual(allomorphs, stemNames, hasAnalysisEvidence: false);
        Assert.Equal(ParsimonyMeasureStatus.Inconclusive, noEvidence.Run.Status);
        Assert.Empty(noEvidence.Findings);
        Assert.DoesNotContain("_", noEvidence.NoteReason ?? string.Empty, StringComparison.Ordinal);

        var noStmtRef = RunLexemeEqual(allomorphs, stemNames, hasStatementReferenceTable: false);
        Assert.Equal(ParsimonyMeasureStatus.Inconclusive, noStmtRef.Run.Status);
        Assert.Empty(noStmtRef.Findings);
        Assert.DoesNotContain("_", noStmtRef.NoteReason ?? string.Empty, StringComparison.Ordinal);

        var noMsaStemName = RunLexemeEqual(allomorphs, stemNames, hasMsaStemNameTable: false);
        Assert.Equal(ParsimonyMeasureStatus.Inconclusive, noMsaStemName.Run.Status);
        Assert.Empty(noMsaStemName.Findings);
        Assert.DoesNotContain("_", noMsaStemName.NoteReason ?? string.Empty, StringComparison.Ordinal);

        var noRegionTables = RunLexemeEqual(allomorphs, stemNames, hasCompleteRegionTables: false);
        Assert.Equal(ParsimonyMeasureStatus.Inconclusive, noRegionTables.Run.Status);
        Assert.Empty(noRegionTables.Findings);
        Assert.DoesNotContain("_", noRegionTables.NoteReason ?? string.Empty, StringComparison.Ordinal);
    }
}
