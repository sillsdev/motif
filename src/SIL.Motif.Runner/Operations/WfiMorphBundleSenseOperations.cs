using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the operation kind that sets or clears <c>WfiMorphBundle.SenseRA</c>.</summary>
public static class WfiMorphBundleSenseOperationKinds
{
    /// <summary>Sets or clears the <c>SenseRA</c> reference of one <c>WfiMorphBundle</c>.</summary>
    public const string Set = "analysis/wfiMorphBundle/setSense";

#pragma warning disable CA2255 // Register before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Set);
        OperationHandlerRegistry.Register(Set, WfiMorphBundleSenseHandler.Instance);
        OperationSlotRegistry.RegisterScalar(Set, SnapshotFields.WfiMorphBundleSense);
    }
#pragma warning restore CA2255
}

/// <summary>A refusal for a morph bundle sense or target error, carrying a registered code.</summary>
public sealed class MorphBundleSenseRefusal : ProposalRefusalException
{
    internal MorphBundleSenseRefusal(
        string code,
        FailureReason reason,
        string message,
        IReadOnlyDictionary<string, string> details)
        : base(code, reason, message, details) { }
}

/// <summary>Resolves and validates a <c>LexSense</c> against a morph bundle's form and MSA.</summary>
public static class MorphBundleSenseValidation
{
    /// <summary>
    /// Resolves <paramref name="senseId"/> as a valid <c>LexSense</c> owned by the entry of
    /// <paramref name="form"/> and <paramref name="msa"/>, when those are provided.
    /// </summary>
    public static ILexSense ResolveAndValidate(
        LcmCache cache,
        CanonicalId senseId,
        IMoForm? form,
        IMoMorphSynAnalysis? msa,
        string constructName)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(senseId.ToGuid(), out var found) ||
            found is null || !found.IsValidObject)
        {
            throw new MorphBundleSenseRefusal(
                RefusalCodes.MorphBundleSenseInvalid,
                FailureReason.InvalidArgument,
                $"'{constructName}': sense '{senseId.Value}' does not exist in this project.",
                new Dictionary<string, string> { ["sense"] = senseId.Value });
        }
        if (found is not ILexSense sense)
        {
            throw new MorphBundleSenseRefusal(
                RefusalCodes.MorphBundleSenseInvalid,
                FailureReason.InvalidArgument,
                $"'{constructName}': '{senseId.Value}' is a '{found.ClassName}', not a LexSense.",
                new Dictionary<string, string> { ["sense"] = senseId.Value });
        }
        var senseEntry = sense.OwnerOfClass<ILexEntry>() ?? throw new MorphBundleSenseRefusal(
            RefusalCodes.MorphBundleSenseInvalid,
            FailureReason.InvalidArgument,
            $"'{constructName}': sense '{senseId.Value}' has no owning LexEntry.",
            new Dictionary<string, string> { ["sense"] = senseId.Value });

        if (form is not null)
        {
            var formEntry = form.OwnerOfClass<ILexEntry>();
            if (formEntry is null || formEntry.Guid != senseEntry.Guid)
            {
                throw new MorphBundleSenseRefusal(
                    RefusalCodes.MorphBundleSenseWrongEntry,
                    FailureReason.InvalidArgument,
                    $"'{constructName}': sense '{senseId.Value}' belongs to entry " +
                    $"'{CanonicalId.FromGuid(senseEntry.Guid).Value}', not the form's entry " +
                    $"'{(formEntry is null ? "<none>" : CanonicalId.FromGuid(formEntry.Guid).Value)}'.",
                    new Dictionary<string, string>
                    {
                        ["sense"] = senseId.Value,
                        ["senseEntry"] = CanonicalId.FromGuid(senseEntry.Guid).Value,
                        ["form"] = CanonicalId.FromGuid(form.Guid).Value,
                    });
            }
        }

        if (msa is not null)
        {
            var msaEntry = msa.OwnerOfClass<ILexEntry>();
            if (msaEntry is null || msaEntry.Guid != senseEntry.Guid)
            {
                throw new MorphBundleSenseRefusal(
                    RefusalCodes.MorphBundleSenseWrongEntry,
                    FailureReason.InvalidArgument,
                    $"'{constructName}': sense '{senseId.Value}' belongs to entry " +
                    $"'{CanonicalId.FromGuid(senseEntry.Guid).Value}', not the MSA's entry " +
                    $"'{(msaEntry is null ? "<none>" : CanonicalId.FromGuid(msaEntry.Guid).Value)}'.",
                    new Dictionary<string, string>
                    {
                        ["sense"] = senseId.Value,
                        ["senseEntry"] = CanonicalId.FromGuid(senseEntry.Guid).Value,
                        ["msa"] = CanonicalId.FromGuid(msa.Guid).Value,
                    });
            }
        }

        return sense;
    }

    /// <summary>Validates that <paramref name="senseId"/> matches form/msa entry when known.</summary>
    public static void ValidateEntryMatch(
        LcmCache cache,
        CanonicalId senseId,
        CanonicalId? formId,
        CanonicalId? msaId,
        bool checkForm,
        bool checkMsa,
        string constructName)
    {
        IMoForm? form = null;
        if (checkForm && formId is { } fid)
        {
            if (cache.ServiceLocator.ObjectRepository.TryGetObject(fid.ToGuid(), out var foundForm) &&
                foundForm is IMoForm resolvedForm)
                form = resolvedForm;
        }
        IMoMorphSynAnalysis? msa = null;
        if (checkMsa && msaId is { } mid)
        {
            if (cache.ServiceLocator.ObjectRepository.TryGetObject(mid.ToGuid(), out var foundMsa) &&
                foundMsa is IMoMorphSynAnalysis resolvedMsa)
                msa = resolvedMsa;
        }
        ResolveAndValidate(cache, senseId, form, msa, constructName);
    }
}

/// <summary>Closed <c>after</c> payload for <see cref="WfiMorphBundleSenseOperationKinds.Set"/>.</summary>
public static class WfiMorphBundleSensePayload
{
    /// <summary>Reads <c>{ "sense": "&lt;canonicalId&gt;" | null }</c>.</summary>
    public static CanonicalId? Parse(JsonElement after)
    {
        const string kind = WfiMorphBundleSenseOperationKinds.Set;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["sense"], kind);
        if (!after.TryGetProperty("sense", out var senseElement))
            throw new ContractParseException($"'{kind}' operation requires 'after.sense' (id or null).");
        if (senseElement.ValueKind == JsonValueKind.Null) return null;
        return ClosedPayloadParsing.GetRequiredCanonicalId(after, "sense", kind);
    }
}

internal sealed class WfiMorphBundleSenseHandler : IOperationHandler
{
    internal static readonly WfiMorphBundleSenseHandler Instance = new();
    private const string Kind = WfiMorphBundleSenseOperationKinds.Set;
    private WfiMorphBundleSenseHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(
        LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var senseId = WfiMorphBundleSensePayload.Parse(operation.After ?? throw new ContractParseException(
            $"'{Kind}' operation requires 'after'."));
        var (id, bundle) = TargetResolution.Resolve<IWfiMorphBundle>(cache, operation, Kind);
        var sense = senseId is { } sid
            ? MorphBundleSenseValidation.ResolveAndValidate(cache, sid, bundle.MorphRA, bundle.MsaRA, Kind)
            : null;
        touchedTargets.Add(id);
        var before = ReferenceFieldSnapshotting.ReadAlternatives(bundle.SenseRA);
        bundle.SenseRA = sense;
        return new ExpectedEffect(id, SnapshotFields.WfiMorphBundleSense, before,
            ReferenceFieldSnapshotting.ReadAlternatives(bundle.SenseRA));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        WfiMorphBundleSensePayload.Parse(operation.After ?? throw new ContractParseException(
            $"'{Kind}' operation requires 'after'."));
        var (id, bundle) = TargetResolution.Resolve<IWfiMorphBundle>(cache, operation, Kind);
        var current = ReferenceFieldSnapshotting.ReadAlternatives(bundle.SenseRA);
        return new ExpectedEffect(id, SnapshotFields.WfiMorphBundleSense, current, current);
    }
}
