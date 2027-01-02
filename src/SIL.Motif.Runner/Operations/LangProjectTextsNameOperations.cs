using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the operation kind that sets a Text's title and/or abbreviation in a named writing system without touching
/// its contents, segments, analyses, translations or notes.
/// </summary>
/// <remarks>
/// Targets the Text. The closed <c>after</c> payload is <c>{ "ws", "title"?, "abbreviation"? }</c>, requiring at
/// least one of <c>title</c> or <c>abbreviation</c>. A <c>title</c>, when present, must contain non-whitespace text.
/// An empty <c>abbreviation</c> clears the abbreviation in that writing system. Alternatives in other writing systems
/// remain untouched.
/// </remarks>
public static class LangProjectTextsNameOperationKinds
{
    public const string Set = "texts/text/setName";

    /// <summary>The field the operation's slot and effect name.</summary>
    public const string Field = "texts/text/name";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationHandlerRegistry.Register(Set, SetTextNameHandler.Instance);
        OperationSlotRegistry.Register(Set, operation =>
            new OperationSlot(
                OperationSlotRegistry.Target(operation),
                Field,
                TextNamePayload.Parse(OperationSlotRegistry.After(operation)).WritingSystem));
    }
#pragma warning restore CA2255
}

/// <summary>The closed payload of a Text rename operation.</summary>
public sealed record TextNamePayload(string WritingSystem, string? Title, string? Abbreviation)
{
    private const string Kind = LangProjectTextsNameOperationKinds.Set;

    /// <summary>Reads and checks the payload.</summary>
    public static TextNamePayload Parse(JsonElement after)
    {
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["ws", "title", "abbreviation"], Kind);
        var ws = ClosedPayloadParsing.GetRequiredString(after, "ws", Kind).Trim();
        if (ws.Length == 0)
            throw new ContractParseException($"'{Kind}' operation 'after.ws' must be a non-empty writing system tag.");

        string? title = null;
        if (after.TryGetProperty("title", out var titleElement))
        {
            if (titleElement.ValueKind != JsonValueKind.String)
                throw new ContractParseException($"'{Kind}' operation 'after.title' must be a string.");
            title = titleElement.GetString()!.Trim();
            if (title.Length == 0)
                throw new ContractParseException($"'{Kind}' operation 'after.title' must not be empty.");
        }

        string? abbreviation = null;
        if (after.TryGetProperty("abbreviation", out var abbrevElement))
        {
            if (abbrevElement.ValueKind != JsonValueKind.String)
                throw new ContractParseException($"'{Kind}' operation 'after.abbreviation' must be a string.");
            abbreviation = abbrevElement.GetString()!.Trim();
        }

        if (title is null && abbreviation is null)
            throw new ContractParseException(
                $"'{Kind}' operation 'after' must specify 'title', 'abbreviation', or both.");

        return new TextNamePayload(ws, title, abbreviation);
    }
}

internal sealed class SetTextNameHandler : IOperationHandler
{
    internal static readonly SetTextNameHandler Instance = new();
    private const string Kind = LangProjectTextsNameOperationKinds.Set;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Placement is not null || operation.EntityId is not null || operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}' takes no placement, entityId or storage GUID.");
        var payload = TextNamePayload.Parse(OperationSlotRegistry.After(operation));
        var (id, text) = TargetResolution.Resolve<IText>(cache, operation, Kind);
        var ws = CreateTextHandler.Handle(cache, payload.WritingSystem, Kind);

        var before = Read(cache, text);
        if (payload.Title is not null)
            text.Name.set_String(ws, TsStringUtils.MakeString(payload.Title, ws));
        if (payload.Abbreviation is not null)
            text.Abbreviation.set_String(ws, payload.Abbreviation.Length == 0 ? null : TsStringUtils.MakeString(payload.Abbreviation, ws));
        touchedTargets.Add(id);
        return new ExpectedEffect(id, LangProjectTextsNameOperationKinds.Field, before, Read(cache, text));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, text) = TargetResolution.Resolve<IText>(cache, operation, Kind);
        var current = Read(cache, text);
        return new ExpectedEffect(id, LangProjectTextsNameOperationKinds.Field, current, current);
    }

    private static Dictionary<string, string> Read(LcmCache cache, IText text)
    {
        var state = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ref"] = CanonicalId.FromGuid(text.Guid).Value,
        };
        foreach (var handle in text.Name.AvailableWritingSystemIds.OrderBy(cache.WritingSystemFactory.GetStrFromWs, StringComparer.Ordinal))
        {
            var value = text.Name.get_String(handle).Text;
            if (!string.IsNullOrEmpty(value))
                state["name:" + cache.WritingSystemFactory.GetStrFromWs(handle)] = value.Normalize(NormalizationForm.FormD);
        }
        foreach (var handle in text.Abbreviation.AvailableWritingSystemIds.OrderBy(cache.WritingSystemFactory.GetStrFromWs, StringComparer.Ordinal))
        {
            var value = text.Abbreviation.get_String(handle).Text;
            if (!string.IsNullOrEmpty(value))
                state["abbreviation:" + cache.WritingSystemFactory.GetStrFromWs(handle)] = value.Normalize(NormalizationForm.FormD);
        }
        return state;
    }
}
