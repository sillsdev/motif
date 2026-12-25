using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>The current vernacular writing system to store in <c>LanguageProject.HomographWs</c>.</summary>
/// <param name="WritingSystem">The language tag of one of the project's current vernacular writing systems.</param>
public sealed record SetHomographWsIntent(string WritingSystem);

/// <summary>Parses the closed JSON intent for <c>compose-set-homograph-ws</c>.</summary>
public static class SetHomographWsIntentParser
{
    /// <summary>Reads <c>ws</c>; any other property or blank value is refused.</summary>
    public static SetHomographWsIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "SetHomographWs", "ws");
        return new SetHomographWsIntent(HomographWsPayload.Parse(authored));
    }
}

/// <summary>Builds one operation that sets <c>LanguageProject.HomographWs</c> and resets homograph numbers.</summary>
public static class SetHomographWsComposer
{
    private const string Rationale =
        "Authored by the SetHomographWs composer: FieldWorks computes homograph numbers from LanguageProject.HomographWs; " +
        "setting it to a current vernacular writing system and running ResetHomographs clears spurious numbers " +
        "while preserving genuine homographs.";

    /// <summary>Builds the operation, refusing any tag that is not a current vernacular writing system.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetHomographWsIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var after = JsonSerializer.SerializeToElement(new { ws = intent.WritingSystem });
        var tag = HomographWsPayload.Parse(after);
        var matched = SetHomographWsHandler.FindCurrentVernacular(cache, tag);
        var canonicalAfter = JsonSerializer.SerializeToElement(new { ws = matched.Id });
        return [new OperationEnvelope(
            operationId: CanonicalId.Mint(),
            kind: LangProjectHomographWsOperationKinds.SetHomographWs,
            target: CanonicalId.FromGuid(cache.LangProject.Guid),
            after: canonicalAfter,
            rationale: Rationale)];
    }
}
