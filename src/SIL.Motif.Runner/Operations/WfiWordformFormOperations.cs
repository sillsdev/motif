using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the operation kind that sets one writing-system form of an existing wordform. FieldWorks' Bulk Edit,
/// Transduce fills a wordform's form in a second writing system this way, and the generator's one-snapshotter-per-class
/// rule cannot emit it beside the wordform's spelling status, so it is written by hand over the same lowering.
/// </summary>
public static class WfiWordformFormOperationKinds
{
    public const string SetForm = "analysis/wfiWordform/setForm";

#pragma warning disable CA2255 // Load-time registration makes the kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(SetForm);
        OperationHandlerRegistry.Register(SetForm, WfiWordformFormSetHandler.Instance,
            new FieldWriteCapability("WfiWordform", "Form", RecordWriteVerb.SetAlternative)
            { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.RegisterAlternative(SetForm, SnapshotFields.WfiWordformForm);
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload <c>{ "ws": tag, "text": text }</c> of the wordform form write.</summary>
public static class WfiWordformFormSetPayload
{
    public static (string WritingSystemTag, string Text) Parse(JsonElement after)
    {
        var kind = WfiWordformFormOperationKinds.SetForm;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["ws", "text"], kind);
        return (VernacularWritingSystemPayload.Canonical(ClosedPayloadParsing.GetRequiredString(after, "ws", kind)),
            ClosedPayloadParsing.GetRequiredString(after, "text", kind));
    }
}

internal sealed class WfiWordformFormSetHandler : IOperationHandler
{
    private const string Kind = WfiWordformFormOperationKinds.SetForm;
    internal static readonly WfiWordformFormSetHandler Instance = new();
    private WfiWordformFormSetHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var (tag, text) = WfiWordformFormSetPayload.Parse(operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var (id, wordform) = TargetResolution.Resolve<IWfiWordform>(cache, operation, Kind);
        touchedTargets.Add(id);
        var before = ReadField(cache, wordform, tag, text);
        if (before[FormOwnerKey] is var owner && owner != NoOwner && owner != CanonicalId.FromGuid(wordform.Guid).Value)
            throw new InvalidOperationException($"'{Kind}': a wordform '{text}' already exists in '{tag}' as '{owner}'; " +
                "two wordforms may not share a form, so reuse that wordform instead of renaming this one into it.");
        MultiAlternativesFieldLowering.ApplySet(cache, wordform.Form, tag, text, Kind);
        return new ExpectedEffect(id, SnapshotFields.WfiWordformForm, before, ReadField(cache, wordform, tag, text));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, wordform) = TargetResolution.Resolve<IWfiWordform>(cache, operation, Kind);
        var (tag, text) = WfiWordformFormSetPayload.Parse(operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var current = ReadField(cache, wordform, tag, text);
        return new ExpectedEffect(id, SnapshotFields.WfiWordformForm, current, current);
    }

    /// <summary>The effect key that records which wordform holds the written text in the written writing system.</summary>
    internal const string FormOwnerKey = "formOwner";

    private const string NoOwner = "none";

    // The alternatives plus the NFD owner of the text in the ws, so a later duplicate is footprint drift.
    private static Dictionary<string, string> ReadField(LcmCache cache, IWfiWordform wordform, string tag, string text)
    {
        var values = new Dictionary<string, string>(MultiAlternativesFieldSnapshotting.ReadAlternatives(cache, wordform.Form),
            StringComparer.Ordinal);
        var ws = cache.WritingSystemFactory.GetWsFromStr(tag);
        var owner = NoOwner;
        if (ws != 0 && cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
                .TryGetObject(TsStringUtils.MakeString(text.Normalize(NormalizationForm.FormD), ws), out var existing))
            owner = CanonicalId.FromGuid(existing.Guid).Value;
        values[FormOwnerKey] = owner;
        return values;
    }
}
