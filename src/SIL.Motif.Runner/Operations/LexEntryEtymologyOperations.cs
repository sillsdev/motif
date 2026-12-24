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

/// <summary>Creates an etymology with an authored identity inside a lexical entry.</summary>
public static class LexEntryEtymologyOperationKinds
{
    public const string Create = "lexical/lexEntry/createEtymology";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.LexEntryEtymology, false);
        var handler = new OwningCreateHandler<ILexEntry>(
            Create, SnapshotFields.LexEntryEtymology, owner => owner.EtymologyOS.Cast<ICmObject>().ToArray(),
            (cache, owner, guid, index, _) =>
            {
                var child = cache.ServiceLocator.GetInstance<ILexEtymologyFactory>().Create(guid);
                owner.EtymologyOS.Insert(index, child);
            }, true, false, Array.Empty<string>(), "LexEtymology", true);
        OperationHandlerRegistry.Register(Create, handler, handler.FieldWrite("LexEntry", "Etymology"));
    }
#pragma warning restore CA2255
}

/// <summary>Adds and removes source languages on <c>LexEtymology.Language</c>.</summary>
public static class LexEtymologyLanguageOperationKinds
{
    public const string AddRefLanguage = "lexical/lexEtymology/addRefLanguage";
    public const string RemoveRefLanguage = "lexical/lexEtymology/removeRefLanguage";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(AddRefLanguage);
        OperationKindRegistry.Register(RemoveRefLanguage);
        OperationHandlerRegistry.Register(AddRefLanguage, LexEtymologyLanguageAddRefHandler.Instance,
            new FieldWriteCapability("LexEtymology", "Language", RecordWriteVerb.AddReference,
                FieldWritePlacement.Forbidden) { Payload = FieldWritePayload.Generic });
        OperationHandlerRegistry.Register(RemoveRefLanguage, LexEtymologyLanguageRemoveRefHandler.Instance,
            new FieldWriteCapability("LexEtymology", "Language", RecordWriteVerb.RemoveReference) { Payload = FieldWritePayload.Generic });
        OperationSlotRegistry.RegisterMember(AddRefLanguage, SnapshotFields.LexEtymologyLanguage);
        OperationSlotRegistry.RegisterMember(RemoveRefLanguage, SnapshotFields.LexEtymologyLanguage);
    }
#pragma warning restore CA2255
}

/// <summary>The <c>after</c> payload for <see cref="LexEtymologyLanguageOperationKinds"/>: <c>{ "member": "&lt;canonicalId&gt;" }</c>.</summary>
public static class LexEtymologyLanguageMemberPayload
{
    private static readonly string[] AllowedProperties = { "member" };

    public static CanonicalId Parse(JsonElement after, string kind)
    {
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, AllowedProperties, kind);
        return ClosedPayloadParsing.GetRequiredCanonicalId(after, "member", kind);
    }
}

/// <summary>Lowers <see cref="LexEtymologyLanguageOperationKinds.AddRefLanguage"/>.</summary>
public static class LexEtymologyLanguageAddRefLowering
{
    public static void Apply(LcmCache cache, ILexEtymology lexEtymology, CanonicalId memberId) =>
        ReferenceCollectionFieldLowering.ApplyAddRefInList<ICmPossibility>(
            cache, lexEtymology.LanguageRS, memberId, LexEtymologyLanguageOperationKinds.AddRefLanguage,
            "LexEtymology.Language", c => c.LangProject.LexDbOA.LanguagesOA);
}

/// <summary>Lowers <see cref="LexEtymologyLanguageOperationKinds.RemoveRefLanguage"/>.</summary>
public static class LexEtymologyLanguageRemoveRefLowering
{
    public static void Apply(LcmCache cache, ILexEtymology lexEtymology, CanonicalId memberId) =>
        ReferenceCollectionFieldLowering.ApplyRemoveRef<ICmPossibility>(
            cache, lexEtymology.LanguageRS, memberId, LexEtymologyLanguageOperationKinds.RemoveRefLanguage);
}

internal sealed class LexEtymologyLanguageAddRefHandler : IOperationHandler
{
    internal static readonly LexEtymologyLanguageAddRefHandler Instance = new();
    private LexEtymologyLanguageAddRefHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Target is not { })
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexEtymologyLanguageOperationKinds.AddRefLanguage}' requires 'target'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexEtymologyLanguageOperationKinds.AddRefLanguage}' requires 'after'.");
        var memberId = LexEtymologyLanguageMemberPayload.Parse(after, LexEtymologyLanguageOperationKinds.AddRefLanguage);
        var (id, lexEtymology) = TargetResolution.Resolve<ILexEtymology>(cache, operation, LexEtymologyLanguageOperationKinds.AddRefLanguage);
        touchedTargets.Add(id);
        var before = ReferenceSequenceFieldSnapshotting.ReadAlternatives(lexEtymology.LanguageRS);
        LexEtymologyLanguageAddRefLowering.Apply(cache, lexEtymology, memberId);
        var afterValue = ReferenceSequenceFieldSnapshotting.ReadAlternatives(lexEtymology.LanguageRS);
        return new ExpectedEffect(id, SnapshotFields.LexEtymologyLanguage, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, lexEtymology) = TargetResolution.Resolve<ILexEtymology>(cache, operation, LexEtymologyLanguageOperationKinds.AddRefLanguage);
        var current = ReferenceSequenceFieldSnapshotting.ReadAlternatives(lexEtymology.LanguageRS);
        return new ExpectedEffect(id, SnapshotFields.LexEtymologyLanguage, current, current);
    }
}

internal sealed class LexEtymologyLanguageRemoveRefHandler : IOperationHandler
{
    internal static readonly LexEtymologyLanguageRemoveRefHandler Instance = new();
    private LexEtymologyLanguageRemoveRefHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Target is not { })
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexEtymologyLanguageOperationKinds.RemoveRefLanguage}' requires 'target'.");
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{LexEtymologyLanguageOperationKinds.RemoveRefLanguage}' requires 'after'.");
        var memberId = LexEtymologyLanguageMemberPayload.Parse(after, LexEtymologyLanguageOperationKinds.RemoveRefLanguage);
        var (id, lexEtymology) = TargetResolution.Resolve<ILexEtymology>(cache, operation, LexEtymologyLanguageOperationKinds.RemoveRefLanguage);
        touchedTargets.Add(id);
        var before = ReferenceSequenceFieldSnapshotting.ReadAlternatives(lexEtymology.LanguageRS);
        LexEtymologyLanguageRemoveRefLowering.Apply(cache, lexEtymology, memberId);
        var afterValue = ReferenceSequenceFieldSnapshotting.ReadAlternatives(lexEtymology.LanguageRS);
        return new ExpectedEffect(id, SnapshotFields.LexEtymologyLanguage, before, afterValue);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, lexEtymology) = TargetResolution.Resolve<ILexEtymology>(cache, operation, LexEtymologyLanguageOperationKinds.RemoveRefLanguage);
        var current = ReferenceSequenceFieldSnapshotting.ReadAlternatives(lexEtymology.LanguageRS);
        return new ExpectedEffect(id, SnapshotFields.LexEtymologyLanguage, current, current);
    }
}
