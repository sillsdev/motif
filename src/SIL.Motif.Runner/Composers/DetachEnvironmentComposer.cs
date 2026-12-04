using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Takes one phonological environment off everything that holds it, and optionally deletes it. FieldWorks path: for each stem or
/// affix allomorph, Lexicon Edit, the allomorph's Environments (<c>PhoneEnv</c>) and Position fields, remove the environment; then
/// Grammar, Phonology, Environments, Delete.
/// </summary>
/// <param name="Environment">Canonical id of the environment.</param>
/// <param name="ExpectedText">The environment's current string such as <c>/ ் _</c>, or its name; a stale-edit guard.</param>
/// <param name="DeleteEnvironment">Also delete the environment, after every reference to it is gone.</param>
public sealed record DetachEnvironmentIntent(CanonicalId Environment, string ExpectedText, bool DeleteEnvironment = false);

/// <summary>Parses the closed environment detach document.</summary>
public static class DetachEnvironmentIntentParser
{
    /// <summary>Parses <c>{ environment, expectedText, deleteEnvironment? }</c>.</summary>
    /// <exception cref="SIL.Motif.Contract.Parsing.ContractParseException">The document has unknown fields or malformed values.</exception>
    public static DetachEnvironmentIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DetachEnvironment", "environment", "expectedText", "deleteEnvironment");
        var delete = false;
        if (authored.TryGetProperty("deleteEnvironment", out var flag))
            delete = flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean()
                : throw new SIL.Motif.Contract.Parsing.ContractParseException("'DetachEnvironment': 'deleteEnvironment' must be a Boolean.");
        return new(SoundSystemIntentParsing.Id(authored, "environment"), SoundSystemIntentParsing.Text(authored, "expectedText"), delete);
    }
}

/// <summary>
/// Stages one reference removal for every use of the environment. LibLCM holds an environment reference in exactly three fields:
/// <c>MoStemAllomorph.PhoneEnv</c>, <c>MoAffixAllomorph.PhoneEnv</c> and <c>MoAffixAllomorph.Position</c>; a rule holds contexts it owns,
/// never an environment. Any other holder fails the whole detach and is listed, so nothing is staged for part of the users.
/// Each refusal begins with a stable name.
/// </summary>
public static class DetachEnvironmentComposer
{
    private const string Rationale = "Authored by the DetachEnvironment composer.";

    /// <summary>Refusal name: the target is not an environment of the phonological data.</summary>
    public const string NotFound = "environment-detach-not-found";

    /// <summary>Refusal name: the environment no longer carries the expected string or name.</summary>
    public const string Stale = "environment-detach-stale";

    /// <summary>Refusal name: nothing holds the environment and the intent does not ask to delete it.</summary>
    public const string Unused = "environment-detach-unused";

    /// <summary>Refusal name: a holder of the environment is of a kind this operation cannot detach.</summary>
    public const string Unsupported = "environment-detach-unsupported";

    /// <summary>
    /// Kind of the warning entry listed for an allomorph the detach leaves with no environment; such an allomorph matches in every
    /// environment. The detach still goes ahead; the entry is data in the Draft's related objects, not a refusal.
    /// </summary>
    public const string MatchesEverywhereKind = "warning-matches-everywhere";

    /// <summary>Returns a removal per holder, then the deletion when asked, or throws a refusal that begins with its stable name.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, DetachEnvironmentIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var environment = Resolve(cache, intent);
        var users = UnusedObjects.Referrers(environment);
        var unsupported = users.Where(user => user is not (IMoStemAllomorph or IMoAffixAllomorph)).ToArray();
        if (unsupported.Length > 0)
            throw new InvalidOperationException(
                $"{Unsupported}: {unsupported.Length} holder(s) of environment {intent.Environment.Value} cannot be detached here, so nothing is staged. " +
                "Next: edit or delete each, then run compose-detach-environment again. Holders (kind, id, description):" +
                string.Concat(unsupported.Select(user =>
                    $"{System.Environment.NewLine}  {user.ClassName} {SoundSystemAuthoring.Id(user).Value} {UnusedObjects.Describe(user)}")));
        if (users.Count == 0 && !intent.DeleteEnvironment)
            throw new InvalidOperationException(
                $"{Unused}: nothing holds environment {intent.Environment.Value}. Next: pass deleteEnvironment to delete it, or use compose-delete-environment.");

        var builder = new SoundSystemAuthoring.Builder(mintId, Rationale);
        var staged = new List<OperationEnvelope>();
        foreach (var user in users.OrderBy(item => item.Guid))
        {
            var id = SoundSystemAuthoring.Id(user);
            var (phoneEnv, position) = Held(user, environment);
            if (phoneEnv)
                staged.Add(builder.Add(user is IMoStemAllomorph
                    ? MoStemAllomorphPhoneEnvOperationKinds.RemoveRefPhoneEnv : MoAffixAllomorphPhoneEnvOperationKinds.RemoveRefPhoneEnv,
                    id, new { member = intent.Environment.Value }));
            if (position)
                staged.Add(builder.Add(MoAffixAllomorphPositionOperationKinds.RemoveRefPosition, id, new { member = intent.Environment.Value }));
        }
        if (intent.DeleteEnvironment)
            builder.Add(UnusedObjectDeleteOperationKinds.DeleteEnvironment, intent.Environment, new { }, requires: staged);
        return builder.Operations;
    }

    /// <summary>Lists each holder with the field it holds the environment in and whether it keeps another environment.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache, DetachEnvironmentIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var environment = Resolve(cache, intent);
        var users = UnusedObjects.Referrers(environment);
        var listing = users.Select(user =>
        {
            var (phoneEnv, position) = Held(user, environment);
            var fields = string.Join(" and ", new[] { phoneEnv ? "phoneEnv" : null, position ? "position" : null }.OfType<string>());
            var remaining = Remaining(user, environment);
            var note = fields.Length == 0 ? "held in a field detach cannot edit"
                : remaining == 0 ? $"leaves {fields}; no environment is left on it" : $"leaves {fields}; {remaining} other environment(s) stay";
            return new ComposedRelatedObject(user.ClassName, SoundSystemAuthoring.Id(user).Value, $"{UnusedObjects.Describe(user)}: {note}");
        });
        var warnings = users.Where(user => Remaining(user, environment) == 0).Select(user => new ComposedRelatedObject(
            MatchesEverywhereKind, SoundSystemAuthoring.Id(user).Value,
            $"{UnusedObjects.Describe(user)}: no environment is left, so it matches in every environment"));
        return listing.Concat(warnings).ToArray();
    }

    private static int Remaining(ICmObject user, IPhEnvironment environment) => user switch
    {
        IMoStemAllomorph stem => stem.PhoneEnvRC.Count(item => item != environment),
        IMoAffixAllomorph affix => affix.PhoneEnvRC.Count(item => item != environment) + affix.PositionRS.Count(item => item != environment),
        _ => -1,
    };

    private static (bool PhoneEnv, bool Position) Held(ICmObject user, IPhEnvironment environment) => user switch
    {
        IMoStemAllomorph stem => (stem.PhoneEnvRC.Contains(environment), false),
        IMoAffixAllomorph affix => (affix.PhoneEnvRC.Contains(environment), affix.PositionRS.Contains(environment)),
        _ => (false, false),
    };

    private static string Nfc(string? text) => (text ?? string.Empty).Normalize(NormalizationForm.FormC);

    private static IPhEnvironment Resolve(LcmCache cache, DetachEnvironmentIntent intent)
    {
        if (!cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(intent.Environment.ToGuid(), out var found) ||
            found is not IPhEnvironment environment || environment.Owner is not IPhPhonData)
            throw new InvalidOperationException($"{NotFound}: '{intent.Environment.Value}' is not an environment of the phonological data. " +
                "Next: run motif query objects --where \"class is environment\" to list the environments and their ids.");
        var texts = environment.Name.AvailableWritingSystemIds.Select(ws => environment.Name.get_String(ws)?.Text)
            .Append(environment.StringRepresentation?.Text).Where(text => !string.IsNullOrEmpty(text)).Select(Nfc).ToArray();
        if (!texts.Contains(Nfc(intent.ExpectedText), StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"{Stale}: environment '{intent.Environment.Value}' has {(texts.Length == 0 ? "no name or string" : string.Join(" / ", texts.Select(t => $"'{t}'")))}, not '{intent.ExpectedText}'. " +
                "Next: run motif query objects --where \"class is environment\" and copy the current string into expectedText.");
        return environment;
    }
}
