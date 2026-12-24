using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;

namespace SIL.Motif.Commands.Records;

public sealed partial class RecordChangeSetLowerer
{
    private sealed partial class Run
    {
        private const string ExamplesKey = "examples";

        /// <summary>An example with translations, via <see cref="LexExampleOperationKinds.Create"/>.</summary>
        private CanonicalId LowerExample(RecordChange change, (string DeclaringClass, string Field, bool IsCustom) binding,
            CanonicalId target, string role, RecordObject subtree, RecordAnchor? anchor)
        {
            var owner = target.ToGuid();
            var made = _created.Contains(owner);
            var list = List(owner, ExamplesKey, binding) ?? (made ? _lists[(owner, ExamplesKey)] = [] : null);
            var placement = list is null ? null : !made ? Place(change, list, anchor, null)
                : list.Count > 0 ? new Placement(CanonicalId.FromGuid(list[^1]), null) : null;

            var knownWs = cache.ServiceLocator.WritingSystems.VernacularWritingSystems
                .Concat(cache.ServiceLocator.WritingSystems.AnalysisWritingSystems)
                .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var defaultVern = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;

            var (plainTexts, richTexts) = ReadExampleForms(change, subtree["example"], "example", knownWs);

            string? plainReference = null;
            List<TextRun>? richReference = null;
            if (subtree["reference"] is RecordScalar { IsEmpty: false } referenceScalar && referenceScalar.Text.Length > 0)
            {
                var runs = ParseRuns(change, referenceScalar.Text, defaultVern);
                if (runs.Count > 0)
                {
                    if (IsPlainRuns(runs) && runs[0].Ws == defaultVern)
                        plainReference = string.Concat(runs.Select(run => run.Text));
                    else
                        richReference = runs;
                }
            }

            var entity = subtree.Guid is { } given ? CanonicalId.FromGuid(given) : Id(role + ":entity");
            var translations = new List<object>();
            var richTranslations = new List<(CanonicalId Id, string Ws, string Plain, List<TextRun> Runs)>();
            var translationObjects = new List<(CanonicalId Id, RecordObject Translation)>();
            if (subtree["translations"] is RecordList translationList)
            {
                var translationIndex = 0;
                foreach (var item in translationList.Items)
                {
                    if (item is not RecordObject translation)
                        throw Refuse(RefusalCodes.RecordImportShapeUnsupported, change,
                            "A translation in an example must be an object.");
                    var typeName = TranslationTypeName(Target(translation, "type")) ?? throw Refuse(
                        RefusalCodes.RecordImportNotExecutable, change,
                        "A translation needs a type of Free, Literal, or Back translation.");
                    var (trPlain, trRich) = ReadExampleForms(change, translation["translation"], "translation", knownWs);
                    var trId = translation.Guid is { } trGiven ? CanonicalId.FromGuid(trGiven)
                        : Id(role + ":translation:" + translationIndex);
                    translations.Add(new
                    {
                        id = trId.Value,
                        type = typeName,
                        text = trPlain.Select(form => new { ws = form.Ws, text = form.Text }).ToArray(),
                    });
                    foreach (var rich in trRich)
                        richTranslations.Add((trId, rich.Ws, rich.Plain, rich.Runs));
                    translationObjects.Add((trId, translation));
                    translationIndex++;
                }
            }

            var createOpId = Id(role + ":" + LexExampleOperationKinds.Create);
            var after = JsonSerializer.SerializeToElement(new
            {
                text = plainTexts.Select(form => new { ws = form.Ws, text = form.Text }).ToArray(),
                reference = plainReference,
                translations,
            });
            _pending.Add(new OperationEnvelope(createOpId, LexExampleOperationKinds.Create,
                entityId: entity, target: target, after: after, placement: placement));
            _created.Add(entity.ToGuid());
            _classes[entity.ToGuid()] = "LexExampleSentence";
            foreach (var (trId, _) in translationObjects)
            {
                _created.Add(trId.ToGuid());
                _classes[trId.ToGuid()] = "CmTranslation";
            }

            foreach (var rich in richTexts)
                EmitRichFollowUp(entity, "LexExampleSentence.Example", rich.Ws, rich.Plain, rich.Runs,
                    role + ":example:" + rich.Ws, createOpId);
            if (richReference is not null)
                EmitRichFollowUp(entity, "LexExampleSentence.Reference", null, "", richReference,
                    role + ":reference", createOpId);
            foreach (var rich in richTranslations)
                EmitRichFollowUp(rich.Id, "CmTranslation.Translation", rich.Ws, rich.Plain, rich.Runs,
                    role + ":translation:" + rich.Id.Value + ":" + rich.Ws, createOpId);

            if (list is not null)
            {
                var at = placement?.After is { } afterId ? list.IndexOf(afterId.ToGuid()) + 1
                    : placement?.Before is { } beforeId ? Math.Max(0, list.IndexOf(beforeId.ToGuid()))
                    : list.Count;
                list.Insert(at, entity.ToGuid());
            }

            var beforeFields = _pending.Count;
            LowerFields(change, "LexExampleSentence", subtree, entity, role,
                (key, _) => key is "example" or "reference" or "translations");
            foreach (var (trId, trObj) in translationObjects)
                LowerFields(change, "CmTranslation", trObj, trId, role + ":translation:" + trId.Value,
                    (key, _) => key is "type" or "translation");
            for (var i = beforeFields; i < _pending.Count; i++)
            {
                var operation = _pending[i];
                if (operation.DependsOn.Any(dep => dep.OperationId == createOpId)) continue;
                _pending[i] = new OperationEnvelope(operation.OperationId, operation.Kind, operation.EntityId,
                    operation.Target, operation.After, operation.Placement,
                    operation.DependsOn.Append(new OperationDependency(createOpId)).ToArray(),
                    rationale: operation.Rationale);
            }
            return entity;
        }

        private (List<ExampleForm> Plain, List<(string Ws, string Plain, List<TextRun> Runs)> Rich) ReadExampleForms(
            RecordChange change, RecordValue? value, string fieldName, HashSet<string> knownWs)
        {
            var plain = new List<ExampleForm>();
            var rich = new List<(string Ws, string Plain, List<TextRun> Runs)>();
            if (value is RecordAlternatives alternatives)
            {
                foreach (var item in alternatives.Items)
                {
                    if (item.Value.IsEmpty || item.Value.Text.Length == 0)
                        continue;
                    if (!knownWs.Contains(item.Key))
                        throw Refuse(RefusalCodes.RecordImportNotExecutable, change,
                            $"'{item.Key}' is not one of this project's vernacular or analysis writing systems.");
                    var runs = ParseRuns(change, item.Value.Text, item.Key);
                    var text = string.Concat(runs.Select(run => run.Text));
                    if (text.Length == 0)
                        continue;
                    plain.Add(new(item.Key, text));
                    if (!IsPlainRuns(runs) || runs[0].Ws != item.Key)
                        rich.Add((item.Key, text, runs));
                }
            }
            if (plain.Count == 0)
                throw Refuse(RefusalCodes.RecordImportNotExecutable, change,
                    $"The {fieldName} needs text in at least one writing system.");
            return (plain, rich);
        }

        private void EmitRichFollowUp(CanonicalId target, string fieldName, string? ws, string plain,
            List<TextRun> runs, string role, CanonicalId createOpId)
        {
            var expected = plain.Length == 0 || ws is null
                ? new TextRichStringExpected("", TextRunsDigest.Of([]))
                : new TextRichStringExpected(plain,
                    TextRunsDigest.Of([new TextRunsDigest.RunFacts(plain, ws, [], [], null)]));
            var payload = new TextRichStringPayload(fieldName, ws, runs, expected);
            _pending.Add(new OperationEnvelope(Id(role + ":" + RichKind), RichKind,
                target: target, after: payload.ToJson(), dependsOn: [new OperationDependency(createOpId)]));
        }

        private static bool IsPlainRuns(IReadOnlyList<TextRun> runs) =>
            runs.Count > 0 && runs.All(run => run.Ws == runs[0].Ws && run.CharacterStyle is null && run.ObjData is null &&
                run.Props is not { Ints.Count: > 0 } && run.Props is not { Strings.Count: > 0 });

        private static string? TranslationTypeName(Guid? guid) => guid switch
        {
            { } value when value == CmPossibilityTags.kguidTranFreeTranslation => "free",
            { } value when value == CmPossibilityTags.kguidTranLiteralTranslation => "literal",
            { } value when value == CmPossibilityTags.kguidTranBackTranslation => "back",
            _ => null,
        };
    }
}
