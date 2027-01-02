using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Moves one sense, with its sub-senses, examples and import residue, out of its entry into either a new entry
/// of its own or an existing target entry.
/// </summary>
/// <param name="Sense">The top-level sense to move.</param>
/// <param name="Form">The new entry's lexeme form, without affix hyphens (new-entry mode).</param>
/// <param name="FormWritingSystem">The vernacular writing system tag of <paramref name="Form"/> (new-entry mode).</param>
/// <param name="MorphType">The existing morph type of the new entry's lexeme form (new-entry mode).</param>
/// <param name="Msa">
/// The grammatical info of the new entry (new-entry mode). Absent means the new entry gets a copy of the sense's own
/// analysis, which FieldWorks' "move sense to a copy of its entry" also does.
/// </param>
/// <param name="TargetEntry">
/// Existing entry to move the sense into (existing-entry mode). Mutually exclusive with <paramref name="Form"/>,
/// <paramref name="FormWritingSystem"/>, <paramref name="MorphType"/> and <paramref name="Msa"/>.
/// </param>
/// <param name="TargetAnalysis">
/// Optional analysis owned by <paramref name="TargetEntry"/>. Absent uses the target entry's only analysis; a target
/// entry with several analyses requires this field.
/// </param>
public sealed record MoveSenseToEntryIntent(
    CanonicalId Sense,
    string? Form = null,
    string? FormWritingSystem = null,
    CanonicalId? MorphType = null,
    LexicalEntryMsa? Msa = null,
    CanonicalId? TargetEntry = null,
    CanonicalId? TargetAnalysis = null);

/// <summary>Parses the closed JSON intent for moving a sense to a new entry or an existing entry.</summary>
public static class MoveSenseToEntryIntentParser
{
    private const string ConstructName = "MoveSenseToEntry";

    /// <summary>
    /// Reads the sense and either the new entry's form, writing system, morph type and optional grammatical info,
    /// or an existing <c>targetEntry</c> with optional <c>targetAnalysis</c>.
    /// </summary>
    public static MoveSenseToEntryIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName,
            "sense", "form", "formWs", "morphType", "msa", "targetEntry", "targetAnalysis");
        var sense = SoundSystemIntentParsing.Id(authored, "sense");
        var hasTargetEntry = authored.TryGetProperty("targetEntry", out _);
        var hasTargetAnalysis = authored.TryGetProperty("targetAnalysis", out _);
        var hasForm = authored.TryGetProperty("form", out _);
        var hasFormWs = authored.TryGetProperty("formWs", out _);
        var hasMorphType = authored.TryGetProperty("morphType", out _);
        var hasMsa = authored.TryGetProperty("msa", out _);
        if (hasTargetEntry)
        {
            if (hasForm || hasFormWs || hasMorphType || hasMsa)
                throw new Contract.Parsing.ContractParseException(
                    $"'{ConstructName}': give either 'targetEntry' (with optional 'targetAnalysis') to move into an " +
                    "existing entry, or 'form', 'formWs' and 'morphType' (with optional 'msa') to create a new entry, not both.");
            return new MoveSenseToEntryIntent(
                sense,
                TargetEntry: SoundSystemIntentParsing.Id(authored, "targetEntry"),
                TargetAnalysis: hasTargetAnalysis ? SoundSystemIntentParsing.Id(authored, "targetAnalysis") : null);
        }
        if (hasTargetAnalysis)
            throw new Contract.Parsing.ContractParseException(
                $"'{ConstructName}': 'targetAnalysis' requires 'targetEntry'.");
        return new MoveSenseToEntryIntent(
            sense,
            SoundSystemIntentParsing.Text(authored, "form"),
            SoundSystemIntentParsing.Text(authored, "formWs"),
            SoundSystemIntentParsing.Id(authored, "morphType"),
            hasMsa ? AuthorLexicalEntryIntentParser.ParseMsa(authored, ConstructName) : null);
    }
}

/// <summary>
/// Lowers a sense move into either the creates of a new entry (its lexeme form and analysis) plus one
/// <see cref="LexSenseMoveOperationKinds.MoveToEntry"/>, or one <see cref="LexSenseMoveOperationKinds.MoveToEntry"/>
/// into an existing target entry. The sense keeps its identity, glosses, definitions, examples, sub-senses and
/// import residue. An entry's only sense moves only when the entry stays a variant of a stem, and the old entry's
/// analysis is removed when no sense uses it any more.
/// </summary>
public static class MoveSenseToEntryComposer
{
    private const string ConstructName = "MoveSenseToEntry";
    private const string Rationale = "Authored by the MoveSenseToEntry composer: the sense belongs to an entry of its own.";
    private const string ExistingTargetRationale = "Authored by the MoveSenseToEntry composer: the sense belongs to the target entry.";

    /// <summary>Composes the move without mutating the caller's project.</summary>
    /// <param name="cache">The project to resolve <paramref name="intent"/>'s references against.</param>
    /// <param name="intent">The authored move.</param>
    /// <param name="mintId">Overrides id minting; the Draft supplies one so ids stay unique within it.</param>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, MoveSenseToEntryIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var sense = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Sense, ConstructName) as ILexSense
            ?? throw new InvalidOperationException($"'{ConstructName}': the sense id must name a sense.");
        if (sense.Owner is not ILexEntry from)
            throw new InvalidOperationException($"'{ConstructName}': only a top-level sense of an entry can be moved.");
        if (from.SensesOS.Count < 2 && SenselessVariant.WhyNotAllowed(from) is { } why)
            throw new InvalidOperationException(
                $"'{ConstructName}': the entry has only this sense and {why}. An entry may lose its last sense only " +
                "when it stays a variant of a stem. Edit the entry's lexeme form instead.");
        var moved = sense.AllSenses.ToArray();
        var oldMsa = LexSenseMoveHandler.RequireMovable(sense, moved, from);
        var deleteMsa = oldMsa is not null && oldMsa.Owner?.Guid == from.Guid && LexSenseMoveHandler.Unused(from, moved, oldMsa)
            ? CanonicalId.FromGuid(oldMsa.Guid).Value : null;
        var source = mintId ?? (() => CanonicalId.Mint());

        if (intent.TargetEntry is { } targetEntryRaw)
        {
            if (intent.Form is not null || intent.FormWritingSystem is not null || intent.MorphType is not null || intent.Msa is not null)
                throw new InvalidOperationException(
                    $"'{ConstructName}': give either 'targetEntry' (with optional 'targetAnalysis') to move into an " +
                    "existing entry, or 'form', 'formWs' and 'morphType' (with optional 'msa') to create a new entry, not both.");
            return BuildToExistingEntry(cache, intent, sense, from, targetEntryRaw, deleteMsa, source);
        }
        if (intent.TargetAnalysis is not null)
            throw new InvalidOperationException($"'{ConstructName}': 'targetAnalysis' requires 'targetEntry'.");
        if (intent.Form is null || intent.FormWritingSystem is null || intent.MorphType is null)
            throw new InvalidOperationException(
                $"'{ConstructName}': give either 'targetEntry' to move into an existing entry, or 'form', 'formWs' " +
                "and 'morphType' to create a new entry.");

        var msa = intent.Msa ?? CopyOf(cache, oldMsa);
        var entry = new AuthorLexicalEntryIntent(intent.Form, intent.FormWritingSystem, intent.MorphType.Value, "", "", msa);
        var operations = AuthorLexicalEntryComposer.BuildEntry(cache, entry, source, null, withSense: false).ToList();
        var createEntry = operations.Single(operation => operation.Kind == LexDbEntriesOperationKinds.Create);
        var createMsa = operations.Single(operation => operation.Kind == LexEntryMorphoSyntaxAnalysesOperationKinds.Create);
        var after = JsonSerializer.SerializeToElement(new
        {
            entry = createEntry.EntityId!.Value.Value,
            msa = createMsa.EntityId!.Value.Value,
            fromEntry = CanonicalId.FromGuid(from.Guid).Value,
            deleteMsa,
        });
        operations.Add(new OperationEnvelope(LexicalFormAuthoring.Normalize(source()), LexSenseMoveOperationKinds.MoveToEntry,
            target: LexicalFormAuthoring.Normalize(intent.Sense), after: after, rationale: Rationale,
            dependsOn: [new OperationDependency(createEntry.OperationId), new OperationDependency(createMsa.OperationId)]));
        return operations;
    }

    private static IReadOnlyList<OperationEnvelope> BuildToExistingEntry(
        LcmCache cache, MoveSenseToEntryIntent intent, ILexSense sense, ILexEntry from,
        CanonicalId targetEntryRaw, string? deleteMsa, Func<CanonicalId> source)
    {
        var targetEntryId = LexicalFormAuthoring.Normalize(targetEntryRaw);
        var target = LexicalFormAuthoring.Resolve<ICmObject>(cache, targetEntryId, ConstructName) as ILexEntry
            ?? throw new InvalidOperationException($"'{ConstructName}': 'targetEntry' must name an existing lexical entry.");
        if (target.Guid == from.Guid)
            throw new InvalidOperationException(
                $"'{ConstructName}': 'targetEntry' must differ from the sense's current entry " +
                $"'{CanonicalId.FromGuid(from.Guid).Value}'. Use compose-set-sense-msa to change a sense's analysis within its own entry.");
        var targetMsa = ChooseTargetAnalysis(target, targetEntryId, intent.TargetAnalysis, LexicalFormAuthoring.Normalize(intent.Sense));
        var isStemForm = target.LexemeFormOA switch
        {
            IMoStemAllomorph => true,
            IMoAffixAllomorph or IMoAffixProcess => false,
            _ => (bool?)null,
        };
        if (isStemForm is { } stem && stem != (targetMsa is IMoStemMsa))
            throw new InvalidOperationException(
                $"'{ConstructName}': target entry '{targetEntryId.Value}' has " + (stem
                    ? $"a stem form, so its senses use a stem analysis; analysis '{CanonicalId.FromGuid(targetMsa.Guid).Value}' is not one."
                    : $"an affix form, so its senses use an affix analysis; analysis '{CanonicalId.FromGuid(targetMsa.Guid).Value}' is a stem analysis."));

        var after = JsonSerializer.SerializeToElement(new
        {
            entry = targetEntryId.Value,
            msa = CanonicalId.FromGuid(targetMsa.Guid).Value,
            fromEntry = CanonicalId.FromGuid(from.Guid).Value,
            deleteMsa,
            allowExisting = true,
        });
        return [new OperationEnvelope(LexicalFormAuthoring.Normalize(source()), LexSenseMoveOperationKinds.MoveToEntry,
            target: LexicalFormAuthoring.Normalize(intent.Sense), after: after, rationale: ExistingTargetRationale)];
    }

    private static IMoMorphSynAnalysis ChooseTargetAnalysis(
        ILexEntry target, CanonicalId targetEntryId, CanonicalId? namedAnalysis, CanonicalId senseId)
    {
        var analyses = target.MorphoSyntaxAnalysesOC.ToArray();
        if (namedAnalysis is { } namedRaw)
        {
            var named = LexicalFormAuthoring.Normalize(namedRaw);
            var found = analyses.FirstOrDefault(item => item.Guid == named.ToGuid());
            if (found is not null) return found;
            throw new InvalidOperationException(
                $"'{ConstructName}': '{named.Value}' is not an analysis of target entry '{targetEntryId.Value}'." +
                (analyses.Length == 0
                    ? $" Add one with compose-add-morphosyntax-analysis on '{targetEntryId.Value}' first."
                    : $" Its analyses are {AddSenseComposer.Listing(analyses)}."));
        }
        if (analyses.Length == 1) return analyses[0];
        if (analyses.Length == 0)
            throw new InvalidOperationException(
                $"'{ConstructName}': target entry '{targetEntryId.Value}' has no analysis. " +
                $"Add one with compose-add-morphosyntax-analysis on '{targetEntryId.Value}' first.");
        throw new InvalidOperationException(
            $"'{ConstructName}': target entry '{targetEntryId.Value}' has {analyses.Length} analyses, so say which one " +
            $"the sense uses with 'targetAnalysis'. They are {AddSenseComposer.Listing(analyses)}. For example, " +
            $"{{\"sense\":\"{senseId.Value}\",\"targetEntry\":\"{targetEntryId.Value}\",\"targetAnalysis\":\"{CanonicalId.FromGuid(analyses[0].Guid).Value}\"}}.");
    }

    /// <summary>The new entry's analysis when none is given: a copy of the sense's own.</summary>
    private static LexicalEntryMsa CopyOf(LcmCache cache, IMoMorphSynAnalysis? old)
    {
        if (old is null)
            throw new InvalidOperationException(
                $"'{ConstructName}': the sense has no analysis to copy; give 'msa' with a kind and category.");
        static CanonicalId Id(ICmObject? item) => item is null ? throw new InvalidOperationException(
            $"'{ConstructName}': the sense's analysis has no category to copy; give 'msa' with a kind and category.")
            : CanonicalId.FromGuid(item.Guid);
        (LexicalEntryMsa Msa, string[] Ignored) copy = old switch
        {
            IMoStemMsa stem => (new(LexicalEntryMsaKind.Stem, Id(stem.PartOfSpeechRA),
                InflectionClass: stem.InflectionClassRA is { } cls ? CanonicalId.FromGuid(cls.Guid) : null),
                ["PartOfSpeech", "InflectionClass"]),
            IMoInflAffMsa inflectional => (new(LexicalEntryMsaKind.Inflectional, Id(inflectional.PartOfSpeechRA),
                Slots: inflectional.SlotsRC.Select(slot => CanonicalId.FromGuid(slot.Guid)).ToArray()),
                ["PartOfSpeech", "Slots"]),
            IMoDerivAffMsa derivational => (new(LexicalEntryMsaKind.Derivational, Id(derivational.FromPartOfSpeechRA),
                derivational.ToPartOfSpeechRA is { } made ? CanonicalId.FromGuid(made.Guid) : null),
                ["FromPartOfSpeech", "ToPartOfSpeech"]),
            IMoUnclassifiedAffixMsa unclassified => (new(LexicalEntryMsaKind.Unclassified, Id(unclassified.PartOfSpeechRA)),
                ["PartOfSpeech"]),
            _ => throw new InvalidOperationException(
                $"'{ConstructName}': an analysis of class {old.ClassName} cannot be copied; give 'msa' instead."),
        };
        if (LexSenseEmptiness.FirstPopulatedField(cache, old, copy.Ignored) is { } extra)
            throw new InvalidOperationException(
                $"'{ConstructName}': the sense's analysis has content in '{extra}' that a copy would drop; give 'msa' instead.");
        if (copy.Msa.Slots is { Count: 0 }) copy = (copy.Msa with { Slots = null }, copy.Ignored);
        return copy.Msa;
    }
}
