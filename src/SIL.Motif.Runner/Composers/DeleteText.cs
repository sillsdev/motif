using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Names the Text to delete and a title it has, so an id copied from the wrong line deletes nothing.</summary>
public sealed record DeleteTextIntent(CanonicalId Text, string ExpectedTitle);

/// <summary>Reads a <see cref="DeleteTextIntent"/> and lowers it to its one operation.</summary>
public static class DeleteTextComposer
{
    private const string Construct = "DeleteText";

    /// <summary>Reads the closed intent.</summary>
    public static DeleteTextIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, Construct, "text", "expectedTitle");
        return new(SoundSystemIntentParsing.Id(authored, "text"), SoundSystemIntentParsing.Text(authored, "expectedTitle"));
    }

    /// <summary>The operation that deletes the named Text.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, DeleteTextIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var text = ReferenceFieldLowering.Resolve<IText>(cache, intent.Text, Construct);
        var wanted = intent.ExpectedTitle.Normalize(System.Text.NormalizationForm.FormC);
        var titles = text.Name.AvailableWritingSystemIds.Select(ws => text.Name.get_String(ws).Text)
            .Where(title => !string.IsNullOrEmpty(title)).ToArray();
        if (!titles.Any(title => title!.Normalize(System.Text.NormalizationForm.FormC) == wanted))
            throw new InvalidOperationException(
                $"'{Construct}': Text {intent.Text.Value} is titled '{string.Join(" / ", titles)}', not '{intent.ExpectedTitle}'.");
        return
        [
            new(CanonicalId.Mint(), LangProjectTextsDeleteOperationKinds.Delete, target: intent.Text,
                after: JsonSerializer.SerializeToElement(new { }), rationale: "Authored by the DeleteText composer."),
        ];
    }
}
