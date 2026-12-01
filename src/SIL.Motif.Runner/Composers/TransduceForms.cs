using System.Text;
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
/// <param name="Converter">The converter id, recorded in the Draft's provenance and shown in the report.</param>
/// <param name="Overwrite">Whether a form already stored in <paramref name="To"/> is replaced.</param>
public sealed record TransduceFormsIntent(string From, string To, string Converter, bool Overwrite);

/// <summary>What one kind of form did: written, left alone, or could not be converted.</summary>
/// <param name="Filled">Forms a write was staged for.</param>
/// <param name="Skipped">Forms left alone: already holding text and not overwritten, or already equal to the result.</param>
/// <param name="Failed">Forms with source text that the converter turned into nothing, or into text another wordform already holds.</param>
public sealed record TransduceCounts(int Filled, int Skipped, int Failed);

/// <summary>One conversion, for the first few of each kind and outcome to show.</summary>
/// <param name="Kind">lexemeForms, allomorphs, phonemeCodes or wordforms.</param>
/// <param name="Source">The text read.</param>
/// <param name="Result">The text the converter produced.</param>
/// <param name="Outcome"><c>filled</c>, <c>empty</c> (the converter produced nothing) or <c>duplicate</c> (another wordform already has, or this batch gives, that text).</param>
public sealed record TransduceExample(string Kind, string Source, string Result, string Outcome = "filled");

/// <summary>The writes a transduction stages and what it counted.</summary>
/// <param name="Operations">One write per filled form.</param>
/// <param name="Counts">Counts by kind of form, in a fixed order.</param>
/// <param name="Examples">At most <see cref="TransduceFormsComposer.ExamplesPerKind"/> of each outcome of each kind.</param>
public sealed record TransduceFormsPlan(
    IReadOnlyList<OperationEnvelope> Operations,
    IReadOnlyDictionary<string, TransduceCounts> Counts,
    IReadOnlyList<TransduceExample> Examples);

/// <summary>A writing system the transduction names is not one of the project's vernacular writing systems.</summary>
public sealed class TransduceWritingSystemException(string message) : InvalidOperationException(message);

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
        var from = VernacularWritingSystemPayload.Canonical(SoundSystemIntentParsing.Text(authored, "from"));
        var to = VernacularWritingSystemPayload.Canonical(SoundSystemIntentParsing.Text(authored, "to"));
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

    /// <summary>The most examples kept for one outcome of one kind of form.</summary>
    public const int ExamplesPerKind = 20;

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
        try { LexicalFormAuthoring.RequireWritingSystem(cache, intent.From, vernacular: true, Construct); }
        catch (InvalidOperationException failure) { throw new TransduceWritingSystemException(failure.Message); }
        if (!cache.ServiceLocator.WritingSystems.VernacularWritingSystems.Any(system => system.Id == intent.To))
            throw new TransduceWritingSystemException(
                $"'{Construct}': '{intent.To}' is not one of this project's vernacular writing systems; " +
                "add it first with compose-add-vernacular-writing-system and Apply.");
        var from = cache.WritingSystemFactory.GetWsFromStr(intent.From);
        var to = cache.WritingSystemFactory.GetWsFromStr(intent.To);
        var counts = Kinds.ToDictionary(kind => kind, _ => new int[3], StringComparer.Ordinal);
        var operations = new List<OperationEnvelope>();
        var examples = new List<TransduceExample>();
        var shown = new Dictionary<(string, string), int>();
        var wordformsByText = WordformOwners(cache, to);
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        void Show(string kind, string outcome, string source, string result)
        {
            var key = (kind, outcome);
            shown.TryGetValue(key, out var count);
            if (count >= ExamplesPerKind) return;
            shown[key] = count + 1;
            examples.Add(new(kind, source, result, outcome));
        }

        void Visit(string kind, ICmObject owner, IMultiUnicode field, string operationKind)
        {
            var source = field.get_String(from).Text;
            if (string.IsNullOrEmpty(source)) return;
            var tally = counts[kind];
            var current = field.get_String(to).Text;
            var result = convert(source);
            if (string.IsNullOrWhiteSpace(result)) { tally[2]++; Show(kind, "empty", source, ""); return; }
            // LCM holds text as NFD and the converter returns NFC, so equality is judged on NFD.
            if (string.Equals(current?.Normalize(NormalizationForm.FormD), result.Normalize(NormalizationForm.FormD), StringComparison.Ordinal) ||
                !string.IsNullOrEmpty(current) && !intent.Overwrite) { tally[1]++; return; }
            if (kind == "wordforms")
            {
                var key = result.Normalize(NormalizationForm.FormD);
                if (!claimed.Add(key) || wordformsByText.TryGetValue(key, out var holder) && holder != owner.Guid)
                {
                    tally[2]++;
                    Show(kind, "duplicate", source, result);
                    return;
                }
            }
            tally[0]++;
            operations.Add(new(CanonicalId.Mint(), operationKind, target: CanonicalId.FromGuid(owner.Guid),
                after: JsonSerializer.SerializeToElement(new { ws = intent.To, text = result })));
            Show(kind, "filled", source, result);
        }

        foreach (var form in cache.ServiceLocator.GetInstance<IMoFormRepository>().AllInstances().OrderBy(form => form.Guid))
            Visit(form.OwningFlid == LexEntryTags.kflidLexemeForm ? "lexemeForms" : "allomorphs", form, form.Form, MoFormFormOperationKinds.SetForm);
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

    /// <summary>Each wordform's text in the written writing system, as NFD, to the wordform that holds it.</summary>
    private static Dictionary<string, Guid> WordformOwners(LcmCache cache, int ws)
    {
        var owners = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var word in cache.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
            if (word.Form.get_String(ws).Text is { Length: > 0 } text)
                owners.TryAdd(text.Normalize(NormalizationForm.FormD), word.Guid);
        return owners;
    }
}
