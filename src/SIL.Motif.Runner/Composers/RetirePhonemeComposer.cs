using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Removes a phoneme that nothing uses.</summary>
/// <param name="Phoneme">The phoneme to remove.</param>
public sealed record RetirePhonemeIntent(CanonicalId Phoneme);

/// <summary>Parses the closed phoneme retire document.</summary>
public static class RetirePhonemeIntentParser
{
    /// <summary>Parses <c>{ phoneme }</c>.</summary>
    /// <exception cref="SIL.Motif.Contract.Parsing.ContractParseException">The document has unknown fields or a malformed id.</exception>
    public static RetirePhonemeIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "RetirePhoneme", "phoneme");
        return new(SoundSystemIntentParsing.Id(authored, "phoneme"));
    }
}

/// <summary>
/// Removes a phoneme, with the codes it owns, when no environment, natural class, rule or affix process uses it. An environment
/// uses it when its text writes any code of the phoneme, found by segmenting the text into codes (<see cref="PhonemeEnvironmentSegmenter"/>).
/// Otherwise nothing is removed and the message lists every user, so nothing is rewritten on the way and no meaning changes unseen.
/// </summary>
public static class RetirePhonemeComposer
{
    /// <summary>Refusal name: something still uses the phoneme.</summary>
    public const string InUse = "phoneme-retire-in-use";

    /// <summary>Composes the removal, or throws naming every user.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, RetirePhonemeIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var phoneme = ReferenceFieldLowering.Resolve<IPhPhoneme>(cache, intent.Phoneme, "RetirePhoneme");
        if (!SoundSystemAuthoring.FirstSet(cache).PhonemesOC.Contains(phoneme))
            throw new InvalidOperationException($"{EditPhonemeComposer.NotInInventory}: the phoneme is not a phoneme of the first phoneme set.");
        var users = PhonemeUsers.References(cache, phoneme).Concat(PhonemeUsers.EnvironmentStrings(cache, phoneme))
            .DistinctBy(user => (user.Kind, user.Id)).OrderBy(user => user.Kind, StringComparer.Ordinal)
            .ThenBy(user => user.Id, StringComparer.Ordinal).ToArray();
        if (users.Length > 0)
            throw new InvalidOperationException(
                $"{InUse}: phoneme {intent.Phoneme.Value} is used by {users.Length} object(s), so it is not removed. " +
                "Repoint or remove each user first, or merge the phoneme into another with compose-merge-phoneme. Users (kind, id, text):" +
                string.Concat(users.Select(user => $"{Environment.NewLine}  {user.Kind} {user.Id} {user.Text}")));
        var builder = new SoundSystemAuthoring.Builder(mintId, "Authored by the RetirePhoneme composer.");
        builder.Add(PhonemeDeleteOperationKinds.DeletePhonemes, intent.Phoneme, new { });
        return builder.Operations;
    }
}
