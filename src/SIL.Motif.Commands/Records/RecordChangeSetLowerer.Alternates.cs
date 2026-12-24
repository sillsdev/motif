using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Composers;
using SIL.TextEditing.Markdown.Records;
using SIL.TextEditing.Project;

namespace SIL.Motif.Commands.Records;

public sealed partial class RecordChangeSetLowerer
{
    private sealed partial class Run
    {
        private const string AlternatesKey = "allomorphs";

        internal ComposingScratch? Composing { get; init; }

        private static bool IsAlternate(RecordChange change) =>
            change is { Kind: RecordChangeKind.AddObject, ObjectType: "LexEntry", Field: AlternatesKey };

        /// <summary>The first non-empty vernacular form, or the default vernacular ws with empty text.</summary>
        private (string Ws, string Text) VernacularFormText(RecordObject owner)
        {
            var vernacular = cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Select(item => item.Id).ToList();
            if (owner["form"] is RecordAlternatives alternatives)
                foreach (var item in alternatives.Items)
                    if (!item.Value.IsEmpty && vernacular.Contains(item.Key))
                        return (item.Key, item.Value.Text);
            return (cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id, "");
        }

        /// <summary>An alternate form, made by the composer <c>compose-batch</c> uses.</summary>
        private CanonicalId LowerAlternate(RecordChange change, (string DeclaringClass, string Field, bool IsCustom) binding,
            CanonicalId target, string role, RecordObject subtree)
        {
            var owner = target.ToGuid();
            var made = _created.Contains(owner);
            var list = List(owner, AlternatesKey, binding) ?? (_lists[(owner, AlternatesKey)] = []);
            var placement = !made ? Place(change, list, change.Anchor, null)
                : list.Count > 0 ? new Placement(CanonicalId.FromGuid(list[^1]), null) : null;
            var (ws, formText) = VernacularFormText(subtree);
            if (Target(subtree, "morph-type") is not { } morph)
                throw Refuse(RefusalCodes.RecordImportNotExecutable, change, "An alternate form needs a morph type.");
            var environments = Targets(subtree, "phone-env").Select(item => CanonicalId.FromGuid(item)).ToList();
            var classes = Targets(subtree, "inflection-classes").Select(item => CanonicalId.FromGuid(item)).ToList();
            var stemName = Target(subtree, "stem-name") is { } name ? CanonicalId.FromGuid(name) : (CanonicalId?)null;
            var intent = new AuthorAlternateFormIntent(target, formText, ws, CanonicalId.FromGuid(morph),
                environments.Count == 0 ? null : environments, classes.Count == 0 ? null : classes, placement, stemName);
            var entity = subtree.Guid is { } given ? CanonicalId.FromGuid(given) : Id(role + ":entity");
            var minted = 0;
            CanonicalId Mint() => minted++ == 0 ? entity : Id(role + ":compose:" + minted);
            if (Composing is null)
                throw Refuse(RefusalCodes.RecordImportShapeUnsupported, change, "This lowering cannot compose an alternate form.");
            IReadOnlyList<OperationEnvelope> composed;
            string formClass;
            try
            {
                var declared = subtree.Class;
                (composed, formClass) = Composing.After(Operations.Concat(_pending), scratch =>
                {
                    var className = AuthorLexicalEntryComposer.FormClassName(scratch, CanonicalId.FromGuid(morph));
                    if (declared is not null && declared != className)
                        throw new InvalidOperationException($"The form is a {declared}, and the morph type gives a {className}.");
                    return (AuthorAlternateFormComposer.Build(scratch, intent, Mint), className);
                });
            }
            catch (Exception exception) when (exception is InvalidOperationException or ContractParseException or ArgumentException
                or KeyNotFoundException)
            {
                throw Refuse(RefusalCodes.RecordImportNotExecutable, change, exception.Message);
            }
            _pending.AddRange(composed);
            var form = entity.ToGuid();
            _created.Add(form);
            _classes[form] = formClass;
            var effective = composed[0].Placement;
            var at = effective?.After is { } after ? list.IndexOf(after.ToGuid()) + 1
                : effective?.Before is { } before ? Math.Max(0, list.IndexOf(before.ToGuid()))
                : list.Count;
            list.Insert(at, form);
            LowerFields(change, formClass, subtree, entity, role,
                (key, item) => key is "morph-type" or "phone-env" or "inflection-classes" or "stem-name" || key == "form" && item == ws);
            return entity;
        }
    }
}
