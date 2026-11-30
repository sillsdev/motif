using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Fills one writing system's forms from another's through a script converter, as Bulk Edit, Transduce does.</summary>
/// <param name="From">The language tag read.</param>
/// <param name="To">The language tag written.</param>
/// <param name="Converter">The converter id, kept in the rationale so the Draft says how the forms were made.</param>
/// <param name="Overwrite">Whether a form already stored in <paramref name="To"/> is replaced.</param>
public sealed record TransduceFormsIntent(string From, string To, string Converter, bool Overwrite);

/// <summary>What one kind of form did: written, left alone, or could not be converted.</summary>
/// <param name="Filled">Forms a write was staged for.</param>
/// <param name="Skipped">Forms left alone: already holding text and not overwritten, or already equal to the result.</param>
/// <param name="Failed">Forms with source text that the converter turned into nothing.</param>
public sealed record TransduceCounts(int Filled, int Skipped, int Failed);

/// <summary>One staged conversion, for the first few to show.</summary>
/// <param name="Kind">lexemeForms, allomorphs, phonemeCodes or wordforms.</param>
/// <param name="Source">The text read.</param>
/// <param name="Result">The text to write.</param>
public sealed record TransduceExample(string Kind, string Source, string Result);

/// <summary>The writes a transduction stages and what it counted.</summary>
/// <param name="Operations">One write per filled form.</param>
/// <param name="Counts">Counts by kind of form, in a fixed order.</param>
/// <param name="Examples">The first conversions staged.</param>
public sealed record TransduceFormsPlan(
    IReadOnlyList<OperationEnvelope> Operations,
    IReadOnlyDictionary<string, TransduceCounts> Counts,
    IReadOnlyList<TransduceExample> Examples);

/// <summary>Parses the closed JSON intent of the transduce composer.</summary>
public static class TransduceFormsIntentParser
{
    private const string Construct = "TransduceForms";

    /// <summary>Reads <c>from</c>, <c>to</c>, <c>converter</c> and the optional <c>overwrite</c>.</summary>
    public static TransduceFormsIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, Construct, "from", "to", "converter", "overwrite");
        var overwrite = false;
        if (authored.TryGetProperty("overwrite", out var flag))
            overwrite = flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean()
                : throw new ContractParseException($"'{Construct}': 'overwrite' must be a Boolean.");
        var from = SoundSystemIntentParsing.Text(authored, "from");
        var to = SoundSystemIntentParsing.Text(authored, "to");
        if (string.Equals(from, to, StringComparison.Ordinal))
            throw new ContractParseException($"'{Construct}': 'from' and 'to' must be different writing systems.");
        return new(from, to, SoundSystemIntentParsing.Text(authored, "converter"), overwrite);
    }
}

/// <summary>
/// Plans the writes that fill the <c>to</c> writing system of every lexeme form, allomorph, phoneme code and wordform
/// from its <c>from</c> form. FieldWorks converts once and stores the result; the parser never converts, so nothing
/// here is read at parse time (ADR 0037). The converter is a function so this layer needs no ICU.
/// </summary>
public static class TransduceFormsComposer
{
    private const string Construct = "TransduceForms";
    private const int ExampleLimit = 5;

    /// <summary>The kinds counted, in the order reported.</summary>
    public static IReadOnlyList<string> Kinds { get; } = ["lexemeForms", "allomorphs", "phonemeCodes", "wordforms"];

    /// <summary>Builds the writes, refusing a writing system the project lacks.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, TransduceFormsIntent intent, Func<string, string> convert) =>
        Plan(cache, intent, convert).Operations;

    /// <summary>Plans the writes and counts without changing the project.</summary>
    public static TransduceFormsPlan Plan(LcmCache cache, TransduceFormsIntent intent, Func<string, string> convert)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(convert);
        LexicalFormAuthoring.RequireWritingSystem(cache, intent.From, vernacular: true, Construct);
        if (!cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Any(system => system.Id == intent.To))
            throw new InvalidOperationException(
                $"'{Construct}': '{intent.To}' is not one of this project's vernacular writing systems; " +
                "add it first with compose-add-vernacular-writing-system and Apply.");
        var from = cache.WritingSystemFactory.GetWsFromStr(intent.From);
        var to = cache.WritingSystemFactory.GetWsFromStr(intent.To);
        var rationale = $"Authored by the TransduceForms composer: '{intent.To}' filled from '{intent.From}' with {intent.Converter}, stored once as FieldWorks' Bulk Edit, Transduce does (ADR 0037).";
        var counts = Kinds.ToDictionary(kind => kind, _ => new int[3], StringComparer.Ordinal);
        var operations = new List<OperationEnvelope>();
        var examples = new List<TransduceExample>();

        void Visit(string kind, ICmObject owner, IMultiUnicode field, string operationKind)
        {
            var source = field.get_String(from).Text;
            if (string.IsNullOrEmpty(source)) return;
            var tally = counts[kind];
            var current = field.get_String(to).Text;
            var result = convert(source);
            if (string.IsNullOrWhiteSpace(result)) { tally[2]++; return; }
            if (string.Equals(current, result, StringComparison.Ordinal) ||
                !string.IsNullOrEmpty(current) && !intent.Overwrite) { tally[1]++; return; }
            tally[0]++;
            operations.Add(new(CanonicalId.Mint(), operationKind, target: CanonicalId.FromGuid(owner.Guid),
                after: JsonSerializer.SerializeToElement(new { ws = intent.To, text = result }), rationale: rationale));
            if (examples.Count < ExampleLimit) examples.Add(new(kind, source, result));
        }

        foreach (var form in cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances().OrderBy(form => form.Guid))
            Visit(form.Owner is ILexEntry ? "lexemeForms" : "allomorphs", form, form.Form, MoFormFormOperationKinds.SetForm);
        var phonology = cache.LangProject.PhonologicalDataOA;
        foreach (var code in phonology?.PhonemeSetsOS.SelectMany(set => set.PhonemesOC).SelectMany(phoneme => phoneme.CodesOS)
                              .OrderBy(code => code.Guid) ?? Enumerable.Empty<IPhCode>())
            Visit("phonemeCodes", code, code.Representation, PhCodeRepresentationOperationKinds.SetRepresentation);
        foreach (var wordform in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances().OrderBy(word => word.Guid))
            Visit("wordforms", wordform, wordform.Form, WfiWordformFormOperationKinds.SetForm);

        return new(operations,
            counts.ToDictionary(pair => pair.Key, pair => new TransduceCounts(pair.Value[0], pair.Value[1], pair.Value[2]),
                StringComparer.Ordinal),
            examples);
    }
}
