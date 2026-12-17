using SIL.Motif.Contract.Requests;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Requests;

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open and upgrade its paired store.</param>
public sealed record OpenRequest(string FwDataPath, string ProductVersion);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="Label">The short description a person reads while reviewing the Proposal.</param>
/// <param name="RequestId">The id of the open Request this Proposal answers, from list requests; leave out when it answers none. A Request is answered when the Proposal is finalized.</param>
public sealed record NewDraftRequest(
    string FwDataPath, string ProductVersion, string DraftName, string? Label, string? RequestId = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="Target">The exact canonical identity of the existing object.</param>
/// <param name="Ws">The project writing system tag for this value.</param>
/// <param name="Text">The authored Unicode text.</param>
/// <param name="DependsOn">Explicit operation dependencies; array position implies no dependency.</param>
public sealed record AddSetGlossRequest(
    string FwDataPath,
    string ProductVersion,
    string DraftName,
    string Target,
    string Ws,
    string Text,
    IReadOnlyList<string>? DependsOn = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="Target">The exact canonical identity of the existing object.</param>
public sealed record AddDeleteLexemeFormRequest(
    string FwDataPath, string ProductVersion, string DraftName, string Target);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorLexemeFormRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <summary>Requests an empty feature structure on an existing or earlier-staged stem, inflectional affix or derivational affix MSA.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">
/// Closed <c>{msa, side?}</c> input naming the exact canonical MSA identity; <c>side</c> (<c>from</c> or <c>to</c>)
/// is required for a derivational affix and refused otherwise. Its MsFeatures, InflFeats, FromMsFeatures or
/// ToMsFeatures owning slot must be unoccupied; a present structure is refused even with no selections. Inflectional affix features
/// are word requirements. Use the returned structure identity for selections.
/// </param>
public sealed record ComposeAuthorFeatureStructureRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <summary>Requests one composing verb's intent be composed into a Draft.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="Verb">The composing verb that selects the composer, such as <c>compose-author-feature-value</c>.</param>
/// <param name="IntentJson">The closed semantic intent JSON the verb's shape allows.</param>
/// <param name="Citation">The optional source copied to every operation the composer creates.</param>
/// <param name="Autonomous">True when the Motif assistant, not a person, is composing; it decides who an Answer is recorded as.</param>
public sealed record ComposeIntentRequest(
    string FwDataPath, string ProductVersion, string DraftName, string Verb, string IntentJson,
    SIL.Motif.Contract.Model.OperationCitation? Citation = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Always)] bool Autonomous = false);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorPhonemeRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorNaturalClassRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeEditNaturalClassRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeRelinkNaturalClassRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorEnvironmentRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorPhonologicalRuleRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorMetathesisRuleRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorAffixSlotRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorPartOfSpeechRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorLexicalEntryRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorAlternateFormRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeAuthorAffixTemplateRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeEditAdhocProhibitionRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeEditAffixSlotRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeEditAffixTemplateRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeEditInflectionalAffixRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeEditAllomorphConditionRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">The closed semantic intent JSON accepted by this composer.</param>
public sealed record ComposeOrderAllomorphsRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <summary>Requests a Text with FieldWorks segmentation, wordforms and optional segment annotations in a Draft.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">
/// Closed input has title, ws, optional analysisWs and paragraphs of segments. Each segment is a legacy token array
/// or an object with text and optional freeTranslation, literalTranslation and notes. LibLCM determines boundaries;
/// annotations must align with one segment and use the analysis writing system. All authored strings use NFD.
/// </param>
public sealed record ComposeAuthorTextRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson);

/// <summary>Requests one human decision about an existing analysis or wordform, staged in a Draft.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentJson">
/// Closed <c>{decision, analysis}</c> input for approve, disapprove or unknown, or <c>{decision, wordform}</c> for
/// misspelled, naming the exact canonical identity; misspelled may add <c>intendedForm</c> (<c>form</c> and
/// <c>writingSystem</c>) and a <c>note</c>, and <c>{decision:"clear-misspelled", wordform}</c> returns the spelling to
/// undecided. <c>{decision:"add-reading", wordform, morphs}</c> stores the
/// listed morphs, each by exact form, MSA and InflType identities, as a new analysis in the unknown state.
/// Or <c>{decision, change|group, rationale?}</c> or <c>{promote:true, change|group}</c>: an Answer about a change or a signature
/// group of the Proposal's newest Trial. A Correction of a person's decision needs a <c>rationale</c>.
/// </param>
/// <param name="Autonomous">True when the Motif assistant, not a person, is answering.</param>
/// <param name="ChangesTsv">
/// Rows of <c>change|group</c>, an id, a decision (or <c>promote</c>) and an optional rationale, tab separated, one Answer each;
/// replaces <paramref name="IntentJson"/>.
/// </param>
public sealed record ComposeEditAnalysisDecisionRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentJson, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Always)] bool Autonomous = false, string? ChangesTsv = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="IntentsJson">
/// <c>{"intents":[{"verb":"compose-author-phoneme","intent":{...},"citation":{"source":"Grammar","locator":"§ 3"}}, ...]}</c>:
/// each entry names a composing verb, carries exactly the closed intent that verb's <c>--intent</c> takes, and may
/// include one citation and one <c>as</c> label beside that intent; a later entry writes <c>@label</c> for the id the
/// labelled entry created.
/// </param>
/// <param name="BaseDirectory">
/// The folder a <c>forEach</c> <c>targetsFile</c> path is read from, normally the folder of the batch file; the
/// a <c>targetsFile</c> is refused when absent, as over MCP, where callers pass <c>targets</c> inline.
/// </param>
/// <param name="ValidateOnly">
/// Compose every item against the Draft and report every refusal, but save nothing: the Draft is left as it was.
/// </param>
/// <param name="Autonomous">True when the Motif assistant, not a person, is composing; it decides who an Answer is recorded as.</param>
public sealed record ComposeBatchRequest(
    string FwDataPath, string ProductVersion, string DraftName, string IntentsJson, string? BaseDirectory = null,
    bool ValidateOnly = false, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Always)] bool Autonomous = false);

/// <param name="Verb">The composing verb whose closed intent this step carries, such as <c>compose-author-phoneme</c>.</param>
/// <param name="Intent">The closed intent JSON that verb takes.</param>
/// <param name="As">An optional label a later step may write as <c>@label</c> in place of the id this step creates.</param>
/// <param name="Cite">An optional source this step's changes were taken from.</param>
/// <param name="Guides">
/// Grammar Guide sections this step's changes rest on, each a section number or canonical id. They replace the call's default for
/// this step; an agent's step must end with at least one that resolves.
/// </param>
public sealed record ComposeStepRequest(string Verb, JsonElement Intent, string? As = null, OperationCitation? Cite = null,
    IReadOnlyList<string>? Guides = null)
{
    /// <summary>
    /// Reads the <c>guides</c> of a step or batch entry: an array of section ids. An empty array names no section, so it
    /// replaces the call's default with none.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value is not an array of non-blank strings.</exception>
    internal static IReadOnlyList<string> ParseGuides(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array ||
            value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())))
            throw new InvalidOperationException("'guides' is an array of Grammar Guide section ids, such as [\"GDR-62\",\"GDR-61\"].");
        return value.EnumerateArray().Select(item => item.GetString()!.Trim()).ToArray();
    }

    /// <summary>
    /// Reads a JSON array of steps, each <c>{"verb": "...", "intent": {...}}</c> with an optional <c>as</c> label and
    /// <c>cite</c> object, refusing any other property.
    /// </summary>
    /// <exception cref="InvalidOperationException">The text is not a well-formed array of steps.</exception>
    public static IReadOnlyList<ComposeStepRequest> ParseList(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("'steps' is an array of {\"verb\", \"intent\"} objects.");
            return document.RootElement.EnumerateArray().Select((entry, index) => Parse(entry, index)).ToArray();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("'steps' is not valid JSON: " + exception.Message, exception);
        }
    }

    private static ComposeStepRequest Parse(JsonElement entry, int index)
    {
        const string shape = "each step has 'verb' and 'intent', with optional 'as', 'cite' and 'guides'.";
        if (entry.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Step {index}: {shape}");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!names.Add(property.Name) || property.Name is not ("verb" or "intent" or "as" or "cite" or "guides"))
                throw new InvalidOperationException($"Step {index}: {shape}");
        if (!entry.TryGetProperty("verb", out var verb) || verb.ValueKind != JsonValueKind.String ||
            !entry.TryGetProperty("intent", out var intent))
            throw new InvalidOperationException($"Step {index}: {shape}");
        string? label = null;
        if (entry.TryGetProperty("as", out var labelValue))
            label = labelValue.ValueKind == JsonValueKind.String
                ? labelValue.GetString()
                : throw new InvalidOperationException($"Step {index}: 'as' must be a string label.");
        OperationCitation? cite;
        try
        {
            cite = entry.TryGetProperty("cite", out var citeValue) ? OperationCitation.Parse(citeValue) : null;
        }
        catch (ContractParseException exception)
        {
            throw new InvalidOperationException($"Step {index}: {exception.Message}", exception);
        }
        IReadOnlyList<string>? guides = null;
        if (entry.TryGetProperty("guides", out var guidesValue))
        {
            try
            {
                guides = ParseGuides(guidesValue);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException($"Step {index}: {exception.Message}", exception);
            }
        }
        return new ComposeStepRequest(verb.GetString()!, intent.Clone(), label, cite, guides);
    }
}

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="Proposal">The name of the Draft being authored.</param>
/// <param name="Steps">
/// The composing steps, each a composer's verb and closed intent with an optional label and citation. A later step
/// sees the project as the earlier ones left it. One step and many are the same call.
/// </param>
/// <param name="Remove">
/// Operation ids to remove from the Draft first. An operation another operation depends on is refused rather
/// than forced, and the removal and every step are saved together or not at all.
/// </param>
/// <param name="Autonomous">True when the Motif assistant, not a person, is composing; it decides who an Answer is recorded as.</param>
public sealed record ComposeRequest(
    string FwDataPath,
    string ProductVersion,
    string Proposal,
    IReadOnlyList<ComposeStepRequest> Steps,
    IReadOnlyList<string>? Remove = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Always)] bool Autonomous = false);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="Target">The exact canonical identity of the existing object.</param>
/// <param name="Ws">The project writing system tag for this value.</param>
/// <param name="Text">The authored Unicode text.</param>
/// <param name="CorpusId">The explicitly authored corpus id value.</param>
/// <param name="DocumentId">The explicitly authored document id value.</param>
public sealed record PromoteGlossRequest(
    string FwDataPath,
    string ProductVersion,
    string DraftName,
    string Target,
    string Ws,
    string Text,
    string CorpusId,
    string? DocumentId = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="Text">The authored Unicode text.</param>
public sealed record LabelRequest(string FwDataPath, string ProductVersion, string DraftName, string Text);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of the Proposal, Draft or finalized, whose Rationale is written.</param>
/// <param name="Text">The Rationale in Markdown: what the Proposal changes and why.</param>
/// <param name="AuthorLabel">What an agent calls itself, kept as typed with the revision; null when a person writes.</param>
/// <param name="PersonName">The person the revision is by or for; null when unknown.</param>
/// <param name="ExpectedRationale">
/// The Rationale the writer's edit began from; when given, the write is refused if the stored one is no longer it.
/// </param>
public sealed record SetRationaleRequest(
    string FwDataPath, string ProductVersion, string ProposalId, string Text, string? AuthorLabel = null,
    string? PersonName = null, string? ExpectedRationale = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of the Proposal whose kept Rationale versions are read.</param>
public sealed record RationaleRevisionsRequest(string FwDataPath, string ProductVersion, string ProposalId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of the Proposal the Comment is on.</param>
/// <param name="Text">The Comment in Markdown.</param>
/// <param name="PersonName">The person the Comment is by or for; empty when unknown.</param>
/// <param name="AuthorLabel">What an agent calls itself, kept as typed; null when the person writes.</param>
public sealed record AddCommentRequest(
    string FwDataPath, string ProductVersion, string ProposalId, string Text, string PersonName,
    string? AuthorLabel = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of the Proposal the Comment is on.</param>
/// <param name="CommentId">The number of the Comment, whoever wrote it.</param>
/// <param name="Text">The new Markdown text; the Comment then shows that it was edited.</param>
public sealed record EditCommentRequest(
    string FwDataPath, string ProductVersion, string ProposalId, long CommentId, string Text);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of the Proposal the Comment is on.</param>
/// <param name="CommentId">The number of the Comment, whoever wrote it.</param>
public sealed record DeleteCommentRequest(string FwDataPath, string ProductVersion, string ProposalId, long CommentId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of the Proposal the picture is for.</param>
/// <param name="Bytes">A WebP, PNG, JPEG, GIF or BMP picture of at most <see cref="PictureScaler.MaxSourceBytes"/> bytes; it is turned upright, scaled to at most <see cref="ProposalPictures.MaxSide"/> pixels on a side and stored as a metadata-free WebP of at most <see cref="ProposalPictures.MaxBytes"/> bytes.</param>
/// <param name="CommentId">The Comment to attach it to; null attaches it to the Proposal.</param>
/// <param name="Caption">An optional one-line caption of at most <see cref="ProposalPictures.MaxCaptionLength"/> characters.</param>
public sealed record AddPictureRequest(
    string FwDataPath, string ProductVersion, string ProposalId, byte[] Bytes, long? CommentId = null,
    string? Caption = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of the Proposal the picture is on.</param>
/// <param name="PictureId">The number of the picture.</param>
public sealed record RemovePictureRequest(string FwDataPath, string ProductVersion, string ProposalId, long PictureId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The full id of the Proposal whose pictures are listed.</param>
/// <param name="PictureId">The picture whose bytes are returned as well; null lists the pictures only.</param>
public sealed record ShowPicturesRequest(
    string FwDataPath, string ProductVersion, string ProposalId, long? PictureId = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="ExpectedRevision">The required Draft revision for this write.</param>
/// <param name="ThenMove">A status move made in the same transaction; if it is refused the Draft stays a Draft.</param>
public sealed record FinalizeRequest(
    string FwDataPath, string ProductVersion, string DraftName, string? ExpectedRevision = null,
    FinalizeMove? ThenMove = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="ExpectedRevision">The Draft revision the caller read, or null to discard whatever it holds.</param>
public sealed record DiscardDraftRequest(string FwDataPath, string ProductVersion, string DraftName,
    string? ExpectedRevision = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
public sealed record ReopenRequest(string FwDataPath, string ProductVersion, string DraftName, string ProposalId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="SourceProposalId">The explicitly authored source proposal id value.</param>
/// <param name="NewDraftName">The explicitly authored new draft name value.</param>
public sealed record DuplicateRequest(
    string FwDataPath, string ProductVersion, string SourceProposalId, string NewDraftName);

/// <summary>One group <see cref="SplitRequest"/> sends its share of the source Proposal's operations to.</summary>
public sealed record SplitGroup(string DraftName, IReadOnlyList<string> OperationIds);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="DraftName">The name of the Draft being authored.</param>
/// <param name="OperationIds">The exact operation identities to remove from the Draft.</param>
/// <param name="Force">Whether to override the requested command constraint.</param>
public sealed record RemoveOperationsRequest(
    string FwDataPath,
    string ProductVersion,
    string DraftName,
    IReadOnlyList<string> OperationIds,
    bool Force);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="SourceProposalId">The explicitly authored source proposal id value.</param>
/// <param name="Groups">The explicitly authored groups value.</param>
/// <param name="Force">Whether to override the requested command constraint.</param>
public sealed record SplitRequest(
    string FwDataPath,
    string ProductVersion,
    string SourceProposalId,
    IReadOnlyList<SplitGroup> Groups,
    bool Force);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
public sealed record DeferRequest(string FwDataPath, string ProductVersion, string ProposalId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The Deferred Proposal to bring back to Waiting (stored <c>proposed</c>).</param>
public sealed record UndeferRequest(string FwDataPath, string ProductVersion, string ProposalId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
public sealed record RejectRequest(string FwDataPath, string ProductVersion, string ProposalId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
/// <param name="SupersededByProposalId">The explicitly authored superseded by proposal id value.</param>
public sealed record SupersedeRequest(
    string FwDataPath, string ProductVersion, string ProposalId, string SupersededByProposalId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="All">Whether closed Proposals (applied, declined, superseded, withdrawn) are listed too.</param>
/// <param name="Status">Lists only Proposals in this stored status, open or closed.</param>
public sealed record ListProposalsRequest(string FwDataPath, string ProductVersion, bool All = false,
    string? Status = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">A Draft name or the exact canonical identity of a Draft or finalized Proposal.</param>
/// <param name="WithCurrent">Also reads, from the saved project, the value each change's field holds now, with no Trial.</param>
/// <param name="Records">Lists a record import's files, one row each, instead of its operations.</param>
/// <param name="Select">Projects the Proposal instead of showing it; <c>intents</c> is its intents as <c>compose-batch</c> input.</param>
/// <param name="OutPath">With <c>intents</c>, the file the intents are written to; the answer is a receipt.</param>
/// <param name="Force">Replaces an existing <paramref name="OutPath"/>.</param>
public sealed record ShowProposalRequest(string FwDataPath, string ProductVersion, string ProposalId, bool WithCurrent = false,
    ShowRecordGrouping? Records = null, string? Select = null, string? OutPath = null, bool Force = false);

/// <summary>Asks <c>show</c> to list the record files of a record import instead of the operations.</summary>
/// <param name="Sort"><c>path</c> (the manifest order), <c>kind</c> or <c>batch-edges</c>.</param>
/// <param name="RefusedOnly">Whether to list only the files the import refused.</param>
public sealed record ShowRecordGrouping(string Sort = "path", bool RefusedOnly = false);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
/// <param name="Force">Whether to override the requested command constraint.</param>
/// <param name="Actor">Who applies; an agent is held to the agent-only rules.</param>
/// <param name="Attribution">The message and note choice; <see langword="null"/> is no message.</param>
/// <param name="NoBackground">True applies in the foreground only: no Source index job is queued, so nothing commits after the command returns; the Source index reads as pending until a later default-mode command refreshes it.</param>
/// <param name="LockWait">How long Apply waits for another Apply to release the project; <see langword="null"/> does not wait.</param>
public sealed record ApplyRequest(
    string FwDataPath, string ProductVersion, string ProposalId, [property: JsonIgnore(Condition = JsonIgnoreCondition.Always)] Actor Actor, bool Force = false,
    ApplyAttribution? Attribution = null, bool NoBackground = false,
    TimeSpan? LockWait = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="ProposalId">The exact canonical Proposal identity.</param>
public sealed record PreflightRequest(string FwDataPath, string ProductVersion, string ProposalId);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="Limit">The most entries one page holds, 1 to 200; with none, as many as fit the read budget.</param>
/// <param name="Cursor">The nextCursor of the page before.</param>
/// <param name="Out">A file to write every entry to, or the page when limit or cursor is given; the answer carries its receipt.</param>
/// <param name="Force">Whether out may replace an existing file.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor.</param>
public sealed record LogRequest(string FwDataPath, int? Limit = null, string? Cursor = null, string? Out = null, bool Force = false,
    [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="UncitedOnly">List only the Applied operations that cite no source.</param>
/// <param name="Limit">The most rows one page holds, 1 to 200; with none, as many as fit the read budget.</param>
/// <param name="Cursor">The nextCursor of the page before.</param>
/// <param name="Out">A file to write every row to, or the page when limit or cursor is given; the answer carries its receipt.</param>
/// <param name="Force">Whether out may replace an existing file.</param>
/// <param name="NextStep">Builds the command that reads the page after this one from its cursor.</param>
public sealed record CitationsRequest(string FwDataPath, string ProductVersion, bool UncitedOnly = false, int? Limit = null,
    string? Cursor = null, string? Out = null, bool Force = false,
    [property: System.Text.Json.Serialization.JsonIgnore] Func<string, string>? NextStep = null);

/// <summary>Authors a new inflection feature in a Draft through its closed intent.</summary>
/// <param name="FwDataPath">The saved project this Draft belongs to.</param>
/// <param name="ProductVersion">The Motif version opening the paired store.</param>
/// <param name="DraftName">The Draft to append the authored operations to.</param>
/// <param name="IntentJson">The closed inflection feature input, resolved against the prepared Draft.</param>
public sealed record ComposeAuthorInflectionFeatureRequest(string FwDataPath, string ProductVersion,
    string DraftName, string IntentJson);

/// <summary>Authors a new inflection class in a Draft through its closed intent.</summary>
/// <param name="FwDataPath">The saved project this Draft belongs to.</param>
/// <param name="ProductVersion">The Motif version opening the paired store.</param>
/// <param name="DraftName">The Draft to append the authored operations to.</param>
/// <param name="IntentJson">The closed inflection class input, resolved against the prepared Draft.</param>
public sealed record ComposeAuthorInflectionClassRequest(string FwDataPath, string ProductVersion,
    string DraftName, string IntentJson);

/// <summary>Authors a new stem name in a Draft through its closed intent.</summary>
/// <param name="FwDataPath">The saved project this Draft belongs to.</param>
/// <param name="ProductVersion">The Motif version opening the paired store.</param>
/// <param name="DraftName">The Draft to append the authored operations to.</param>
/// <param name="IntentJson">The closed stem name input, resolved against the prepared Draft.</param>
public sealed record ComposeAuthorStemNameRequest(string FwDataPath, string ProductVersion,
    string DraftName, string IntentJson);

/// <summary>Reads the decision evidence staged for one wordform or analysis.</summary>
/// <param name="FwDataPath">The FieldWorks project.</param>
/// <param name="ProductVersion">The running product version.</param>
/// <param name="Subject">The wordform or analysis identity.</param>
/// <param name="Limit">The most records to return, from 1 to 200. Leave it out and the page fills the 8 KB read budget and names the total.</param>
/// <param name="Cursor">The previous page's nextCursor, or null for the first page.</param>
public sealed record EvidenceShowRequest(string FwDataPath, string ProductVersion, string Subject, int? Limit = null, string? Cursor = null);

/// <summary>Lists decision evidence, counts first and then one page.</summary>
/// <param name="FwDataPath">The FieldWorks project.</param>
/// <param name="ProductVersion">The running product version.</param>
/// <param name="Tier">Only records of this tier, when given.</param>
/// <param name="Cursor">Opaque cursor from a previous response's nextCursor; omit for the first page.</param>
/// <param name="Limit">The page size, from 1 to 500. Leave it out and the page fills the read budget and names the total.</param>
public sealed record EvidenceListRequest(
    string FwDataPath, string ProductVersion, string? Tier = null, string? Cursor = null, int? Limit = null)
{
    /// <summary>The rows to skip that <see cref="Cursor"/> names, or -1 when it is not a cursor this API issued. A method, so it is not a schema property.</summary>
    public int CursorOffset() => SIL.Motif.Contract.Responses.ResultPaging.OffsetOrInvalid(Cursor);
}

/// <summary>Reads one bounded page of every decision evidence record, for export.</summary>
/// <param name="FwDataPath">The FieldWorks project.</param>
/// <param name="ProductVersion">The running product version.</param>
/// <param name="Tier">Only records of this tier, when given.</param>
/// <param name="Cursor">The <c>nextCursor</c> of the previous page; omit for the first page.</param>
/// <param name="Limit">The most records in the page, 1 to 500.</param>
public sealed record EvidenceExportRequest(
    string FwDataPath, string ProductVersion, string? Tier = null, string? Cursor = null, int Limit = 500);

/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store.</param>
/// <param name="NamePrefix">When set, only Drafts whose name starts with it are considered.</param>
public sealed record DiscardEmptyDraftsRequest(string FwDataPath, string ProductVersion, string? NamePrefix = null);

/// <summary>Requests a person's paragraph edit of one rich-text field be staged in the pending-changes Draft.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="Target">The canonical id of the object that owns the field.</param>
/// <param name="Paragraphs">The field and its paragraphs' new state, with the text the edit began from.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store; the current one when null.</param>
public sealed record StageTextParagraphsRequest(
    string FwDataPath, string Target, SIL.Motif.Runner.Operations.TextParagraphsPayload Paragraphs,
    string? ProductVersion = null);

/// <summary>Requests the pending-changes Draft's edit of one rich-text field: taken out, or read.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="Target">The canonical id of the object that owns the field.</param>
/// <param name="Field">The field, as <c>Class.Field</c>.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store; the current one when null.</param>
public sealed record TextParagraphsFieldRequest(string FwDataPath, string Target, string Field, string? ProductVersion = null);

/// <summary>Requests a person's edit of one String field, or one writing system of a MultiString field, be staged.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="Target">The canonical id of the object that owns the field.</param>
/// <param name="RichString">The field, its writing system, its new runs and the text the edit began from.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store; the current one when null.</param>
public sealed record StageTextRichStringRequest(
    string FwDataPath, string Target, SIL.Motif.Runner.Operations.TextRichStringPayload RichString, string? ProductVersion = null);

/// <summary>Requests the pending-changes Draft's edit of one String field or MultiString alternative: taken out, or read.</summary>
/// <param name="FwDataPath">The saved FieldWorks project path supplied by the caller.</param>
/// <param name="Target">The canonical id of the object that owns the field.</param>
/// <param name="Field">The field, as <c>Class.Field</c>.</param>
/// <param name="Ws">The alternative's writing system for a MultiString field; null for a String field.</param>
/// <param name="ProductVersion">The Motif product version used to open its paired store; the current one when null.</param>
public sealed record TextRichStringFieldRequest(string FwDataPath, string Target, string Field, string? Ws, string? ProductVersion = null);
