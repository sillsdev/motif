using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>Creates a pronunciation with an authored identity inside a lexical entry.</summary>
public static class LexEntryPronunciationsOperationKinds
{
    public const string Create = "lexical/lexEntry/createPronunciations";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.LexEntryPronunciations, false);
        var handler = new OwningCreateHandler<ILexEntry>(
            Create, SnapshotFields.LexEntryPronunciations, owner => owner.PronunciationsOS.Cast<ICmObject>().ToArray(),
            (cache, owner, guid, index, _) =>
            {
                var child = cache.ServiceLocator.GetInstance<ILexPronunciationFactory>().Create(guid);
                owner.PronunciationsOS.Insert(index, child);
            }, true, false, Array.Empty<string>(), "LexPronunciation", true);
        OperationHandlerRegistry.Register(Create, handler, handler.FieldWrite("LexEntry", "Pronunciations"));
    }
#pragma warning restore CA2255
}

/// <summary>Sets and clears <c>LexPronunciation.Location</c>.</summary>
public static class LexPronunciationLocationOperationKinds
{
    public const string SetLocation = "lexical/lexPronunciation/setLocation";
    public const string ClearLocation = "lexical/lexPronunciation/clearLocation";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(SetLocation);
        OperationKindRegistry.Register(ClearLocation);
        OperationHandlerRegistry.Register(SetLocation, LexPronunciationLocationSetHandler.Instance,
            new FieldWriteCapability("LexPronunciation", "Location", RecordWriteVerb.Set) { Payload = FieldWritePayload.Generic });
        OperationHandlerRegistry.Register(ClearLocation, LexPronunciationLocationClearHandler.Instance,
            new FieldWriteCapability("LexPronunciation", "Location", RecordWriteVerb.Clear) { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.RegisterScalar(SetLocation, SnapshotFields.LexPronunciationLocation);
        OperationSlotRegistry.RegisterScalar(ClearLocation, SnapshotFields.LexPronunciationLocation);
    }
#pragma warning restore CA2255
}

/// <summary>The <c>after</c> payload for <see cref="LexPronunciationLocationOperationKinds.SetLocation"/>: <c>{ "ref": "&lt;canonicalId&gt;" }</c>.</summary>
public static class LexPronunciationLocationSetPayload
{
    private static readonly string[] AllowedProperties = { "ref" };

    public static CanonicalId Parse(JsonElement after)
    {
        ClosedPayloadParsing.RequireObject(after, LexPronunciationLocationOperationKinds.SetLocation);
        ClosedPayloadParsing.RejectUnknownProperties(after, AllowedProperties, LexPronunciationLocationOperationKinds.SetLocation);
        return ClosedPayloadParsing.GetRequiredCanonicalId(after, "ref", LexPronunciationLocationOperationKinds.SetLocation);
    }
}

/// <summary>The <c>after</c> payload for <see cref="LexPronunciationLocationOperationKinds.ClearLocation"/>: <c>{}</c>.</summary>
public static class LexPronunciationLocationClearPayload
{
    private static readonly string[] AllowedProperties = Array.Empty<string>();

    public static void Parse(JsonElement after)
    {
        ClosedPayloadParsing.RequireObject(after, LexPronunciationLocationOperationKinds.ClearLocation);
        ClosedPayloadParsing.RejectUnknownProperties(after, AllowedProperties, LexPronunciationLocationOperationKinds.ClearLocation);
    }
}

/// <summary>Lowers <see cref="LexPronunciationLocationOperationKinds.SetLocation"/>.</summary>
public static class LexPronunciationLocationSetLowering
{
    public static void Apply(LcmCache cache, ILexPronunciation lexPronunciation, CanonicalId refId) =>
        ReferenceFieldLowering.ApplySetInList<ICmLocation>(
            cache, value => lexPronunciation.LocationRA = value, refId, LexPronunciationLocationOperationKinds.SetLocation,
            "LexPronunciation.Location", c => c.LangProject.LocationsOA);
}

/// <summary>Lowers <see cref="LexPronunciationLocationOperationKinds.ClearLocation"/>.</summary>
public static class LexPronunciationLocationClearLowering
{
    public static void Apply(ILexPronunciation lexPronunciation) =>
        ReferenceFieldLowering.ApplyClear<ICmLocation>(value => lexPronunciation.LocationRA = value);
}

internal sealed class LexPronunciationLocationSetHandler : IOperationHandler
{
    internal static readonly LexPronunciationLocationSetHandler Instance = new();
    private LexPronunciationLocationSetHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Target is not { })
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexPronunciationLocationOperationKinds.SetLocation}' requires 'target'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexPronunciationLocationOperationKinds.SetLocation}' requires 'after'.");
        var refId = LexPronunciationLocationSetPayload.Parse(after);
        var (id, lexPronunciation) = TargetResolution.Resolve<ILexPronunciation>(cache, operation, LexPronunciationLocationOperationKinds.SetLocation);
        touchedTargets.Add(id);
        var before = ReferenceFieldSnapshotting.ReadAlternatives(lexPronunciation.LocationRA);
        LexPronunciationLocationSetLowering.Apply(cache, lexPronunciation, refId);
        var afterValue = ReferenceFieldSnapshotting.ReadAlternatives(lexPronunciation.LocationRA);
        return new ExpectedEffect(id, SnapshotFields.LexPronunciationLocation, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, lexPronunciation) = TargetResolution.Resolve<ILexPronunciation>(cache, operation, LexPronunciationLocationOperationKinds.SetLocation);
        var current = ReferenceFieldSnapshotting.ReadAlternatives(lexPronunciation.LocationRA);
        return new ExpectedEffect(id, SnapshotFields.LexPronunciationLocation, current, current);
    }
}

internal sealed class LexPronunciationLocationClearHandler : IOperationHandler
{
    internal static readonly LexPronunciationLocationClearHandler Instance = new();
    private LexPronunciationLocationClearHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Target is not { })
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexPronunciationLocationOperationKinds.ClearLocation}' requires 'target'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexPronunciationLocationOperationKinds.ClearLocation}' requires 'after'.");
        LexPronunciationLocationClearPayload.Parse(after);
        var (id, lexPronunciation) = TargetResolution.Resolve<ILexPronunciation>(cache, operation, LexPronunciationLocationOperationKinds.ClearLocation);
        touchedTargets.Add(id);
        var before = ReferenceFieldSnapshotting.ReadAlternatives(lexPronunciation.LocationRA);
        LexPronunciationLocationClearLowering.Apply(lexPronunciation);
        var afterValue = ReferenceFieldSnapshotting.ReadAlternatives(lexPronunciation.LocationRA);
        return new ExpectedEffect(id, SnapshotFields.LexPronunciationLocation, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, lexPronunciation) = TargetResolution.Resolve<ILexPronunciation>(cache, operation, LexPronunciationLocationOperationKinds.ClearLocation);
        var current = ReferenceFieldSnapshotting.ReadAlternatives(lexPronunciation.LocationRA);
        return new ExpectedEffect(id, SnapshotFields.LexPronunciationLocation, current, current);
    }
}

/// <summary>Adds and removes publications on <c>LexPronunciation.DoNotPublishIn</c>.</summary>
public static class LexPronunciationDoNotPublishInOperationKinds
{
    public const string AddRefDoNotPublishIn = "lexical/lexPronunciation/addRefDoNotPublishIn";
    public const string RemoveRefDoNotPublishIn = "lexical/lexPronunciation/removeRefDoNotPublishIn";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(AddRefDoNotPublishIn);
        OperationKindRegistry.Register(RemoveRefDoNotPublishIn);
        OperationHandlerRegistry.Register(AddRefDoNotPublishIn, LexPronunciationDoNotPublishInAddRefHandler.Instance,
            new FieldWriteCapability("LexPronunciation", "DoNotPublishIn", RecordWriteVerb.AddReference,
                FieldWritePlacement.Forbidden) { Payload = FieldWritePayload.Generic });
        OperationHandlerRegistry.Register(RemoveRefDoNotPublishIn, LexPronunciationDoNotPublishInRemoveRefHandler.Instance,
            new FieldWriteCapability("LexPronunciation", "DoNotPublishIn", RecordWriteVerb.RemoveReference) { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.RegisterMember(AddRefDoNotPublishIn, SnapshotFields.LexPronunciationDoNotPublishIn);
        OperationSlotRegistry.RegisterMember(RemoveRefDoNotPublishIn, SnapshotFields.LexPronunciationDoNotPublishIn);
    }
#pragma warning restore CA2255
}

/// <summary>The <c>after</c> payload for <see cref="LexPronunciationDoNotPublishInOperationKinds"/>: <c>{ "member": "&lt;canonicalId&gt;" }</c>.</summary>
public static class LexPronunciationDoNotPublishInMemberPayload
{
    private static readonly string[] AllowedProperties = { "member" };

    public static CanonicalId Parse(JsonElement after, string kind)
    {
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, AllowedProperties, kind);
        return ClosedPayloadParsing.GetRequiredCanonicalId(after, "member", kind);
    }
}

/// <summary>Lowers <see cref="LexPronunciationDoNotPublishInOperationKinds.AddRefDoNotPublishIn"/>.</summary>
public static class LexPronunciationDoNotPublishInAddRefLowering
{
    public static void Apply(LcmCache cache, ILexPronunciation lexPronunciation, CanonicalId memberId) =>
        ReferenceCollectionFieldLowering.ApplyAddRefInList<ICmPossibility>(
            cache, lexPronunciation.DoNotPublishInRC, memberId, LexPronunciationDoNotPublishInOperationKinds.AddRefDoNotPublishIn,
            "LexPronunciation.DoNotPublishIn", c => c.LangProject.LexDbOA.PublicationTypesOA);
}

/// <summary>Lowers <see cref="LexPronunciationDoNotPublishInOperationKinds.RemoveRefDoNotPublishIn"/>.</summary>
public static class LexPronunciationDoNotPublishInRemoveRefLowering
{
    public static void Apply(LcmCache cache, ILexPronunciation lexPronunciation, CanonicalId memberId) =>
        ReferenceCollectionFieldLowering.ApplyRemoveRef<ICmPossibility>(
            cache, lexPronunciation.DoNotPublishInRC, memberId, LexPronunciationDoNotPublishInOperationKinds.RemoveRefDoNotPublishIn);
}

internal sealed class LexPronunciationDoNotPublishInAddRefHandler : IOperationHandler
{
    internal static readonly LexPronunciationDoNotPublishInAddRefHandler Instance = new();
    private LexPronunciationDoNotPublishInAddRefHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Target is not { })
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexPronunciationDoNotPublishInOperationKinds.AddRefDoNotPublishIn}' requires 'target'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexPronunciationDoNotPublishInOperationKinds.AddRefDoNotPublishIn}' requires 'after'.");
        var memberId = LexPronunciationDoNotPublishInMemberPayload.Parse(after, LexPronunciationDoNotPublishInOperationKinds.AddRefDoNotPublishIn);
        var (id, lexPronunciation) = TargetResolution.Resolve<ILexPronunciation>(cache, operation, LexPronunciationDoNotPublishInOperationKinds.AddRefDoNotPublishIn);
        touchedTargets.Add(id);
        var before = ReferenceCollectionFieldSnapshotting.ReadAlternatives(lexPronunciation.DoNotPublishInRC);
        LexPronunciationDoNotPublishInAddRefLowering.Apply(cache, lexPronunciation, memberId);
        var afterValue = ReferenceCollectionFieldSnapshotting.ReadAlternatives(lexPronunciation.DoNotPublishInRC);
        return new ExpectedEffect(id, SnapshotFields.LexPronunciationDoNotPublishIn, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, lexPronunciation) = TargetResolution.Resolve<ILexPronunciation>(cache, operation, LexPronunciationDoNotPublishInOperationKinds.AddRefDoNotPublishIn);
        var current = ReferenceCollectionFieldSnapshotting.ReadAlternatives(lexPronunciation.DoNotPublishInRC);
        return new ExpectedEffect(id, SnapshotFields.LexPronunciationDoNotPublishIn, current, current);
    }
}

internal sealed class LexPronunciationDoNotPublishInRemoveRefHandler : IOperationHandler
{
    internal static readonly LexPronunciationDoNotPublishInRemoveRefHandler Instance = new();
    private LexPronunciationDoNotPublishInRemoveRefHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Target is not { })
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexPronunciationDoNotPublishInOperationKinds.RemoveRefDoNotPublishIn}' requires 'target'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexPronunciationDoNotPublishInOperationKinds.RemoveRefDoNotPublishIn}' requires 'after'.");
        var memberId = LexPronunciationDoNotPublishInMemberPayload.Parse(after, LexPronunciationDoNotPublishInOperationKinds.RemoveRefDoNotPublishIn);
        var (id, lexPronunciation) = TargetResolution.Resolve<ILexPronunciation>(cache, operation, LexPronunciationDoNotPublishInOperationKinds.RemoveRefDoNotPublishIn);
        touchedTargets.Add(id);
        var before = ReferenceCollectionFieldSnapshotting.ReadAlternatives(lexPronunciation.DoNotPublishInRC);
        LexPronunciationDoNotPublishInRemoveRefLowering.Apply(cache, lexPronunciation, memberId);
        var afterValue = ReferenceCollectionFieldSnapshotting.ReadAlternatives(lexPronunciation.DoNotPublishInRC);
        return new ExpectedEffect(id, SnapshotFields.LexPronunciationDoNotPublishIn, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, lexPronunciation) = TargetResolution.Resolve<ILexPronunciation>(cache, operation, LexPronunciationDoNotPublishInOperationKinds.RemoveRefDoNotPublishIn);
        var current = ReferenceCollectionFieldSnapshotting.ReadAlternatives(lexPronunciation.DoNotPublishInRC);
        return new ExpectedEffect(id, SnapshotFields.LexPronunciationDoNotPublishIn, current, current);
    }
}
