using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Gdr;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.TextEditing.Markdown;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Advisory stale-section warnings from applied Receipts newer than a Guide section's last text change.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GdrStaleSectionAdviceTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-gdr-stale-");

    private (LcmCache Cache, ICmPossibility Section, IPhRegularRule Rule, MotifDatabase Db) Seed()
    {
        Directory.CreateDirectory(_root);
        var cache = pristine.NewScratch();
        SeededGdrs.Seed(cache);
        ICmPossibility? section = null;
        IPhRegularRule? rule = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            rule = cache.ServiceLocator.GetInstance<IPhRegularRuleFactory>().Create();
            cache.LangProject.PhonologicalDataOA.PhonRulesOS.Add(rule);
            rule.Name.set_String(cache.DefaultAnalWs, "voicing");
            section = SeededGdrs.Records(cache).PossibilitiesOS
                .First(item => item.Abbreviation.get_String(cache.DefaultAnalWs).Text == "GDR-1");
            var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            section.DiscussionOA.ParagraphsOS.Add(para);
            var bldr = para.Contents.GetBldr();
            bldr.Replace(0, 0, "voicing rule", null);
            var link = new MarkdownObject
            {
                Kind = MarkdownObjectKind.InternalLink,
                Guid = rule.Guid,
                Url = FieldWorksLinks.ForTarget("proj", new FieldWorksLinkTarget("PhonologicalRuleEdit", rule.Guid)),
            };
            Assert.True(DefaultObjectMapper.Instance.TryCreateObjData(link, out var objData, out _));
            bldr.SetStrPropValue(0, 12, (int)FwTextPropType.ktptObjData, objData);
            para.Contents = bldr.GetString();
        });
        var db = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"),
            new ProjectLocator(Path.GetFullPath(cache.ProjectId.Path), Path.GetFileNameWithoutExtension(cache.ProjectId.Path)),
            MotifSchema.CurrentSchema, new Version(1, 0));
        return (cache, section!, rule!, db);
    }

    private static void RecordReceipt(MotifDatabase db, string proposalId, DateTimeOffset recordedUtc, params OperationEnvelope[] operations)
    {
        var digest = "sha256:" + new string('a', 64);
        var groups = operations.Select(op => op.Kind.Split('/')[0]).Distinct(StringComparer.Ordinal)
            .ToDictionary(group => group, _ => "1", StringComparer.Ordinal);
        var proposal = new
        {
            contractVersions = groups,
            proposalId,
            operations = operations.Select(op =>
            {
                var item = new Dictionary<string, object?> { ["operationId"] = op.OperationId.Value, ["kind"] = op.Kind };
                if (op.EntityId is { } entity) item["entityId"] = entity.Value;
                if (op.Target is { } target) item["target"] = target.Value;
                if (op.After is { } after) item["after"] = after;
                return item;
            }),
        };
        var json = JsonSerializer.Serialize(proposal);
        _ = SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(json);
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, $digest, 'applied');
            INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($id, $digest, $bytes, $utc);
            INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES ($rid, $id, $digest, '{}', $utc);
            """;
        cmd.Parameters.AddWithValue("$id", proposalId);
        cmd.Parameters.AddWithValue("$digest", digest);
        cmd.Parameters.AddWithValue("$bytes", Encoding.UTF8.GetBytes(json));
        cmd.Parameters.AddWithValue("$rid", CanonicalId.Mint().Value);
        cmd.Parameters.AddWithValue("$utc", recordedUtc.ToUniversalTime().ToString("O"));
        cmd.ExecuteNonQuery();
    }

    private static OperationEnvelope Op(string kind, Guid? target = null, Guid? entityId = null, object? after = null) =>
        new(CanonicalId.Mint(), kind,
            entityId is { } e ? CanonicalId.FromGuid(e) : null,
            target is { } t ? CanonicalId.FromGuid(t) : null,
            after is null ? null : JsonSerializer.SerializeToElement(after));

    private static OperationEnvelope ParagraphEdit(Guid sectionId, params (string? Style, string Text)[] newParagraphs)
    {
        var order = new object?[newParagraphs.Length];
        var changed = new object[newParagraphs.Length];
        for (var i = 0; i < newParagraphs.Length; i++)
        {
            order[i] = null;
            changed[i] = new
            {
                index = i,
                key = (string?)null,
                style = newParagraphs[i].Style,
                runs = new[] { new { text = newParagraphs[i].Text, ws = "en" } },
            };
        }
        return Op(TextParagraphsOperationKinds.Set, target: sectionId, after: new
        {
            field = "CmPossibility.Discussion",
            order,
            changed,
            removed = Array.Empty<string>(),
            expected = new { },
        });
    }

    [Fact]
    public void NoReceiptsProducesNoStaleFindingAndCodeIsAdvisoryOnly()
    {
        var (cache, _, _, db) = Seed();
        using var owned = cache;
        using var ownedDb = db;

        Assert.True(GdrSyncChecker.IsAdvisoryOnly(GdrSyncCodes.SectionStale));
        Assert.Empty(GdrStaleSectionAdvice.Findings(cache, db));
    }

    [Fact]
    public void DecisionOnlyAppendDoesNotClearStaleSectionWhileProseEditDoes()
    {
        var (cache, section, rule, db) = Seed();
        using var owned = cache;
        using var ownedDb = db;
        var baseTime = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var p1 = CanonicalId.Mint().Value;
        var p2 = CanonicalId.Mint().Value;
        var p3 = CanonicalId.Mint().Value;

        RecordReceipt(db, p1, baseTime,
            Op("grammar/phSegmentRule/setDisabled", target: rule.Guid, after: new { disabled = false }));
        RecordReceipt(db, p2, baseTime.AddHours(1),
            ParagraphEdit(section.Guid,
                ("Heading 2", "Decisions"),
                ("Bulleted List", "voicing rule or assimilation, I am choosing voicing rule, because simpler.")));

        var stale = Assert.Single(GdrStaleSectionAdvice.Findings(cache, db));
        Assert.Equal(GdrSyncCodes.SectionStale, stale.Code);
        Assert.Equal("GDR-1", stale.Gdr);
        Assert.Equal([p1], stale.Subjects);
        Assert.Contains("with no recorded text change.", stale.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("guide reaffirm", stale.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("motif guide edit GDR-1 --from-file", stale.Message, StringComparison.Ordinal);

        var pRename = CanonicalId.Mint().Value;
        RecordReceipt(db, pRename, baseTime.AddMinutes(90),
            Op(CmPossibilityNameOperationKinds.SetName, target: section.Guid, after: new { ws = "en", text = "Renamed title" }));
        Assert.Single(GdrStaleSectionAdvice.Findings(cache, db));

        RecordReceipt(db, p3, baseTime.AddHours(2),
            ParagraphEdit(section.Guid, ("Normal", "Updated prose describing voicing rule.")));
        Assert.Empty(GdrStaleSectionAdvice.Findings(cache, db));
    }

    [Fact]
    public void DecisionOnlyEditInSameReceiptDoesNotHideLinkedObjectChange()
    {
        var (cache, section, rule, db) = Seed();
        using var owned = cache;
        using var ownedDb = db;
        var t = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var p1 = CanonicalId.Mint().Value;

        RecordReceipt(db, p1, t,
            Op("grammar/phSegmentRule/setDisabled", target: rule.Guid, after: new { disabled = false }),
            ParagraphEdit(section.Guid, (null, "- A or B, I am choosing A, because it is cleaner.")));

        var stale = Assert.Single(GdrStaleSectionAdvice.Findings(cache, db));
        Assert.Equal(GdrSyncCodes.SectionStale, stale.Code);
        Assert.Equal([p1], stale.Subjects);
    }

    [Fact]
    public void CreatingASiblingRuleInAReceiptFlagsSectionLinkingExistingRule()
    {
        var (cache, _, _, db) = Seed();
        using var owned = cache;
        using var ownedDb = db;
        var t = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var p1 = CanonicalId.Mint().Value;

        RecordReceipt(db, p1, t,
            Op(PhPhonDataPhonRulesOperationKinds.Create,
                target: cache.LangProject.PhonologicalDataOA.Guid,
                entityId: Guid.NewGuid()));

        var stale = Assert.Single(GdrStaleSectionAdvice.Findings(cache, db));
        Assert.Equal(GdrSyncCodes.SectionStale, stale.Code);
        Assert.Equal("GDR-1", stale.Gdr);
        Assert.Equal([p1], stale.Subjects);
    }

    [Fact]
    public void ReaffirmingAPatternOwnedByTheSectionClearsStaleWarning()
    {
        var (cache, section, rule, db) = Seed();
        using var owned = cache;
        using var ownedDb = db;
        Guid patternGuid = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var pattern = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            section.SubPossibilitiesOS.Add(pattern);
            patternGuid = pattern.Guid;
            pattern.Name.set_String(cache.DefaultAnalWs, GuidePatternBlock.NamePrefix + "test");
            var block = new GuidePatternBlock("p1", GuidePatternBlock.AgentClass,
                new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero), null, null, null,
                "c1:0123456789abcdef", "c1:fedcba9876543210", ["en"]);
            pattern.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            foreach (var line in block.Lines(_ => "x"))
            {
                var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                pattern.DiscussionOA.ParagraphsOS.Add(para);
                var bldr = para.Contents.GetBldr();
                bldr.Replace(0, 0, line, null);
                para.Contents = bldr.GetString();
            }
        });
        var t = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        RecordReceipt(db, CanonicalId.Mint().Value, t,
            Op("grammar/phSegmentRule/setDisabled", target: rule.Guid, after: new { disabled = false }));
        Assert.Single(GdrStaleSectionAdvice.Findings(cache, db));

        RecordReceipt(db, CanonicalId.Mint().Value, t.AddMinutes(30),
            Op(GuidePatternOperationKinds.Reaffirm, target: patternGuid, after: new { by = "person", reason = "still true" }));
        Assert.Empty(GdrStaleSectionAdvice.Findings(cache, db));
    }

    [Fact]
    public void CheckAtAnUnappliedProposalSkipsStaleSectionAdvice()
    {
        var (cache, _, rule, db) = Seed();
        var project = cache.ProjectId.Path;
        db.Dispose();
        new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);
        cache.Dispose();
        Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(project), _root).Succeeded);

        var dbPath = SIL.Motif.Worker.Store.ProjectDatabaseCatalog.DatabasePathFor(
            new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project)));
        using (var store = MotifDatabase.OpenOwned(dbPath,
            new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project)),
            MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            RecordReceipt(store, CanonicalId.Mint().Value, new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero),
                Op("grammar/phSegmentRule/setDisabled", target: rule.Guid, after: new { disabled = false }));
        }

        var baselineCheck = GdrQuery.Check(new GdrCheckRequest(project, RunBlocks: false), TestActors.Person);
        Assert.True(baselineCheck.Succeeded, baselineCheck.Refusal?.Message);
        Assert.Contains(baselineCheck.Value!.Findings, f => f.Code == GdrSyncCodes.SectionStale);

        Assert.True(SIL.Motif.Commands.GdrEditCommands.Edit(
            new GdrEditRequest(project, "GDR-1", "updated body"), TestActors.Person).Succeeded);
        var proposal = SIL.Motif.Commands.ProposalCommands.Show(
            new SIL.Motif.Commands.Requests.ShowProposalRequest(project, "test", SIL.Motif.Commands.PendingChanges.DraftName),
            TestActors.Person).Value!.ProposalId;

        var atProposal = GdrQuery.Check(new GdrCheckRequest(project, Claims: true, At: proposal, RunBlocks: false), TestActors.Person);
        Assert.True(atProposal.Succeeded, atProposal.Refusal?.Message);
        Assert.DoesNotContain(atProposal.Value!.Findings, f => f.Code == GdrSyncCodes.SectionStale);
    }

    private sealed class EmptyExamples : IGdrExampleEvidence
    {
        public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words, string writingSystem) =>
            new Dictionary<string, GdrExampleReading>(StringComparer.Ordinal);
    }

    [Fact]
    public void TrialReadFullMatchesPostApplyGuideCheckNoRunForUnnamedFrameObjectAndStaleSection()
    {
        var (cache, _, rule, db) = Seed();
        var project = cache.ProjectId.Path;
        db.Dispose();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var frame = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            SeededGdrs.Records(cache).PossibilitiesOS.Add(frame);
            frame.Name.set_String(cache.DefaultAnalWs, GdrTemplate.FramePartTitle);
            frame.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            frame.DiscussionOA.ParagraphsOS.Add(para);
            para.Contents = SIL.LCModel.Core.Text.TsStringUtils.MakeString(
                string.Join("\n", GuideFrameCheck.FrameObjects(cache).Select(item => $"- {item.Name} ({item.Kind})")),
                cache.DefaultAnalWs);

            // Simulate the candidate Proposal having been applied: adds an unnamed word class.
            var added = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(added);
            added.Name.set_String(cache.DefaultAnalWs, "NewClass");
        });
        new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);

        var proposalId = CanonicalId.Mint().Value;
        OperationEnvelope[] operations = [Op("grammar/phSegmentRule/setDisabled", target: rule.Guid, after: new { disabled = false })];

        var dbPath = SIL.Motif.Worker.Store.ProjectDatabaseCatalog.DatabasePathFor(
            new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project)));
        GdrCheckResponse trialView;
        using (var store = MotifDatabase.OpenOwned(dbPath,
            new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project)),
            MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            trialView = GdrSyncChecker.ReadFull(cache, store,
                [new GdrStaleSectionAdvice.PendingProposal(proposalId, operations)]).Judge(new EmptyExamples());
        }
        cache.Dispose();

        Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(project), _root).Succeeded);
        using (var store = MotifDatabase.OpenOwned(dbPath,
            new ProjectLocator(Path.GetFullPath(project), Path.GetFileNameWithoutExtension(project)),
            MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            RecordReceipt(store, proposalId, new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero), operations);
        }

        var postApply = GdrQuery.Check(new GdrCheckRequest(project, RunBlocks: false), TestActors.Person);
        Assert.True(postApply.Succeeded, postApply.Refusal?.Message);

        Assert.False(trialView.InSync);
        Assert.Equal(postApply.Value!.InSync, trialView.InSync);
        Assert.Contains(trialView.Findings, f => f.Code == GdrSyncCodes.FrameObjectUnnamed && f.Subjects.Contains("NewClass"));
        Assert.Contains(trialView.Findings, f => f.Code == GdrSyncCodes.SectionStale && f.Subjects.Contains(proposalId));
        Assert.Equal(
            postApply.Value.Findings.Select(f => (f.Code, f.Gdr, f.Kind, f.Count, string.Join("|", f.Subjects))),
            trialView.Findings.Select(f => (f.Code, f.Gdr, f.Kind, f.Count, string.Join("|", f.Subjects))));
        Assert.Equal(postApply.Value.Coverage, trialView.Coverage);
    }

    [Fact]
    public void EditingASectionDoesNotMarkCrossReferencingSectionStaleWhileLinkedRuleStillDoes()
    {
        var (cache, sectionA, rule, db) = Seed();
        using var owned = cache;
        using var ownedDb = db;
        ICmPossibility? sectionB = null;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            sectionB = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
            SeededGdrs.Records(cache).PossibilitiesOS.Add(sectionB);
            sectionB.Abbreviation.set_String(cache.DefaultAnalWs, "GDR-2");
            sectionB.Name.set_String(cache.DefaultAnalWs, "Outline");
            sectionB.DiscussionOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
            var para = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
            sectionB.DiscussionOA.ParagraphsOS.Add(para);
            var bldr = para.Contents.GetBldr();
            bldr.Replace(0, 0, "see GDR-1", null);
            var link = new MarkdownObject
            {
                Kind = MarkdownObjectKind.InternalLink,
                Guid = sectionA.Guid,
                Url = FieldWorksLinks.ForTarget("proj", new FieldWorksLinkTarget("CmPossibility", sectionA.Guid)),
            };
            Assert.True(DefaultObjectMapper.Instance.TryCreateObjData(link, out var objData, out _));
            bldr.SetStrPropValue(0, 9, (int)FwTextPropType.ktptObjData, objData);
            para.Contents = bldr.GetString();
        });

        var t = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var editA = ParagraphEdit(sectionA.Guid, ("Normal", "Revised text in section A."));
        RecordReceipt(db, CanonicalId.Mint().Value, t, editA);

        // Editing section A must neither flag section B stale nor report B as links-changed-object.
        Assert.Empty(GdrStaleSectionAdvice.Findings(cache, db));
        var hits = GuideSectionImpact.Compute(GuideLinkIndex.Build(cache), cache, [editA]);
        var hit = Assert.Single(hits);
        Assert.Equal("GDR-1", hit.Number);
        Assert.Equal(GuideSectionImpact.Edited, hit.Reason);

        // Editing a grammar/lexicon object linked by section A must still flag section A stale.
        var ruleEdit = CanonicalId.Mint().Value;
        RecordReceipt(db, ruleEdit, t.AddHours(1),
            Op("grammar/phSegmentRule/setDisabled", target: rule.Guid, after: new { disabled = false }));
        var stale = Assert.Single(GdrStaleSectionAdvice.Findings(cache, db));
        Assert.Equal("GDR-1", stale.Gdr);
        Assert.Equal([ruleEdit], stale.Subjects);
    }

    [Fact]
    public void CompressedReceiptTriggersStaleFindingAndCorruptGzipIsSkipped()
    {
        var (cache, _, rule, db) = Seed();
        using var owned = cache;
        using var ownedDb = db;
        var baseTime = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var pCompressed = CanonicalId.Mint().Value;
        var pCorrupt = CanonicalId.Mint().Value;
        var digest = "sha256:" + new string('b', 64);
        var op = Op("grammar/phSegmentRule/setDisabled", target: rule.Guid, after: new { disabled = false });
        RecordReceipt(db, pCompressed, baseTime, op);
        var compressedBytes = ProposalRevisionStorage.Encode(GetRawRevisionBytes(db, pCompressed));
        using (var connection = db.OpenConnection())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE ProposalRevisions SET ProposalJson = $b1 WHERE ProposalId = $id1;
                INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id2, $d, 'applied');
                INSERT INTO ProposalRevisions (ProposalId, IntentDigest, ProposalJson, CreatedUtc) VALUES ($id2, $d, $b2, $utc);
                INSERT INTO Receipts (ReceiptId, ProposalId, IntentDigest, ReceiptJson, RecordedUtc) VALUES ($r2, $id2, $d, '{}', $utc);
                """;
            cmd.Parameters.AddWithValue("$id1", pCompressed);
            cmd.Parameters.AddWithValue("$id2", pCorrupt);
            cmd.Parameters.AddWithValue("$d", digest);
            cmd.Parameters.AddWithValue("$b1", compressedBytes);
            cmd.Parameters.AddWithValue("$b2", new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0xDE, 0xAD });
            cmd.Parameters.AddWithValue("$r2", CanonicalId.Mint().Value);
            cmd.Parameters.AddWithValue("$utc", baseTime.ToUniversalTime().ToString("O"));
            cmd.ExecuteNonQuery();
        }

        var stale = Assert.Single(GdrStaleSectionAdvice.Findings(cache, db));
        Assert.Equal("GDR-1", stale.Gdr);
        Assert.Equal([pCompressed], stale.Subjects);
    }

    private static byte[] GetRawRevisionBytes(MotifDatabase db, string proposalId)
    {
        using var connection = db.OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT ProposalJson FROM ProposalRevisions WHERE ProposalId = $id;";
        cmd.Parameters.AddWithValue("$id", proposalId);
        return (byte[])cmd.ExecuteScalar()!;
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
