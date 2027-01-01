using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>End-to-end tests for #2910 Trial-exempt gloss/sense Proposals and both parser-invariance carve-outs.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class SenseExemptionTests : IDisposable
{
    private const string ProductVersion = "0.1.0";
    private readonly PristineProjectFixture _pristine;
    private readonly List<string> _scratchRoots = [];

    public SenseExemptionTests(PristineProjectFixture pristine) => _pristine = pristine;

    public void Dispose()
    {
        foreach (var root in _scratchRoots)
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed record World(
        string Root,
        string ProjectPath,
        string WorkerRoot,
        ProjectLocator Locator,
        IDisposable Env) : IDisposable
    {
        public void Dispose() => Env.Dispose();
    }

    private World CreateWorld()
    {
        var root = MachineScope.UniqueScratch("motif-sense-exempt-");
        _scratchRoots.Add(root);
        var sourceFwData = _pristine.CopyProjectFile();
        var projectDir = Path.Combine(root, "project");
        CopyDirectory(Path.GetDirectoryName(sourceFwData)!, projectDir);
        var projectPath = Path.Combine(projectDir, Path.GetFileName(sourceFwData));
        var workerRoot = Path.Combine(root, "worker");
        Directory.CreateDirectory(workerRoot);

        // Declare a [gate] so autonomous Apply requires either a green Trial or a real exemption.
        File.WriteAllText(
            Path.Combine(projectDir, Path.GetFileNameWithoutExtension(projectPath) + ".motif.toml"),
            """
            [gate]
            word-sets = ["gold"]

            [[review-word-set]]
            id = "gold"
            name = "Gold words"
            role = "regression"
            selection = "Gold words"
            """);

        var env = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            ["MOTIF_WORKER_ROOT"] = workerRoot,
        });
        var full = Path.GetFullPath(projectPath);
        return new World(root, projectPath, workerRoot,
            new ProjectLocator(full, Path.GetFileNameWithoutExtension(full)), env);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    private static void EditAndSave(string projectPath, Action<LcmCache> edit)
    {
        using var lease = ProjectApplyLease.TryAcquire(projectPath)!;
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCacheForWrite(projectPath, lease);
        NonUndoableUnitOfWorkHelper.DoUsingNewOrCurrentUOW(cache.ActionHandlerAccessor, () => edit(cache));
        loader.Save(cache, projectPath);
    }

    private static T ReadProject<T>(string projectPath, Func<LcmCache, T> read)
    {
        using var lease = ProjectApplyLease.TryAcquire(projectPath)!;
        using var cache = new FwDataProjectLoader().LoadCacheForWrite(projectPath, lease);
        return read(cache);
    }

    private static void CaptureBaseline(string projectPath)
    {
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(projectPath));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    private static (CanonicalId Id, Proposal Content, string Json) SaveFinalized(
        string projectPath, IReadOnlyList<OperationEnvelope> operations)
    {
        var id = CanonicalId.Mint("proposal/");
        var versions = operations
            .Select(op => op.Kind.Split('/', 2)[0])
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(group => group, _ => "1.0", StringComparer.Ordinal);
        var content = new Proposal(versions, id, [], operations);
        var json = JsonSerializer.Serialize(new
        {
            contractVersions = content.ContractVersions,
            proposalId = id.Value,
            operations = content.Operations.Select(op => new
            {
                operationId = op.OperationId.Value,
                kind = op.Kind,
                entityId = op.EntityId?.Value,
                target = op.Target?.Value,
                placement = op.Placement is { } p ? new { before = p.Before?.Value, after = p.After?.Value } : null,
                after = op.After,
                dependsOn = op.DependsOn?.Select(d => d.OperationId.Value).ToArray(),
                rationale = op.Rationale,
            }).ToArray(),
        }, new JsonSerializerOptions(MotifJson.CreateOptions())
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
        var digest = IntentDigest.Compute(content);
        using var database = ProjectMotifDatabase.Open(projectPath);
        new ProposalRepository(database).SaveRevision(
            new ProposalRevisionRecord(id, digest, json, "proposed", null, null, null),
            TestActors.Person.Identity);
        return (id, content, json);
    }

    private static SIL.Motif.Model.DryRun.DryRun RunDryRun(string projectPath, CanonicalId proposalId)
    {
        var dryRun = DryRunJobRunner.Run(projectPath, ProductVersion, proposalId.Value);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        using var database = ProjectMotifDatabase.Open(projectPath);
        var full = Path.GetFullPath(projectPath);
        var locator = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
        var jobs = new JobRepository(database).ListByProjectAndKind(
            ProjectWorkspaceKey.Compute(locator), JobCommands.DryRunKind);
        var job = jobs.Last(j => j.InputJson.Contains(proposalId.Value, StringComparison.Ordinal) &&
            j.DryRunJson is not null);
        return PublishedDryRunCodec.ReadPublished(job.DryRunJson!);
    }

    private static (ILexEntry Entry, IMoStemMsa Msa, ILexSense Sense) AddStemEntryWithSense(
        LcmCache cache, string form, string gloss, IPartOfSpeech? pos = null)
    {
        var wsVern = cache.DefaultVernWs;
        var wsAnal = cache.DefaultAnalWs;
        var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
        var stem = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
        entry.LexemeFormOA = stem;
        stem.Form.set_String(wsVern, TsStringUtils.MakeString(form, wsVern));
        var msa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
        entry.MorphoSyntaxAnalysesOC.Add(msa);
        msa.PartOfSpeechRA = pos;
        var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
        entry.SensesOS.Add(sense);
        sense.Gloss.set_String(wsAnal, TsStringUtils.MakeString(gloss, wsAnal));
        sense.MorphoSyntaxAnalysisRA = msa;
        return (entry, msa, sense);
    }

    private static IPartOfSpeech EnsurePos(LcmCache cache, string name)
    {
        var list = cache.LangProject.PartsOfSpeechOA;
        var existing = list.PossibilitiesOS.OfType<IPartOfSpeech>()
            .FirstOrDefault(p => p.Name.get_String(cache.DefaultAnalWs).Text == name);
        if (existing is not null) return existing;
        var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
        list.PossibilitiesOS.Add(pos);
        pos.Name.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString(name, cache.DefaultAnalWs));
        return pos;
    }

    [Fact]
    public void SafeComposeAddSenseCasesAreExempt()
    {
        using var world = CreateWorld();
        CanonicalId singleEntryId = default, singleMsaId = default;
        CanonicalId unequalEntryId = default, unusedUnequalMsaId = default;
        CanonicalId senselessNoRefsEntryId = default, senselessNoRefsMsaId = default;
        string analWs = "en";

        EditAndSave(world.ProjectPath, cache =>
        {
            analWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            var noun = EnsurePos(cache, "Noun");
            var verb = EnsurePos(cache, "Verb");

            // Case 1: 1 existing sense & 1 MSA
            var (e1, m1, _) = AddStemEntryWithSense(cache, "paka", "cat", noun);
            singleEntryId = CanonicalId.FromGuid(e1.Guid);
            singleMsaId = CanonicalId.FromGuid(m1.Guid);

            // Case 2: 2 unequal MSAs (Noun vs Verb), new sense uses previously unused Verb MSA
            var (e2, _, _) = AddStemEntryWithSense(cache, "kula", "food", noun);
            var m2Unused = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            e2.MorphoSyntaxAnalysesOC.Add(m2Unused);
            m2Unused.PartOfSpeechRA = verb;
            unequalEntryId = CanonicalId.FromGuid(e2.Guid);
            unusedUnequalMsaId = CanonicalId.FromGuid(m2Unused.Guid);

            // Case 3: 0 senses and 0 EntryRefsOS
            var e3 = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var stem3 = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            e3.LexemeFormOA = stem3;
            stem3.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("mama", cache.DefaultVernWs));
            var m3 = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            e3.MorphoSyntaxAnalysesOC.Add(m3);
            m3.PartOfSpeechRA = noun;
            senselessNoRefsEntryId = CanonicalId.FromGuid(e3.Guid);
            senselessNoRefsMsaId = CanonicalId.FromGuid(m3.Guid);
        });
        CaptureBaseline(world.ProjectPath);

        foreach (var (entryId, msaId, gloss) in new[]
        {
            (singleEntryId, singleMsaId, "feline"),
            (unequalEntryId, unusedUnequalMsaId, "eat"),
            (senselessNoRefsEntryId, senselessNoRefsMsaId, "mother"),
        })
        {
            var ops = ReadProject(world.ProjectPath, cache =>
                AddSenseComposer.Build(cache, new AddSenseIntent(entryId, gloss, analWs, Definition: "def " + gloss, Analysis: msaId)));

            Assert.False(OperationParseImpact.IsExemptWithoutProject(ops));
            Assert.True(OperationParseImpact.NeedsProjectRead(ops));
            Assert.True(OperationParseImpact.IsExempt(world.Locator, ops));

            var (proposalId, content, _) = SaveFinalized(world.ProjectPath, ops);
            var dryRun = RunDryRun(world.ProjectPath, proposalId);
            var safeOps = OperationParseImpact.SafeSenseOperationIds(world.Locator, content.Operations);
            Assert.NotEmpty(safeOps);
            var reason = OperationParseImpact.ExemptionReasonFor(
                content, dryRun.ExpectedEffects, isParseSafeSenseOp: op => safeOps.Contains(op.OperationId.Value));
            Assert.NotNull(reason);

            using var database = ProjectMotifDatabase.Open(world.ProjectPath);
            var record = new ProposalRepository(database).Get(proposalId);
            var manifest = ProposalRecordMapping.ToManifest(record);
            var decision = ApplyAuthorization.Evaluate(database, world.Locator, record, content, manifest,
                TestActors.Agent, null, null);
            Assert.False(decision.GatesApply);
            Assert.Null(decision.GateRefusal);
            Assert.True(decision.Authorized(force: false), string.Join("; ", decision.Readiness.Reasons));
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", false)]
    [InlineData("false", true)]
    public void CarveOut1_MergeMsas_TwoEqualSameClassMsas(string? mergeMsasSetting, bool expectExempt)
    {
        using var world = CreateWorld();
        CanonicalId entryId = default, unusedEarlierMsaId = default;
        string analWs = "en";

        EditAndSave(world.ProjectPath, cache =>
        {
            analWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            cache.LangProject.MorphologicalDataOA.ParserParameters = mergeMsasSetting is null
                ? "<ParserParameters/>"
                : $"<ParserParameters><HC><MergeMSAs>{mergeMsasSetting}</MergeMSAs></HC></ParserParameters>";
            var noun = EnsurePos(cache, "Noun");
            var entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var stem = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = stem;
            stem.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("kitabu", cache.DefaultVernWs));

            // Two equal same-class MSAs: A (earlier, NO sense) and B (later, HAS sense).
            var msaA = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msaA);
            msaA.PartOfSpeechRA = noun;

            var msaB = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msaB);
            msaB.PartOfSpeechRA = noun;

            var sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("book", cache.DefaultAnalWs));
            sense.MorphoSyntaxAnalysisRA = msaB;

            entryId = CanonicalId.FromGuid(entry.Guid);
            unusedEarlierMsaId = CanonicalId.FromGuid(msaA.Guid);
        });
        CaptureBaseline(world.ProjectPath);

        var ops = ReadProject(world.ProjectPath, cache =>
            AddSenseComposer.Build(cache, new AddSenseIntent(entryId, "volume", analWs, Analysis: unusedEarlierMsaId)));
        Assert.Equal(expectExempt, OperationParseImpact.IsExempt(world.Locator, ops));

        var (proposalId, content, _) = SaveFinalized(world.ProjectPath, ops);
        var dryRun = RunDryRun(world.ProjectPath, proposalId);
        var safeOps = OperationParseImpact.SafeSenseOperationIds(world.Locator, content.Operations);
        var reason = OperationParseImpact.ExemptionReasonFor(
            content, dryRun.ExpectedEffects, isParseSafeSenseOp: op => safeOps.Contains(op.OperationId.Value));
        Assert.Equal(expectExempt, reason is not null);

        if (!expectExempt)
        {
            var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
                world.ProjectPath, proposalId.Value, null, TestActors.Agent, new ApplyAttribution("try-merge-msa")));
            Assert.False(applied.Succeeded);
            Assert.Equal("apply.trial-missing", applied.Refusal!.Code);
        }
    }

    [Fact]
    public void CarveOut2_SenselessEntryWithEntryRefs_KeepsTrial()
    {
        using var world = CreateWorld();
        CanonicalId variantEntryId = default, variantMsaId = default;
        string analWs = "en";

        EditAndSave(world.ProjectPath, cache =>
        {
            analWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            var noun = EnsurePos(cache, "Noun");
            var (mainEntry, _, _) = AddStemEntryWithSense(cache, "mtoto", "child", noun);

            // Variant entry with 0 senses and 1 EntryRef pointing to mainEntry.
            var variant = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            var stem = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
            variant.LexemeFormOA = stem;
            stem.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString("mtoto2", cache.DefaultVernWs));
            var msa = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            variant.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = noun;
            var entryRef = cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            variant.EntryRefsOS.Add(entryRef);
            entryRef.ComponentLexemesRS.Add(mainEntry);

            variantEntryId = CanonicalId.FromGuid(variant.Guid);
            variantMsaId = CanonicalId.FromGuid(msa.Guid);
        });
        CaptureBaseline(world.ProjectPath);

        var ops = ReadProject(world.ProjectPath, cache =>
            AddSenseComposer.Build(cache, new AddSenseIntent(variantEntryId, "variant gloss", analWs, Analysis: variantMsaId)));
        Assert.False(OperationParseImpact.IsExempt(world.Locator, ops));

        var (proposalId, content, _) = SaveFinalized(world.ProjectPath, ops);
        var dryRun = RunDryRun(world.ProjectPath, proposalId);
        var safeOps = OperationParseImpact.SafeSenseOperationIds(world.Locator, content.Operations);
        Assert.Null(OperationParseImpact.ExemptionReasonFor(
            content, dryRun.ExpectedEffects, isParseSafeSenseOp: op => safeOps.Contains(op.OperationId.Value)));

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
            world.ProjectPath, proposalId.Value, null, TestActors.Agent, new ApplyAttribution("try-variant")));
        Assert.False(applied.Succeeded);
        Assert.Equal("apply.trial-missing", applied.Refusal!.Code);
    }

    [Fact]
    public void CarveOut3_ExistingSense_CrossEntryMsa_ClearMsa_MixedGrammar_KeepTrial()
    {
        using var world = CreateWorld();
        CanonicalId entry1Id = default, sense1Id = default, msa1Id = default, msa2Id = default;
        string analWs = "en";

        EditAndSave(world.ProjectPath, cache =>
        {
            analWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            var noun = EnsurePos(cache, "Noun");
            var (e1, m1, s1) = AddStemEntryWithSense(cache, "nyumba", "house", noun);
            var (_, m2, _) = AddStemEntryWithSense(cache, "mlango", "door", noun);
            entry1Id = CanonicalId.FromGuid(e1.Guid);
            sense1Id = CanonicalId.FromGuid(s1.Guid);
            msa1Id = CanonicalId.FromGuid(m1.Guid);
            msa2Id = CanonicalId.FromGuid(m2.Guid);
        });
        CaptureBaseline(world.ProjectPath);

        // 1. setMorphoSyntaxAnalysis on an existing sense
        var existingMsaEdit = new[]
        {
            new OperationEnvelope(CanonicalId.Mint(), LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis,
                target: sense1Id, after: JsonSerializer.SerializeToElement(new { @ref = msa1Id.Value })),
        };
        Assert.False(OperationParseImpact.IsExempt(world.Locator, existingMsaEdit));

        // 2. setMorphoSyntaxAnalysis on a newly created sense pointing to ANOTHER entry's MSA
        var newSenseId = CanonicalId.Mint();
        var crossEntryOps = new[]
        {
            new OperationEnvelope(CanonicalId.Mint(), LexEntrySensesOperationKinds.Create,
                entityId: newSenseId, target: entry1Id, after: JsonSerializer.SerializeToElement(new { })),
            new OperationEnvelope(CanonicalId.Mint(), LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis,
                target: newSenseId, after: JsonSerializer.SerializeToElement(new { @ref = msa2Id.Value })),
        };
        Assert.False(OperationParseImpact.IsExempt(world.Locator, crossEntryOps));
        var crossSafe = OperationParseImpact.SafeSenseOperationIds(world.Locator, crossEntryOps);
        Assert.DoesNotContain(crossEntryOps[1].OperationId.Value, crossSafe);

        // 3. clearMorphoSyntaxAnalysis
        var clearMsa = new[]
        {
            new OperationEnvelope(CanonicalId.Mint(), LexSenseMorphoSyntaxAnalysisOperationKinds.ClearMorphoSyntaxAnalysis,
                target: sense1Id, after: JsonSerializer.SerializeToElement(new { })),
        };
        Assert.False(OperationParseImpact.IsExempt(world.Locator, clearMsa));

        // 4. compose-add-sense + setCitationForm
        var addSense = ReadProject(world.ProjectPath, cache =>
            AddSenseComposer.Build(cache, new AddSenseIntent(entry1Id, "home", analWs, Analysis: msa1Id)));
        var mixed = addSense.Append(new OperationEnvelope(
            CanonicalId.Mint(), LexEntryCitationFormOperationKinds.SetCitationForm,
            target: entry1Id, after: JsonSerializer.SerializeToElement(new { ws = "en", text = "nyumba" }))).ToArray();
        Assert.False(OperationParseImpact.IsExempt(world.Locator, mixed));
    }

    [Fact]
    public void LiveDryRun_AddSensePlusSetGlossPlusGuideSection_AppliesAutonomouslyAndMatchesApplyVerdict()
    {
        using var world = CreateWorld();
        CanonicalId lpId = default, entryId = default, senseId = default, msaId = default;
        string analWs = "en";

        EditAndSave(world.ProjectPath, cache =>
        {
            analWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            lpId = CanonicalId.FromGuid(cache.LangProject.Guid);
            var noun = EnsurePos(cache, "Noun");
            var (entry, msa, sense) = AddStemEntryWithSense(cache, "rafiki", "friend", noun);
            entryId = CanonicalId.FromGuid(entry.Guid);
            msaId = CanonicalId.FromGuid(msa.Guid);
            senseId = CanonicalId.FromGuid(sense.Guid);
        });
        CaptureBaseline(world.ProjectPath);

        var addSenseOps = ReadProject(world.ProjectPath, cache =>
            AddSenseComposer.Build(cache, new AddSenseIntent(entryId, "companion", analWs, Definition: "close ally", Analysis: msaId)));
        var editGloss = new OperationEnvelope(
            CanonicalId.Mint(), LexicalSenseOperationKinds.SetGloss,
            target: senseId, after: JsonSerializer.SerializeToElement(new { ws = analWs, text = "dear friend" }));
        var sectionId = CanonicalId.Mint();
        var addGuide = new OperationEnvelope(
            CanonicalId.Mint(), GdrSectionOperationKinds.Create,
            entityId: sectionId, target: lpId,
            after: JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["id"] = "1",
                ["title"] = "Senses",
                ["ws"] = analWs,
                ["listEntity"] = CanonicalId.Mint().Value,
            }));

        OperationEnvelope[] allOps = [.. addSenseOps, editGloss, addGuide];
        var (proposalId, content, _) = SaveFinalized(world.ProjectPath, allOps);
        var dryRun = RunDryRun(world.ProjectPath, proposalId);

        // Verify live Dry Run emits no stray non-report-only warning that blocks MatchExactEffects.
        var safeOps = OperationParseImpact.SafeSenseOperationIds(world.Locator, content.Operations);
        var reason = OperationParseImpact.ExemptionReasonFor(
            content, dryRun.ExpectedEffects, isParseSafeSenseOp: op => safeOps.Contains(op.OperationId.Value));
        Assert.NotNull(reason);

        // Verify ApplyVerdict agrees with apply --autonomous (no Trial, succeeds).
        var verdict = ApplyVerdict.Read(world.ProjectPath, proposalId.Value, TestActors.Agent);
        Assert.Null(verdict.Unknown);
        Assert.Null(verdict.Refusal);

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(
            world.ProjectPath, proposalId.Value, null, TestActors.Agent, new ApplyAttribution("sense-plus-guide")));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var receipt = applied.Value!.Receipt!;
        var readiness = Assert.IsType<ReadinessProjection>(receipt.Readiness);
        Assert.True(readiness.CorrectnessAssessmentExempt);
        Assert.False(readiness.CorrectnessAssessmentRequired);
        Assert.Equal(reason, readiness.CorrectnessAssessmentExemptionReason);
        Assert.Contains("Correctness Assessment not required: " + reason, receipt.ResultNote, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("false", true)]
    [InlineData("malformed", false)]
    public void SubsenseMsaAndMultipleNewSensesRespectMergeMsasAndApplyVerdictParity(string mergeSetting, bool expectExempt)
    {
        using var world = CreateWorld();
        CanonicalId entryId = default, senseId = default, foreignMsaId = default, unusedEqualMsaId = default;
        EditAndSave(world.ProjectPath, cache =>
        {
            cache.LangProject.MorphologicalDataOA.ParserParameters = mergeSetting == "malformed"
                ? "<broken"
                : $"<ParserParameters><HC><MergeMSAs>{mergeSetting}</MergeMSAs></HC></ParserParameters>";
            var noun = EnsurePos(cache, "Noun");
            var (entry, usedMsa, sense) = AddStemEntryWithSense(cache, "kiti", "chair", noun);
            var (_, otherMsa, _) = AddStemEntryWithSense(cache, "meza", "table", noun);
            var unusedSibling = cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(unusedSibling);
            unusedSibling.PartOfSpeechRA = noun;
            entryId = CanonicalId.FromGuid(entry.Guid);
            senseId = CanonicalId.FromGuid(sense.Guid);
            foreignMsaId = CanonicalId.FromGuid(otherMsa.Guid);
            unusedEqualMsaId = CanonicalId.FromGuid(unusedSibling.Guid);
            _ = usedMsa;
        });
        CaptureBaseline(world.ProjectPath);

        // Two new subsenses both targeting one unused equal-sibling MSA.
        var sub1 = CanonicalId.Mint();
        var sub2 = CanonicalId.Mint();
        OperationEnvelope[] ops =
        [
            new(CanonicalId.Mint(), LexSenseSensesOperationKinds.Create, entityId: sub1, target: senseId,
                after: JsonSerializer.SerializeToElement(new { })),
            new(CanonicalId.Mint(), LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, target: sub1,
                after: JsonSerializer.SerializeToElement(new { @ref = unusedEqualMsaId.Value })),
            new(CanonicalId.Mint(), LexSenseSensesOperationKinds.Create, entityId: sub2, target: senseId,
                after: JsonSerializer.SerializeToElement(new { }),
                placement: new Placement(sub1, null)),
            new(CanonicalId.Mint(), LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, target: sub2,
                after: JsonSerializer.SerializeToElement(new { @ref = unusedEqualMsaId.Value })),
        ];
        Assert.Equal(expectExempt, OperationParseImpact.IsExempt(world.Locator, ops));
        var (proposalId, content, _) = SaveFinalized(world.ProjectPath, ops);
        var dryRun = RunDryRun(world.ProjectPath, proposalId);
        var safeOps = OperationParseImpact.SafeSenseOperationIds(world.Locator, content.Operations);
        var reason = OperationParseImpact.ExemptionReasonFor(content, dryRun.ExpectedEffects,
            isParseSafeSenseOp: op => safeOps.Contains(op.OperationId.Value));
        Assert.Equal(expectExempt, reason is not null);
        var verdict = ApplyVerdict.Read(world.ProjectPath, proposalId.Value, TestActors.Agent);
        Assert.Equal(expectExempt, verdict.Refusal is null);

        // Cross-entry subsense MSA is always unsafe.
        var badSub = CanonicalId.Mint();
        OperationEnvelope[] crossOps =
        [
            new(CanonicalId.Mint(), LexSenseSensesOperationKinds.Create, entityId: badSub, target: senseId,
                after: JsonSerializer.SerializeToElement(new { })),
            new(CanonicalId.Mint(), LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis, target: badSub,
                after: JsonSerializer.SerializeToElement(new { @ref = foreignMsaId.Value })),
        ];
        Assert.False(OperationParseImpact.IsExempt(world.Locator, crossOps));
    }

    [Fact]
    public void LiveDryRun_ExemptWordDecisionOpsPassWhileSpellingStatusAndRefEvalStayGated()
    {
        using var world = CreateWorld();
        CanonicalId lpId = default, wfId = default, analysisId = default;
        string vernWs = "qaa";
        EditAndSave(world.ProjectPath, cache =>
        {
            lpId = CanonicalId.FromGuid(cache.LangProject.Guid);
            vernWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            var wf = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create();
            wf.Form.set_String(cache.DefaultVernWs, "kazi");
            wfId = CanonicalId.FromGuid(wf.Guid);
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wf.AnalysesOC.Add(analysis);
            analysisId = CanonicalId.FromGuid(analysis.Guid);
        });
        CaptureBaseline(world.ProjectPath);

        // Exempt word-decision op: createWordforms (live DryRun).
        var newWf = CanonicalId.Mint();
        var wfOps = new[]
        {
            new OperationEnvelope(CanonicalId.Mint(), LangProjectWordformsOperationKinds.Create,
                entityId: newWf, target: lpId,
                after: JsonSerializer.SerializeToElement(new { ws = vernWs, text = "safi" })),
        };
        var (wfPropId, wfContent, _) = SaveFinalized(world.ProjectPath, wfOps);
        var wfDry = RunDryRun(world.ProjectPath, wfPropId);
        Assert.True(OperationParseImpact.IsExempt(world.Locator, wfOps));
        Assert.Equal(OperationParseImpact.WordDecisionExemptionReason,
            OperationParseImpact.ExemptionReasonFor(wfContent, wfDry.ExpectedEffects));

        // Exempt word-decision op: createAnalyses (live DryRun).
        var newAnalysis = CanonicalId.Mint();
        var anOps = new[]
        {
            new OperationEnvelope(CanonicalId.Mint(), WfiAnalysisOperationKinds.CreateAnalysis,
                entityId: newAnalysis, target: wfId,
                after: JsonSerializer.SerializeToElement(new { morphs = new[] { new { guessedString = "safi" } } })),
        };
        var (anPropId, anContent, _) = SaveFinalized(world.ProjectPath, anOps);
        var anDry = RunDryRun(world.ProjectPath, anPropId);
        Assert.True(OperationParseImpact.IsExempt(world.Locator, anOps));
        Assert.Equal(OperationParseImpact.WordDecisionExemptionReason,
            OperationParseImpact.ExemptionReasonFor(anContent, anDry.ExpectedEffects));

        // Negative checks (PR #2951 Round 3): setSpellingStatus and standalone addRefEvaluations stay gated.
        var spellingOp = new OperationEnvelope(CanonicalId.Mint(), WfiWordformSpellingStatusOperationKinds.SetSpellingStatus,
            target: wfId, after: JsonSerializer.SerializeToElement(new { value = 2 }));
        Assert.False(OperationParseImpact.IsExempt(world.Locator, [spellingOp]));
        var (spPropId, spContent, _) = SaveFinalized(world.ProjectPath, [spellingOp]);
        var spDry = RunDryRun(world.ProjectPath, spPropId);
        Assert.Null(OperationParseImpact.ExemptionReasonFor(spContent, spDry.ExpectedEffects));

        var refEvalOp = new OperationEnvelope(CanonicalId.Mint(), WfiAnalysisOperationKinds.AddRefEvaluations,
            target: analysisId, after: JsonSerializer.SerializeToElement(new { member = HumanEvaluationPayload.Approves }));
        Assert.False(OperationParseImpact.IsExempt(world.Locator, [refEvalOp]));
    }
}
