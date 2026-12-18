using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.LCModel;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ComposeBatchTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Fact]
    public void ABatchLeavesTheDraftExactlyAsOneCallPerIntentWould()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var sequentialPhoneme = StartDraft(path, "one-at-a-time");
        var batchPhoneme = StartDraft(path, "batched");

        foreach (var (verb, intent) in Intents(sequentialPhoneme))
        {
            var single = RunSingle(path, "one-at-a-time", verb, intent);
            Assert.True(single.Succeeded, single.Refusal?.Message);
            AssertCreatedObjectsMatch(single.Value!);
        }
        var batch = ProposalCommands.ComposeBatch(new(path, Version, "batched", BatchJson(Intents(batchPhoneme))), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);

        Assert.Equal(Normalized(path, "one-at-a-time"), Normalized(path, "batched"));
        Assert.Equal(5, batch.Value!.Intents.Count);
        Assert.Equal(["compose-author-phoneme", "compose-author-natural-class", "compose-author-environment",
            "compose-author-phoneme", "compose-author-phonological-rule"], batch.Value.Intents.Select(intent => intent.Verb));
        Assert.All(batch.Value.Intents, AssertCreatedObjectsMatch);
        Assert.Equal(ReadDraft(path, "batched").Operations.Count, batch.Value.OperationCount);
    }

    [Fact]
    public void ALaterIntentSeesAnEarlierOneAndAFailureAddsNothing()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var phoneme = StartDraft(path, "all-or-nothing");
        var before = ReadDraft(path, "all-or-nothing");

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "all-or-nothing", BatchJson(
        [
            ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
            ("compose-author-natural-class", new { name = "again", abbreviation = "V", members = new[] { phoneme } }),
        ])), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal("draft.invalid", refused.Refusal!.Code);
        Assert.Contains("Intent 1 (compose-author-natural-class)", refused.Refusal.Message);
        Assert.Contains("already exists", refused.Refusal.Message);
        var after = ReadDraft(path, "all-or-nothing");
        Assert.Equal(before.Operations.Select(operation => operation.OperationId),
            after.Operations.Select(operation => operation.OperationId));
        Assert.Equal(before.ComposerProvenance.Count, after.ComposerProvenance.Count);
    }

    [Fact]
    public void ARefusedSingleEntryBatchNamesItsIndexAndVerb()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "one-refused");
        var before = ReadDraft(path, "one-refused");

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "one-refused", BatchJson(
            [("compose-author-phoneme", new { name = "again", representations = new[] { "a" } })])), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains("Intent 0 (compose-author-phoneme)", refused.Refusal!.Message);
        Assert.Equal("0", refused.Refusal.Facts["intentIndex"]);
        Assert.Equal("compose-author-phoneme", refused.Refusal.Facts["verb"]);
        Assert.Equal(before.Operations.Select(operation => operation.OperationId),
            ReadDraft(path, "one-refused").Operations.Select(operation => operation.OperationId));
    }

    [Fact]
    public void ManyIntentsUnderOneOwnerChainTheirOrderInsteadOfDependingOnEveryEarlierOne()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "chained");
        var intents = Enumerable.Range(0, 25).Select(index => ("compose-author-phoneme",
            (object)new { name = $"p{index}", representations = new[] { $"x{index}" } })).ToArray();

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "chained", BatchJson(intents)), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.All(batch.Value!.Intents, AssertCreatedObjectsMatch);
        var operations = ReadDraft(path, "chained").Operations;
        var byId = operations.ToDictionary(operation => operation.OperationId);
        var creates = operations.Where(operation => operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(26, creates.Length);
        Assert.All(operations, operation => Assert.True(operation.DependsOn.Count <= 4, operation.Kind));
        for (var index = 1; index < creates.Length; index++)
            Assert.Contains(creates[index - 1].OperationId, Ancestors(byId, creates[index].OperationId));
    }

    private static HashSet<string> Ancestors(IReadOnlyDictionary<string, DraftOperation> byId, string operationId)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(byId[operationId].DependsOn);
        while (pending.Count > 0)
            if (pending.Pop() is var next && found.Add(next))
                foreach (var parent in byId[next].DependsOn) pending.Push(parent);
        return found;
    }

    [Fact]
    public void ChainedDependenciesKeepCreatorsAndTheFullRemovalClosureAfterReorderedDryRun()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var firstPhoneme = StartDraft(path, "closure");
        var intents = Enumerable.Range(0, 8).Select(index => ("compose-author-phoneme",
            (object)new { name = $"p{index}", representations = new[] { $"x{index}" } })).ToArray();
        var batch = ProposalCommands.ComposeBatch(new(path, Version, "closure", BatchJson(intents)), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var independent = ProposalCommands.ComposeAuthorNaturalClass(new(path, Version, "closure",
            JsonSerializer.Serialize(new { name = "first", abbreviation = "F", members = new[] { firstPhoneme } })), TestActors.Person);
        Assert.True(independent.Succeeded, independent.Refusal?.Message);
        var before = ReadDraft(path, "closure");
        var creators = before.Operations.Where(operation => operation.EntityId is not null)
            .ToDictionary(operation => operation.EntityId!, operation => operation.OperationId);
        foreach (var operation in before.Operations.Where(operation =>
                     operation.Target is { } target && creators.ContainsKey(target)))
            Assert.Contains(creators[operation.Target!], operation.DependsOn);
        ReplayReversed(path, before);

        var pivot = batch.Value!.Intents[3].Operations.Single(operation =>
            operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).OperationId;
        var expectedRemoved = batch.Value.Intents.Skip(3).SelectMany(intent => intent.Operations)
            .Select(operation => operation.OperationId).ToHashSet(StringComparer.Ordinal);
        var refused = ProposalCommands.RemoveOperations(new(path, Version, "closure", [pivot], Force: false));
        Assert.Equal("operation.invalid-dependency", refused.Refusal?.Code);
        Assert.Contains(batch.Value.Intents[^1].Operations[0].OperationId, refused.Refusal!.Message);
        Assert.Equal(before.Operations.Select(operation => operation.OperationId),
            ReadDraft(path, "closure").Operations.Select(operation => operation.OperationId));

        var removed = ProposalCommands.RemoveOperations(new(path, Version, "closure", [pivot], Force: true));
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Equal(expectedRemoved.Order(StringComparer.Ordinal), removed.Value!.RemovedOperationIds
            .Concat(removed.Value.ForcedDependents.Select(operation => operation.OperationId)).Order(StringComparer.Ordinal));
        var after = ReadDraft(path, "closure");
        Assert.Equal(before.Operations.Where(operation => !expectedRemoved.Contains(operation.OperationId))
            .Select(operation => operation.OperationId), after.Operations.Select(operation => operation.OperationId));
        Assert.All(independent.Value!.Operations, operation =>
            Assert.Contains(after.Operations, retained => retained.OperationId == operation.OperationId));
        ReplayReversed(path, after);
    }

    private static void ReplayReversed(string path, DraftDocument draft)
    {
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        var reversed = new Proposal(proposal.ContractVersions, proposal.ProposalId, proposal.Requires,
            proposal.Operations.Reverse().ToArray(), proposal.Extensions);
        using var scratch = DryRunScratch.Adopt(
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(path), "reordered batch dependencies");
        Assert.NotEmpty(ProposalDryRunner.Run(scratch, reversed).ExpectedEffects);
        var expectedPhonemes = proposal.Operations.Where(operation =>
            operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal))
            .Select(operation => operation.EntityId!.Value.ToGuid()).Order().ToArray();
        Assert.Equal(expectedPhonemes, scratch.PeekCache().LangProject.PhonologicalDataOA.PhonemeSetsOS
            .SelectMany(set => set.PhonemesOC).Select(phoneme => phoneme.Guid).Order());
    }

    [Theory]
    [InlineData("""{"intents":[]}""", "at least one intent")]
    [InlineData("""{"intents":[{"verb":"add-set-gloss","intent":{}}]}""", "not a verb a batch can run")]
    [InlineData("""{"intents":[{"verb":"compose-author-phoneme","intent":{},"note":"x"}]}""", "each entry has 'verb'")]
    [InlineData("""{"intents":[],"draft":"x"}""", "one property, 'intents'")]
    [InlineData("""[{"verb":"compose-author-phoneme","intent":{}}]""", "one property, 'intents'")]
    [InlineData("""{"intents":[],"intents":[{"verb":"compose-author-phoneme","intent":{"name":"a","representations":["a"]}}]}""", "one property, 'intents'")]
    public void ABatchFileIsClosed(string json, string expected)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "closed", "Closed batch shape"), TestActors.Person).Succeeded);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "closed", json), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains(expected, refused.Refusal!.Message);
        Assert.Contains("discarded", refused.Refusal.Message);
        Assert.True(ProposalCommands.New(new(path, Version, "closed", "Closed batch shape"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ABatchIntentCarriesItsSiblingCitationToEveryLoweredOperation()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var seed = pristine.Seed;
        var intent = new
        {
            entry = CanonicalId.FromGuid(seed.FirstEntryId).Value,
            morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            ws = "fr",
            text = "zzCitedForm",
            sense = CanonicalId.FromGuid(seed.FirstSenseId).Value,
            glossWs = "en",
            glossText = "a cited gloss",
        };
        var json = JsonSerializer.Serialize(new
        {
            intents = new[]
            {
                new
                {
                    verb = "compose-author-lexeme-form",
                    intent,
                    citation = new { source = "Grammar 2026", locator = "§ 3" },
                },
            },
        });
        Assert.True(ProposalCommands.New(new(path, Version, "cited-batch", "Cited batch"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "cited-batch", json), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var cited = ReadDraft(path, "cited-batch").Operations
            .Select(operation => OperationCitation.FromProvenance(operation.Provenance))
            .OfType<OperationCitation>().ToArray();
        Assert.Equal(2, cited.Length);
        Assert.All(cited, citation => Assert.Equal(("Grammar 2026", "§ 3"),
            (citation.Source, citation.Locator)));
    }

    [Theory]
    [InlineData("""{"intents":[{"verb":"compose-author-phoneme","intent":{},"citation":{"source":"Grammar","type":"citation"}}]}""", "only 'source' and 'locator'")]
    [InlineData("""{"intents":[{"verb":"compose-author-phoneme","intent":{},"citation":{"source":" "}}]}""", "non-empty 'source'")]
    [InlineData("""{"intents":[{"verb":"compose-author-phoneme","intent":{},"citation":{"source":"Grammar"},"citation":{"source":"Other"}}]}""", "repeats a property")]
    public void ABatchRejectsMalformedCitationShapes(string json, string expected)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "bad-citation");
        var before = ReadDraft(path, "bad-citation").Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "bad-citation", json), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains(expected, refused.Refusal!.Message);
        Assert.Equal(before, ReadDraft(path, "bad-citation").Operations.Count);
    }

    [Fact]
    public void ABatchAcceptsA300CharacterLocatorAndRefusesA301CharacterOneNamingTheIntentAndTheLength()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "locator-limit");
        string Batch(int length) => System.Text.Json.JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-author-phoneme", intent = new { name = "a", representations = new[] { "a" } } },
                new
                {
                    verb = "compose-author-phoneme", intent = new { name = "b", representations = new[] { "b" } },
                    citation = new { source = "Grammar 2026", locator = new string('l', length) },
                },
            },
        });

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "locator-limit", Batch(301)), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("Intent 1 (compose-author-phoneme)", refused.Refusal!.Message);
        Assert.Contains("'locator' must be at most 300 characters", refused.Refusal.Message);
        Assert.Contains("301", refused.Refusal.Message.Replace("at most 300", ""));
        Assert.True(ProposalCommands.New(new(path, Version, "locator-limit-ok", "Batch limit"), TestActors.Person).Succeeded);
        var accepted = ProposalCommands.ComposeBatch(new(path, Version, "locator-limit-ok", Batch(300)), TestActors.Person);
        Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
    }

    [Fact]
    public void NamedCreatedValuesBindPhonemesAndRulesInOneDraft()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "named-values");
        var result = ProposalCommands.ComposeBatch(new(path, Version, "named-values", """
            {"intents":[
              {"verb":"compose-author-phonological-feature","as":"identity","intent":
                {"name":"identity","values":[{"name":"letter"},{"name":"slash"},{"name":"accent"}]}},
              {"verb":"compose-add-phonological-feature-value","as":"extra","intent":
                {"feature":"@identity","name":"parenthesis"}},
              {"verb":"compose-author-phoneme","as":"slash","intent":
                {"name":"slash","representations":["/"],"features":[{"feature":"@identity","value":"@identity:values:slash"}]}},
              {"verb":"compose-author-phoneme","as":"letter","intent":
                {"name":"letter c","representations":["c","C"],"features":[{"feature":"lookup:phonological-feature:identity","value":"lookup:phonological-feature-value:identity|letter"}]}},
              {"verb":"compose-author-phoneme","intent":
                {"name":"parenthesis","representations":["("],"features":[{"feature":"@identity","value":"@extra"}]}},
              {"verb":"compose-author-natural-class","intent":
                {"name":"literal slash","abbreviation":"SLASH","features":[{"feature":"@identity","value":"@identity:values:slash"}]}},
              {"verb":"compose-author-phonological-rule","intent":
                {"name":"slash becomes c","direction":"left-to-right","input":[{"phoneme":"@slash"}],"output":[{"phoneme":"@letter"}],"left":[],"right":[]}}
            ]}
            """), TestActors.Person);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var draft = ReadDraft(path, "named-values");
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        ProposalOperationSlotValidator.Validate(proposal);
        using var scratch = DryRunScratch.Adopt(new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(path),
            "Named value read-back");
        ProposalDryRunner.Run(scratch, proposal);
        var staged = scratch.PeekCache();
        var feature = Assert.IsAssignableFrom<IFsClosedFeature>(Assert.Single(staged.LangProject.PhFeatureSystemOA.FeaturesOC));
        Assert.Equal(4, feature.ValuesOC.Count);
        var phonemes = staged.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC;
        foreach (var (representation, expectedValue) in new[] { ("/", "slash"), ("c", "letter"), ("(", "parenthesis") })
        {
            var phoneme = Assert.Single(phonemes, item => item.CodesOS.Any(code =>
                code.Representation.get_String(staged.DefaultVernWs).Text == representation));
            var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(phoneme.FeaturesOA.FeatureSpecsOC));
            Assert.Equal(feature.Guid, spec.FeatureRA.Guid);
            Assert.Equal(expectedValue, spec.ValueRA.Name.get_String(staged.DefaultAnalWs).Text);
        }
        Assert.DoesNotContain("@identity", JsonSerializer.Serialize(ReplayProvenance.Without(draft.ComposerProvenance)));
        Assert.DoesNotContain("lookup:", JsonSerializer.Serialize(ReplayProvenance.Without(draft.ComposerProvenance)));
    }

    [Theory]
    [InlineData("@identity:values", "ambiguous")]
    [InlineData("@identity:values:missing", "matches nothing")]
    [InlineData("lookup:phonological-feature-value:identity|missing", "matches nothing")]
    public void AnUnresolvedFeatureValueRefusesTheWholeBatch(string reference, string reason)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "bad-value");
        var before = ReadDraft(path, "bad-value").Operations.Count;
        var result = ProposalCommands.ComposeBatch(new(path, Version, "bad-value", $$$"""
            {"intents":[
              {"verb":"compose-author-phonological-feature","as":"identity","intent":
                {"name":"identity","values":[{"name":"one"},{"name":"two"}]}},
              {"verb":"compose-author-phoneme","intent":{"name":"c","representations":["c"],
                "features":[{"feature":"@identity","value":"{{{reference}}}"}]}}
            ]}
            """), TestActors.Person);
        Assert.False(result.Succeeded);
        Assert.Contains(reason, result.Refusal!.Message);
        Assert.Equal(before, ReadDraft(path, "bad-value").Operations.Count);
    }

    private const string LabelledPhoneme =
        "{'verb': 'compose-author-phoneme', 'as': 'ph', 'intent': {'name': 'o', 'representations': ['o']}}";

    private static string Members(string reference, string name = "x") =>
        "{'verb': 'compose-author-natural-class', 'intent': {'name': '" + name + "', 'abbreviation': '" + name +
        "', 'members': ['" + reference + "']}}";

    [Fact]
    public void ALaterIntentNamesWhatAnEarlierOneCreatedByItsLabel()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "labelled");

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "labelled", (
            "{'intents': [" + LabelledPhoneme + "," + Members("@ph", "back") + "," + Members("@ph:phonemes", "back2") + "]}")
            .Replace('\'', '"')), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var phoneme = batch.Value!.Intents[0].CreatedObjects.Single(created => created.Kind.EndsWith("/createPhonemes")).Id;
        var draft = ReadDraft(path, "labelled");
        Assert.Equal(2, draft.Operations.Count(operation => operation.Kind.EndsWith("/createNaturalClasses")));
        var provenance = JsonSerializer.Serialize(ReplayProvenance.Without(draft.ComposerProvenance));
        Assert.DoesNotContain("@ph", provenance);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(provenance, phoneme).Count);
    }

    [Theory]
    [InlineData("later", "Intent 0", "forward reference")]
    [InlineData("msa", "Intent 1", "matches nothing")]
    [InlineData("duplicate", "Intent 1", "already declared")]
    public void ALabelThatCannotBeResolvedIsRefusedByNameAndNothingIsAdded(string case_, string intent, string reason)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "unresolved");
        var before = ReadDraft(path, "unresolved").Operations.Count;
        var entries = case_ switch
        {
            "later" => Members("@ph") + "," + LabelledPhoneme,
            "duplicate" => LabelledPhoneme + "," + LabelledPhoneme.Replace("'o'", "'u'"),
            _ => LabelledPhoneme + "," + Members("@ph:" + case_),
        };

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "unresolved",
            ("{'intents': [" + entries + "]}").Replace('\'', '"')), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains(intent, refused.Refusal!.Message);
        Assert.Contains(reason, refused.Refusal.Message);
        Assert.Equal(before, ReadDraft(path, "unresolved").Operations.Count);
    }

    [Fact]
    public void LiteralRepresentationsAndNamesDoNotBecomeReferences()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "literal-references");
        var result = ProposalCommands.ComposeBatch(new(path, Version, "literal-references", """
            {"intents":[
              {"verb":"compose-author-phoneme","as":"ph","intent":{"name":"o","representations":["o"]}},
              {"verb":"compose-author-phoneme","intent":{"name":"@ph","representations":["@ph","lookup:phoneme:a"]}}
            ]}
            """), TestActors.Person);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var recorded = ReadDraft(path, "literal-references").ComposerProvenance.Last().GetProperty("input");
        Assert.Equal("@ph", recorded.GetProperty("name").GetString());
        Assert.Equal(new[] { "@ph", "lookup:phoneme:a" },
            recorded.GetProperty("representations").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public void ATextThatNamesNoDeclaredLabelIsLeftAsAuthored()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "literal");

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "literal", BatchJson(
            [("compose-author-phoneme", new { name = "@home", representations = new[] { "o" } })])), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
    }

    [Fact]
    public void PlainTextEqualToADeclaredLabelIsNeverReplacedButTheAtFormIs()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "plain");

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "plain", (
            "{'intents': [" + LabelledPhoneme + "," +
            "{'verb': 'compose-author-phoneme', 'intent': {'name': 'ph', 'representations': ['p']}}," +
            Members("@ph", "ph") + "]}").Replace('\'', '"')), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var provenance = JsonSerializer.Serialize(ReplayProvenance.Without(ReadDraft(path, "plain").ComposerProvenance));
        JsonAssert.HasMember(provenance, "name", "ph");
        Assert.DoesNotContain("@ph", provenance);
    }

    [Fact]
    public void EveryComposingVerbOutsideParsimonyCanRunInABatch()
    {
        var composing = CommandCatalog.All
            .Where(command => command.ResponseType == typeof(ComposedOperationsResponse))
            .Select(command => command.Name)
            .Where(name => !name.StartsWith("parsimony ", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

        Assert.Equal(composing, ProposalCommands.DraftComposers.Keys.Order(StringComparer.Ordinal));
    }

    private static string RuleEntry(string phoneme, string name, string? entryExtra = null, string? placement = null) =>
        "{\"verb\": \"compose-author-phonological-rule\"," + (entryExtra is null ? "" : entryExtra + ",") +
        "\"intent\": {\"name\": \"" + name + "\", \"direction\": \"simultaneous\"," +
        "\"input\": [{\"phoneme\": \"" + phoneme + "\"}], \"output\": [{\"phoneme\": \"" + phoneme + "\"}]," +
        "\"left\": [{\"phoneme\": \"" + phoneme + "\"}], \"right\": [{\"phoneme\": \"" + phoneme + "\"}]" +
        (placement is null ? "" : ", \"placement\": " + placement) + "}}";

    private static string Raw(params string[] entries) => "{\"intents\": [" + string.Join(",", entries) + "]}";

    private const string LongAlias = "\"as\": \"aliasthatistoolongforthelimit\"";

    [Fact]
    public void AnAliasOverTheLimitIsRefusedBeforeAnyIntentRuns()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var phoneme = StartDraft(path, "alias");
        var before = ReadDraft(path, "alias").Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "alias", Raw(
            "{\"verb\": \"compose-author-phoneme\", \"intent\": {\"name\": \"o\", \"representations\": [\"o\"]}}",
            "{\"verb\": \"compose-author-phoneme\"," + LongAlias + ", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}")), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains("Intent 1", refused.Refusal!.Message);
        Assert.Contains("'as'", refused.Refusal.Message);
        Assert.Contains("21", refused.Refusal.Message);
        Assert.Equal("as", refused.Refusal.Facts["field"]);
        Assert.Equal(before, ReadDraft(path, "alias").Operations.Count);
        _ = phoneme;
    }

    [Fact]
    public void AMissingRulePlacementIsRefusedAtItsIndexBeforeAnyIntentRuns()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var phoneme = StartDraft(path, "placement");
        var before = ReadDraft(path, "placement").Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "placement", Raw(
            RuleEntry(phoneme, "first"), RuleEntry(phoneme, "second"))), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains("Intent 1 (compose-author-phonological-rule)", refused.Refusal!.Message);
        Assert.Contains("requires declared placement", refused.Refusal.Message);
        Assert.Equal("placement", refused.Refusal.Facts["field"]);
        Assert.Equal("1", refused.Refusal.Facts["intentIndex"]);
        Assert.Equal(before, ReadDraft(path, "placement").Operations.Count);
    }

    [Fact]
    public void ARulePlacedAfterALabelAnEarlierIntentInTheBatchCreatesPassesPreflightAndApplies()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var phoneme = StartDraft(path, "anchored");
        var before = ReadDraft(path, "anchored").Operations.Count;

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "anchored", Raw(
            RuleEntry(phoneme, "first", "\"as\": \"firstrule\""),
            RuleEntry(phoneme, "second", null, "{\"after\": \"@firstrule\"}"))), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.True(ReadDraft(path, "anchored").Operations.Count > before);
        Assert.Equal(ReadDraft(path, "anchored").Operations.Count, batch.Value!.OperationCount);
    }

    [Fact]
    public void ABatchReportsEveryStaticProblemAtOnce()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var phoneme = StartDraft(path, "everything");
        var before = ReadDraft(path, "everything").Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "everything", Raw(
            "{\"verb\": \"compose-author-phoneme\"," + LongAlias + ", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}",
            RuleEntry(phoneme, "first"),
            RuleEntry(phoneme, "second"),
            RuleEntry(phoneme, "third", null, "{\"after\": \"@later\"}"),
            RuleEntry(phoneme, "fourth", "\"as\": \"later\"", "{\"after\": \"@bad label\"}"))), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        var message = refused.Refusal!.Message;
        Assert.Contains("Intent 0 (compose-author-phoneme)", message);
        Assert.Contains("Intent 2 (compose-author-phonological-rule): a nonempty rule sequence requires declared placement", message);
        Assert.Contains("Intent 3 (compose-author-phonological-rule): Placement after label '@later' is a forward reference", message);
        Assert.DoesNotContain("Intent 4", message);
        Assert.Contains("the first 3", message);
        var items = JsonDocument.Parse(refused.Refusal.Facts["items"]).RootElement;
        Assert.Equal([0, 2, 3, 4], items.EnumerateArray().Select(item => item.GetProperty("index").GetInt32()));
        Assert.Contains("malformed", items[3].GetProperty("reason").GetString());
        Assert.Equal("4", refused.Refusal.Facts["itemCount"]);
        Assert.Equal("4", refused.Refusal.Facts["problemCount"]);
        Assert.Equal("0,2,3,4", refused.Refusal.Facts["problemIntents"]);
        Assert.Equal(before, ReadDraft(path, "everything").Operations.Count);
    }

    private static string FiveWithTwoBad(string phoneme) => BatchJson(
    [
        ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
        ("compose-author-natural-class", new { name = "again", abbreviation = "V", members = new[] { phoneme } }),
        ("compose-author-natural-class", new { name = "front", abbreviation = "F", members = new[] { phoneme } }),
        ("compose-author-natural-class", new { name = "front too", abbreviation = "F", members = new[] { phoneme } }),
        ("compose-author-natural-class", new { name = "back", abbreviation = "B", members = new[] { phoneme } }),
    ]);

    [Fact]
    public void TwoBadItemsOutOfFiveAreBothListedAndNothingIsStaged()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var phoneme = StartDraft(path, "two-bad");
        var before = ReadDraft(path, "two-bad").Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "two-bad", FiveWithTwoBad(phoneme)), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal("draft.invalid", refused.Refusal!.Code);
        Assert.Contains("2 intents were refused", refused.Refusal.Message);
        Assert.Contains("Intent 1 (compose-author-natural-class)", refused.Refusal.Message);
        Assert.Contains("Intent 3 (compose-author-natural-class)", refused.Refusal.Message);
        var items = JsonDocument.Parse(refused.Refusal.Facts["items"]).RootElement.EnumerateArray().ToArray();
        Assert.Equal([1, 3], items.Select(item => item.GetProperty("index").GetInt32()));
        Assert.All(items, item =>
        {
            Assert.Equal("compose-author-natural-class", item.GetProperty("composer").GetString());
            Assert.Equal("draft.invalid", item.GetProperty("code").GetString());
            Assert.Contains("already exists", item.GetProperty("reason").GetString());
        });
        Assert.False(items[0].TryGetProperty("afterFailedItem", out _));
        Assert.True(items[1].GetProperty("afterFailedItem").GetBoolean());
        Assert.Equal("2", refused.Refusal.Facts["itemCount"]);
        Assert.Equal(before, ReadDraft(path, "two-bad").Operations.Count);
    }

    [Fact]
    public void ValidateComposesEveryItemAndStagesNothing()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var phoneme = StartDraft(path, "validate");
        var before = ReadDraft(path, "validate").Operations.Count;

        var bad = ProposalCommands.ComposeBatch(new(path, Version, "validate", FiveWithTwoBad(phoneme), null, true), TestActors.Person);
        Assert.False(bad.Succeeded);
        Assert.Equal([1, 3], JsonDocument.Parse(bad.Refusal!.Facts["items"]).RootElement.EnumerateArray()
            .Select(item => item.GetProperty("index").GetInt32()));
        Assert.Contains("validate only", bad.Refusal.Message);

        var good = ProposalCommands.ComposeBatch(new(path, Version, "validate", BatchJson(
        [
            ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
            ("compose-author-natural-class", new { name = "front", abbreviation = "F", members = new[] { phoneme } }),
        ]), null, true), TestActors.Person);
        Assert.True(good.Succeeded, good.Refusal?.Message);
        Assert.True(good.Value!.Validated);
        Assert.Equal(2, good.Value.Intents.Count);
        Assert.Equal(before, ReadDraft(path, "validate").Operations.Count);

        var real = ProposalCommands.ComposeBatch(new(path, Version, "validate", BatchJson(
        [
            ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
        ])), TestActors.Person);
        Assert.True(real.Succeeded, real.Refusal?.Message);
        Assert.Null(real.Value!.Validated);
    }

    [Fact]
    public void TheItemsListIsCappedAtOneThousandAndCountsTheRest()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "capped");
        var entry = "{\"verb\": \"not-a-verb\", \"intent\": {}}";

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "capped", Raw(Enumerable.Repeat(entry, 1002).ToArray())), TestActors.Person);

        Assert.False(refused.Succeeded);
        var items = JsonDocument.Parse(refused.Refusal!.Facts["items"]).RootElement;
        Assert.Equal(1000, items.GetArrayLength());
        Assert.Equal("1002", refused.Refusal.Facts["itemCount"]);
        Assert.Equal("2", refused.Refusal.Facts["itemsOmitted"]);
        Assert.Contains("1002 problems found", refused.Refusal.Message);
        Assert.Contains("the first 3", refused.Refusal.Message);
        Assert.DoesNotContain("Intent 3 (not-a-verb)", refused.Refusal.Message);
    }

    [Fact]
    public void TheItemsListIsCappedOnTheComposerPathToo()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        var phoneme = StartDraft(path, "capped-composer");
        var intents = new List<(string Verb, object Intent)>
        {
            ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
        };
        for (var index = 0; index < 1002; index++)
            intents.Add(("compose-author-natural-class", new { name = "again", abbreviation = "V", members = new[] { phoneme } }));

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "capped-composer", BatchJson([.. intents])), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal(1000, JsonDocument.Parse(refused.Refusal!.Facts["items"]).RootElement.GetArrayLength());
        Assert.Equal("1002", refused.Refusal.Facts["itemCount"]);
        Assert.Equal("2", refused.Refusal.Facts["itemsOmitted"]);
        Assert.Contains("the first 3", refused.Refusal.Message);
    }

    [Fact]
    public void ARefusedItemBesideAnEditOfADraftCreatedClassLeavesTheEditAndLaterItemsUnaffected()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "rollback");
        var created = ProposalCommands.ComposeBatch(new(path, Version, "rollback", Raw(
            "{\"verb\": \"compose-author-phoneme\", \"as\": \"pa\", \"intent\": {\"name\": \"qa\", \"representations\": [\"qa\"]}}",
            "{\"verb\": \"compose-author-phoneme\", \"as\": \"pb\", \"intent\": {\"name\": \"qb\", \"representations\": [\"qb\"]}}",
            "{\"verb\": \"compose-author-natural-class\", \"as\": \"nc\", \"intent\": {\"name\": \"qs\", \"abbreviation\": \"QS\", \"members\": [\"@pa\", \"@pb\"]}}")), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var classId = created.Value!.Intents[2].CreatedObjects.First(item => item.Kind.Contains("NaturalClass", StringComparison.OrdinalIgnoreCase)).Id;
        var aId = created.Value.Intents[0].CreatedObjects.First().Id;
        var bId = created.Value.Intents[1].CreatedObjects.First().Id;
        var before = ReadDraft(path, "rollback").Operations.Count;

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "rollback", Raw(
            "{\"verb\": \"compose-edit-natural-class\", \"intent\": {\"target\": \"" + classId + "\", \"expectedMembers\": [\"" + aId + "\", \"" + bId + "\"], \"members\": [\"" + aId + "\"]}}",
            "{\"verb\": \"compose-author-natural-class\", \"intent\": {\"name\": \"dup\", \"abbreviation\": \"QS\", \"members\": [\"" + aId + "\"]}}",
            "{\"verb\": \"compose-author-natural-class\", \"intent\": {\"name\": \"fine\", \"abbreviation\": \"FN\", \"members\": [\"" + aId + "\"]}}")), TestActors.Person);

        Assert.False(batch.Succeeded);
        Assert.Equal([1], JsonDocument.Parse(batch.Refusal!.Facts["items"]).RootElement.EnumerateArray()
            .Select(item => item.GetProperty("index").GetInt32()));
        Assert.Equal(before, ReadDraft(path, "rollback").Operations.Count);
        var validated = ProposalCommands.ComposeBatch(new(path, Version, "rollback", Raw(
            "{\"verb\": \"compose-edit-natural-class\", \"intent\": {\"target\": \"" + classId + "\", \"expectedMembers\": [\"" + aId + "\", \"" + bId + "\"], \"members\": [\"" + aId + "\"]}}",
            "{\"verb\": \"compose-author-natural-class\", \"intent\": {\"name\": \"fine\", \"abbreviation\": \"FN\", \"members\": [\"" + aId + "\"]}}"), null, true), TestActors.Person);
        Assert.True(validated.Succeeded, validated.Refusal?.Message);
    }

    [Fact]
    public void AFailedBatchLeavesNoEmptyDraftBehindAndTheNextNewDraftSucceeds()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        Assert.True(ProposalCommands.New(new(path, Version, "gone", "Failed batch"), TestActors.Person).Succeeded);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "gone", Raw(
            "{\"verb\": \"compose-author-phoneme\"," + LongAlias + ", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}")), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("discarded", refused.Refusal!.Message);
        var again = ProposalCommands.New(new(path, Version, "gone", "Second try"), TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);
    }

    [Fact]
    public void AFailedBatchKeepsADraftThatAlreadyHoldsWork()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();
        StartDraft(path, "keeps");

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "keeps", Raw(
            "{\"verb\": \"compose-author-phoneme\"," + LongAlias + ", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}")), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.DoesNotContain("discarded", refused.Refusal!.Message);
        Assert.NotEmpty(ReadDraft(path, "keeps").Operations);
    }

    [Fact]
    public void AnEmptyDraftNameIsRefusedAsNotFound()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        cache.Dispose();

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "", Raw(
            "{\"verb\": \"compose-author-phoneme\", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}")), TestActors.Person);

        Assert.False(refused.Succeeded);
    }

    private static string StartDraft(string path, string draft)
    {
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Batch comparison"), TestActors.Person).Succeeded);
        var phoneme = ProposalCommands.ComposeAuthorPhoneme(new(path, Version, draft,
            JsonSerializer.Serialize(new { name = "a", representations = new[] { "a" } })), TestActors.Person);
        Assert.True(phoneme.Succeeded, phoneme.Refusal?.Message);
        return phoneme.Value!.Operations.Single(operation =>
            operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!;
    }

    private static (string Verb, object Intent)[] Intents(string phoneme) =>
    [
        ("compose-author-phoneme", new { name = "i", representations = new[] { "i" } }),
        ("compose-author-natural-class", new { name = "front", abbreviation = "F", members = new[] { phoneme } }),
        ("compose-author-environment", new
        {
            name = "after a", left = new[] { new { phoneme } }, right = Array.Empty<object>(),
        }),
        ("compose-author-phoneme", new { name = "u", representations = new[] { "u" } }),
        ("compose-author-phonological-rule", new
        {
            name = "round a",
            direction = "simultaneous",
            input = new[] { new { phoneme } },
            output = new[] { new { phoneme } },
            left = new[] { new { phoneme } },
            right = new[] { new { phoneme } },
        }),
    ];

    private static string BatchJson((string Verb, object Intent)[] intents) =>
        JsonSerializer.Serialize(new { intents = intents.Select(item => new { verb = item.Verb, intent = item.Intent }) });

    private static CommandOutcome<ComposedOperationsResponse> RunSingle(string path, string draft, string verb,
        object intent)
    {
        var json = JsonSerializer.Serialize(intent);
        return verb switch
        {
            "compose-author-phoneme" => ProposalCommands.ComposeAuthorPhoneme(new(path, Version, draft, json), TestActors.Person),
            "compose-author-natural-class" => ProposalCommands.ComposeAuthorNaturalClass(new(path, Version, draft, json), TestActors.Person),
            "compose-author-environment" => ProposalCommands.ComposeAuthorEnvironment(new(path, Version, draft, json), TestActors.Person),
            "compose-author-phonological-rule" => ProposalCommands.ComposeAuthorPhonologicalRule(
                new(path, Version, draft, json), TestActors.Person),
            _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, null),
        };
    }

    private static DraftDocument ReadDraft(string path, string draft)
    {
        var loaded = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<DraftDocument>.Success(ProposalCommands.DeserializeDraft(
                new ProposalRepository(database).GetDraft(draft).ProposalJson!)));
        Assert.True(loaded.Succeeded, loaded.Refusal?.Message);
        return loaded.Value!;
    }

    private static void AssertCreatedObjectsMatch(ComposedOperationsResponse response)
    {
        var expected = response.Operations.Where(operation => operation.EntityId is not null)
            .Select(operation => new CreatedObject(operation.EntityId!, operation.Kind)).ToArray();
        Assert.Equal(expected, response.CreatedObjects);
    }

    private static void AssertCreatedObjectsMatch(ComposedIntentResult result)
    {
        var expected = result.Operations.Where(operation => operation.EntityId is not null)
            .Select(operation => new CreatedObject(operation.EntityId!, operation.Kind)).ToArray();
        Assert.Equal(expected, result.CreatedObjects);
    }

    // Minted identities differ between the two Drafts, so each is replaced by its first-appearance order.
    private static string Normalized(string path, string draft)
    {
        var document = ReadDraft(path, draft);
        var text = JsonSerializer.Serialize(new { document.Operations, ComposerProvenance = ReplayProvenance.Without(document.ComposerProvenance) });
        var tokens = document.Operations
            .SelectMany(operation => new[] { operation.OperationId, operation.EntityId })
            .OfType<string>().Distinct().Select((id, index) => (id, token: $"#{index}"));
        foreach (var (id, token) in tokens)
            text = text.Replace(id, token, StringComparison.Ordinal);
        return text;
    }
}
