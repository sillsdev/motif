using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;

namespace SIL.Motif.Tests.Apply;

/// <summary>
/// Operations that create features, phonemes, a natural class, an environment, an affix process and entries with
/// feature structures, composed on a throwaway copy of the pristine project so that none of them exists in it.
/// </summary>
internal sealed class CreatingProposal
{
    private readonly List<OperationEnvelope> _setup = [];
    private readonly List<OperationEnvelope> _stem;
    private readonly List<OperationEnvelope> _derivational;
    private readonly List<OperationEnvelope> _existing;

    public CreatingProposal(PristineProjectFixture pristine)
    {
        using var cache = pristine.NewScratch();
        var category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);

        var feature = Setup(cache, AuthorInflectionFeatureComposer.Build(cache,
            new("Number", analysis, [new("Plural", "pl"), new("Singular", "sg")], Categories: [category])));
        var featureId = Created(feature, FsFeatureSystemFeaturesOperationKinds.Create);
        var valueId = Created(feature, FsClosedFeatureValuesOperationKinds.Create);
        var phoneme = Created(Setup(cache, AuthorPhonemeComposer.Build(cache, new("synthetic-q", ["q"]))),
            PhPhonemeSetPhonemesOperationKinds.Create);
        var naturalClass = Created(Setup(cache, AuthorNaturalClassComposer.Build(cache, new("synthetic", "SYN", [phoneme]))),
            PhPhonDataNaturalClassesOperationKinds.Create);
        var environment = Created(Setup(cache, AuthorEnvironmentComposer.Build(cache,
            new("after synthetic", [new(NaturalClass: naturalClass)], []))), PhPhonDataEnvironmentsOperationKinds.Create);
        Setup(cache, AuthorAffixProcessComposer.Build(cache, new AuthorAffixProcessIntent(
            CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphPrefix), "copying", analysis,
            new LexicalEntryMsa(LexicalEntryMsaKind.Unclassified, category),
            [new("C", NaturalClass: naturalClass), new("stem", Remaining: true)],
            [new(Copy: "C"), new(Copy: "C"), new(Copy: "stem")])));

        _stem = [.. AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("qaqa", vernacular,
            CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem), "templated stem", analysis,
            new LexicalEntryMsa(LexicalEntryMsaKind.Stem, category, InflFeats: [new(featureId, valueId)]),
            Environments: [environment]))];
        Execute(cache, _stem);
        _derivational = [.. AuthorLexicalEntryComposer.Build(cache, new AuthorLexicalEntryIntent("qiq", vernacular,
            CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphSuffix), "templated suffix", analysis,
            new LexicalEntryMsa(LexicalEntryMsaKind.Derivational, category, ToCategory: category)))];
        Execute(cache, _derivational);
        var derivationalMsa = Created(_derivational, LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        var structure = AuthorFeatureStructureComposer.Build(cache, new(derivationalMsa, "from"));
        Execute(cache, structure);
        _derivational.AddRange(structure);

        // Targets the project already holds, which the footprint reads instead of staging.
        _existing =
        [
            new(CanonicalId.Mint(), MoStemAllomorphPhoneEnvOperationKinds.AddRefPhoneEnv,
                target: CanonicalId.FromGuid(pristine.Seed.FirstLexemeFormId),
                after: JsonSerializer.SerializeToElement(new { member = environment.Value })),
            new(CanonicalId.Mint(), MoStemMsaPartOfSpeechOperationKinds.SetPartOfSpeech,
                target: CanonicalId.FromGuid(pristine.Seed.FirstEntryId),
                after: JsonSerializer.SerializeToElement(new { @ref = category.Value })),
        ];
    }

    /// <summary>The setup and existing-target operations, then whole entries until there are at least <paramref name="operations"/>.</summary>
    public List<OperationEnvelope> Operations(int operations, bool existingTargets = true)
    {
        var result = new List<OperationEnvelope>(_setup);
        if (existingTargets) result.AddRange(_existing);
        for (var entry = 0; result.Count < operations; entry++)
            result.AddRange(Copy(entry % 5 == 4 ? _derivational : _stem, entry));
        return result;
    }

    /// <summary>The setup the templates lean on: features, phoneme, natural class, environment and affix process.</summary>
    public IReadOnlyList<OperationEnvelope> SetupOperations => _setup;

    /// <summary>One stem entry with a sense, gloss, feature structure and environment.</summary>
    public IReadOnlyList<OperationEnvelope> StemTemplate => _stem;

    public static Proposal Of(IReadOnlyList<OperationEnvelope> operations) => new(
        new Dictionary<string, string> { ["grammar"] = "1.0", ["lexical"] = "1.0" }, CanonicalId.Mint(), null, operations);

    // The same operations on new identities, with a form and gloss of their own.
    internal static IEnumerable<OperationEnvelope> Copy(IReadOnlyList<OperationEnvelope> template, int number)
    {
        var fresh = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
        foreach (var operation in template)
        {
            fresh.Add(operation.OperationId.Value, CanonicalId.Mint());
            if (operation.EntityId is { } entity) fresh.Add(entity.Value, CanonicalId.Mint());
        }
        CanonicalId Map(CanonicalId id) => fresh.GetValueOrDefault(id.Value, id);
        CanonicalId? MapOptional(CanonicalId? id) => id is { } value ? Map(value) : null;

        foreach (var operation in template)
        {
            JsonElement? after = null;
            if (operation.After is { } original)
            {
                var node = JsonNode.Parse(original.GetRawText())!.AsObject();
                foreach (var (name, value) in node.ToArray())
                    if (name == "text" && value is JsonValue leaf && leaf.TryGetValue<string>(out var text))
                        node[name] = text + new string('q', 1 + number % 3) + number;
                Renew(node, fresh);
                after = JsonSerializer.SerializeToElement(node);
            }
            yield return new OperationEnvelope(Map(operation.OperationId), operation.Kind, MapOptional(operation.EntityId),
                MapOptional(operation.Target), after, operation.Placement,
                operation.DependsOn.Select(edge => new OperationDependency(Map(edge.OperationId))).ToArray(),
                rationale: operation.Rationale);
        }
    }

    // Replaces every template identity, also inside a list such as a complex form's components.
    private static void Renew(JsonNode node, IReadOnlyDictionary<string, CanonicalId> fresh)
    {
        foreach (var child in node is JsonObject map ? map.Select(pair => pair.Value).ToArray() : node.AsArray().ToArray())
            if (child is JsonObject or JsonArray) Renew(child, fresh);
            else if (child is JsonValue leaf && leaf.TryGetValue<string>(out var text) && fresh.TryGetValue(text, out var id))
                leaf.ReplaceWith(id.Value);
    }

    private IReadOnlyList<OperationEnvelope> Setup(LcmCache cache, IReadOnlyList<OperationEnvelope> operations)
    {
        Execute(cache, operations);
        _setup.AddRange(operations);
        return operations;
    }

    private static void Execute(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in OperationExecutionOrder.Sort(operations))
                OperationEffectCapture.Apply(OperationHandlerRegistry.Resolve(operation.Kind, "test fixture"), cache, operation, []);
        });

    private static CanonicalId Created(IEnumerable<OperationEnvelope> operations, string kind) =>
        operations.First(operation => operation.Kind == kind).EntityId!.Value;
}
