using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the two operations that take a stem name, or one of its regions, out of the project. FieldWorks owns a stem name
/// in <c>PartOfSpeech.StemNames</c> and its regions in <c>MoStemName.Regions</c> (MasterFieldWorksModel7.0.xml, class
/// MoStemName); a stem name is referred to by <c>MoStemAllomorph.StemName</c>, <c>MoDerivAffMsa.FromStemName</c> and
/// <c>MoStemName.DefaultStem</c>.
/// </summary>
public static class StemNameDeleteOperationKinds
{
    /// <summary>Deletes one unused stem name with the regions it owns.</summary>
    public const string DeleteStemNames = "grammar/partOfSpeech/deleteStemNames";

    /// <summary>Deletes one region (a feature structure) of a stem name.</summary>
    public const string DeleteRegions = "grammar/moStemName/deleteRegions";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(DeleteStemNames);
        OperationKindRegistry.Register(DeleteRegions);
        OperationHandlerRegistry.Register(DeleteStemNames, new StemNameDeleteHandler());
        OperationHandlerRegistry.Register(DeleteRegions, new StemNameRegionDeleteHandler());
        OperationSlotRegistry.RegisterEntityDeletion(DeleteStemNames);
        OperationSlotRegistry.RegisterEntityDeletion(DeleteRegions);
    }
#pragma warning restore CA2255
}

/// <summary>What still uses a stem name, and the guards both the composer and the handler apply, so neither cascades.</summary>
public static class StemNameUse
{
    /// <summary>One object that refers to a stem name: its kind, id and a text that names it.</summary>
    public sealed record User(string Kind, string Id, string Text);

    /// <summary>The objects that refer to the stem name, never the stem name itself.</summary>
    public static IReadOnlyList<User> Users(IMoStemName stemName) =>
        stemName.ReferringObjects.Where(user => !ReferenceEquals(user, stemName))
            .Select(Describe).OrderBy(user => user.Kind, StringComparer.Ordinal)
            .ThenBy(user => user.Id, StringComparer.Ordinal).ToArray();

    /// <summary>Every name the stem name carries, in any writing system.</summary>
    public static IReadOnlyList<string> Names(IMoStemName stemName) =>
        stemName.Name.AvailableWritingSystemIds.Select(ws => stemName.Name.get_String(ws).Text)
            .Where(text => !string.IsNullOrEmpty(text)).Select(text => text!).ToArray();

    /// <summary>Throws when no name of the stem name is the expected one.</summary>
    public static void RequireName(IMoStemName stemName, string expectedName, CanonicalId id, string construct)
    {
        var wanted = expectedName.Normalize(NormalizationForm.FormC);
        var names = Names(stemName);
        if (names.Any(name => string.Equals(name.Normalize(NormalizationForm.FormC), wanted, StringComparison.Ordinal)))
            return;
        throw new InflectionReferenceRefusal(RefusalCodes.InflectionStemNameChanged, construct, "stemName", id.Value,
            $"stem name '{id.Value}' is {(names.Count == 0 ? "unnamed" : string.Join(" / ", names.Select(name => $"'{name}'")))}, " +
            $"not '{expectedName}', so it changed since the intent was written. Read it again and compose with its current name.");
    }

    /// <summary>Throws, listing up to ten users, while anything refers to the stem name.</summary>
    public static void RequireUnused(IMoStemName stemName, CanonicalId id, string construct)
    {
        var users = Users(stemName);
        if (users.Count == 0) return;
        const int shown = 10;
        var list = string.Concat(users.Take(shown).Select(user => $"{Environment.NewLine}  {user.Kind} {user.Id} {user.Text}"));
        var more = users.Count > shown ? $"{Environment.NewLine}  and {users.Count - shown} more" : string.Empty;
        throw new InflectionReferenceRefusal(RefusalCodes.InflectionStemNameInUse, construct, "stemName", id.Value,
            $"stem name '{id.Value}' is still used by {users.Count} object(s), so it is not deleted. Next: take the stem name off each " +
            "stem allomorph with compose-edit-stem-allomorph-stem-name, off each derivational affix with " +
            "compose-edit-derivational-affix-restriction, and clear it as another stem name's default, then compose the delete again. " +
            $"Users (kind, id, text):{list}{more}",
            ("userCount", users.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("users", JsonSerializer.Serialize(users.Take(shown).Select(user => new { kind = user.Kind, id = user.Id, text = user.Text }))));
    }

    private static User Describe(ICmObject user)
    {
        var id = CanonicalId.FromGuid(user.Guid).Value;
        switch (user)
        {
            case IMoStemAllomorph allomorph:
                var form = allomorph.Form.BestVernacularAlternative.Text;
                var entry = allomorph.OwnerOfClass<ILexEntry>()?.HeadWord?.Text;
                return new("stem-allomorph", id,
                    $"{(string.IsNullOrWhiteSpace(form) ? "(no form)" : form)}{(string.IsNullOrWhiteSpace(entry) ? string.Empty : $" of {entry}")}");
            case IMoDerivAffMsa msa:
                var affix = msa.OwnerOfClass<ILexEntry>()?.HeadWord?.Text;
                return new("derivational-affix-analysis", id, string.IsNullOrWhiteSpace(affix) ? "derivational affix" : affix);
            case IMoStemName other:
                var name = other.Name.BestAnalysisAlternative.Text;
                return new("stem-name-default", id, string.IsNullOrWhiteSpace(name) ? "stem name" : name);
            default:
                return new(user.ClassName, id, user.ClassName);
        }
    }
}

/// <summary>Resolves, guards, deletes and re-reads one stem name.</summary>
internal sealed class StemNameDeleteHandler : IOperationHandler
{
    private const string Kind = StemNameDeleteOperationKinds.DeleteStemNames;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var expectedName = ParseExpectedName(operation);
        var (id, stemName) = Resolve(cache, operation);
        touchedTargets.Add(id);
        StemNameUse.RequireName(stemName, expectedName, id, Kind);
        StemNameUse.RequireUnused(stemName, id, Kind);
        var before = ReferenceFieldAlternatives.ToAlternatives(id);
        stemName.Delete();
        return new ExpectedEffect(id, SnapshotFields.PartOfSpeechStemNames, before, ReferenceFieldAlternatives.ToAlternatives(null));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, _) = Resolve(cache, operation);
        var current = ReferenceFieldAlternatives.ToAlternatives(id);
        return new ExpectedEffect(id, SnapshotFields.PartOfSpeechStemNames, current, current);
    }

    private static (CanonicalId Id, IMoStemName StemName) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var (id, stemName) = TargetResolution.Resolve<IMoStemName>(cache, operation, Kind);
        if (stemName.Owner is not IPartOfSpeech)
            throw new InvalidOperationException($"'{Kind}': '{id.Value}' is not a stem name of a part of speech.");
        return (id, stemName);
    }

    private static string ParseExpectedName(OperationEnvelope operation)
    {
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["expectedName"], Kind);
        return ClosedPayloadParsing.GetRequiredString(after, "expectedName", Kind);
    }
}

/// <summary>Resolves, guards the owning stem name's name, deletes and re-reads one region of a stem name.</summary>
internal sealed class StemNameRegionDeleteHandler : IOperationHandler
{
    private const string Kind = StemNameDeleteOperationKinds.DeleteRegions;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var expectedName = ParseExpectedName(operation);
        var (id, region) = Resolve(cache, operation);
        touchedTargets.Add(id);
        var owner = (IMoStemName)region.Owner;
        StemNameUse.RequireName(owner, expectedName, CanonicalId.FromGuid(owner.Guid), Kind);
        if (owner.RegionsOC.Count <= 1)
            throw new InflectionReferenceRefusal(RefusalCodes.InflectionStemNameRegionInvalid, Kind, "stemName", owner.Guid.ToString(),
                $"removing region '{id.Value}' would leave stem name '{owner.Guid}' with no region. Add a region in the same Draft before the removal, or delete the stem name with compose-delete-stem-name.");
        var before = ReferenceFieldAlternatives.ToAlternatives(id);
        region.Delete();
        return new ExpectedEffect(id, SnapshotFields.MoStemNameRegions, before, ReferenceFieldAlternatives.ToAlternatives(null));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, _) = Resolve(cache, operation);
        var current = ReferenceFieldAlternatives.ToAlternatives(id);
        return new ExpectedEffect(id, SnapshotFields.MoStemNameRegions, current, current);
    }

    private static (CanonicalId Id, IFsFeatStruc Region) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var (id, region) = TargetResolution.Resolve<IFsFeatStruc>(cache, operation, Kind);
        if (region.Owner is not IMoStemName)
            throw new InvalidOperationException($"'{Kind}': '{id.Value}' is not a region of a stem name.");
        return (id, region);
    }

    private static string ParseExpectedName(OperationEnvelope operation)
    {
        if (operation.After is not { } after)
            throw new InvalidOperationException(
                $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        ClosedPayloadParsing.RequireObject(after, Kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["expectedName"], Kind);
        return ClosedPayloadParsing.GetRequiredString(after, "expectedName", Kind);
    }
}
