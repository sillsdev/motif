using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Stores one wordform the corpus uses, exactly as FieldWorks does when a word is first parsed in a text:
/// find the wordform with this form in this writing system, and create it only when none exists
/// (<c>IWfiWordformRepository.TryGetObject</c>, the lookup <c>ParagraphParser</c> and <c>WfiWordformServices</c> make).
/// FieldWorks path: Texts &amp; Words, Analyses, a word typed or parsed in a text gets its wordform.
/// </summary>
/// <param name="Form">The surface form, in NFD, one word without spaces.</param>
/// <param name="WritingSystem">The BCP 47 tag of the writing system the form is in.</param>
public sealed record AuthorWordformIntent(string Form, string WritingSystem);

/// <summary>Parses <c>{ "form": "...", "writingSystem": "tag" }</c>, closed to any other or repeated property.</summary>
public static class AuthorWordformIntentParser
{
    private const string ConstructName = "AuthorWordform";

    /// <summary>Reads the form and writing system; the form must already be NFD.</summary>
    public static AuthorWordformIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "form", "writingSystem");
        var form = SoundSystemIntentParsing.Text(authored, "form");
        if (form != form.Trim() || form.Any(char.IsWhiteSpace) || !form.IsNormalized(NormalizationForm.FormD))
            throw new ContractParseException($"'{ConstructName}': 'form' must be one NFD word without spaces.");
        return new(form, SoundSystemIntentParsing.Text(authored, "writingSystem"));
    }
}

/// <summary>Lowers <see cref="AuthorWordformIntent"/> to a creation keyed by form and writing system alone.</summary>
public static class AuthorWordformComposer
{
    private const string ConstructName = "AuthorWordform";
    private const string Rationale = "Authored by the AuthorWordform composer.";

    /// <summary>
    /// The identity of the wordform this form and writing system name. It is derived from them and from nothing
    /// else, so composing the same intent on a scratch copy and on the live project gives the same operation.
    /// </summary>
    public static CanonicalId IdentityOf(string writingSystemTag, string form) => Derive("wordform", writingSystemTag, form);

    /// <summary>The operation id of the creation, derived from the wordform's identity.</summary>
    public static CanonicalId OperationIdOf(CanonicalId wordform) => Derive("create-operation", wordform.Value, "");

    /// <summary>Returns the creation, or nothing when the project already holds the wordform.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, AuthorWordformIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        if (!cache.ServiceLocator.WritingSystemManager.TryGet(intent.WritingSystem, out var writingSystem))
            throw new InvalidOperationException($"'{ConstructName}': writing system '{intent.WritingSystem}' is not known to this project.");
        var vernacular = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Select(system => system.Id).ToArray();
        if (!vernacular.Contains(writingSystem.Id, StringComparer.Ordinal))
            throw new InvalidOperationException($"'{ConstructName}': '{intent.WritingSystem}' is not a vernacular writing system of this project; " +
                $"FieldWorks wordforms are vernacular. The vernacular writing systems are {string.Join(", ", vernacular)}.");
        var form = TsStringUtils.MakeString(intent.Form, writingSystem.Handle);
        if (cache.ServiceLocator.GetInstance<IWfiWordformRepository>().TryGetObject(form, out _)) return [];
        var id = IdentityOf(writingSystem.Id, intent.Form);
        if (cache.ServiceLocator.GetInstance<ICmObjectRepository>().IsValidObjectId(id.ToGuid()))
            throw new InvalidOperationException($"'{ConstructName}': the identity for this form is already held by a wordform whose form was changed; " +
                "restore or rename that wordform first.");
        return
        [
            new OperationEnvelope(OperationIdOf(id), LangProjectWordformsOperationKinds.Create, id,
                CanonicalId.FromGuid(cache.LangProject.Guid),
                JsonSerializer.SerializeToElement(new { ws = writingSystem.Id, text = intent.Form }), rationale: Rationale),
        ];
    }

    private static CanonicalId Derive(string role, string first, string second)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"motif/{role}\n{first}\n{second}"));
        var bytes = hash[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return CanonicalId.FromGuid(new Guid(bytes));
    }
}
