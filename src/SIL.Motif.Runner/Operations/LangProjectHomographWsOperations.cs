using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.Utils;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the operation kind that sets <c>LanguageProject.HomographWs</c> to one of the project's current vernacular
/// writing systems and resets homograph numbers through LibLCM (<c>ILexEntryRepository.ResetHomographs</c>, which
/// clears the cached homograph table and runs <c>ILexDb.ResetHomographNumbers</c>).
/// </summary>
public static class LangProjectHomographWsOperationKinds
{
    public const string SetHomographWs = "writingSystems/langProject/setHomographWs";

#pragma warning disable CA2255 // Load-time registration makes this kind available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(SetHomographWs);
        OperationHandlerRegistry.Register(SetHomographWs, SetHomographWsHandler.Instance);
        OperationSlotRegistry.Register(SetHomographWs, operation => new OperationSlot(
            OperationSlotRegistry.Target(operation), SnapshotFields.LangProjectHomographWs, ""));
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload of <see cref="LangProjectHomographWsOperationKinds.SetHomographWs"/>:
/// <c>{ "ws": "..." }</c>.</summary>
public static class HomographWsPayload
{
    /// <summary>Reads <c>{ "ws": tag }</c> and canonicalizes a valid IETF language tag.</summary>
    public static string Parse(JsonElement after)
    {
        var kind = LangProjectHomographWsOperationKinds.SetHomographWs;
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["ws"], kind);
        var tag = ClosedPayloadParsing.GetRequiredString(after, "ws", kind);
        if (string.IsNullOrWhiteSpace(tag))
            throw new ContractParseException($"'{kind}' operation 'after.ws' must name a writing system.");
        return VernacularWritingSystemPayload.Canonical(tag.Trim());
    }
}

internal sealed class SetHomographWsHandler : IOperationHandler
{
    private const string Kind = LangProjectHomographWsOperationKinds.SetHomographWs;
    private const int PreviewRowLimit = 50;
    internal static readonly SetHomographWsHandler Instance = new();
    private SetHomographWsHandler() { }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var tag = HomographWsPayload.Parse(operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'."));
        var (id, project) = VernacularWritingSystems.Project(cache, operation, Kind);
        touchedTargets.Add(id);

        var target = FindCurrentVernacular(cache, tag);
        var beforeWs = project.HomographWs ?? string.Empty;
        var before = new Dictionary<string, string> { ["ws"] = beforeWs };

        var repository = cache.ServiceLocator.GetInstance<ILexEntryRepository>();
        var entries = repository.AllInstances()
            .Where(entry => entry.IsValidObject)
            .ToArray();
        var beforeNumbers = entries.ToDictionary(entry => entry.Guid, entry => entry.HomographNumber);

        project.HomographWs = target.Id;
        repository.ResetHomographs(new NoOpProgress());

        var afterWs = project.HomographWs ?? string.Empty;
        var after = new Dictionary<string, string> { ["ws"] = afterWs };
        var preview = BuildPreview(beforeWs, afterWs, entries, beforeNumbers);
        return new ExpectedEffect(id, SnapshotFields.LangProjectHomographWs, before, after, preview);
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, project) = VernacularWritingSystems.Project(cache, operation, Kind);
        var current = new Dictionary<string, string> { ["ws"] = project.HomographWs ?? string.Empty };
        return new ExpectedEffect(id, SnapshotFields.LangProjectHomographWs, current, current);
    }

    /// <summary>The named current vernacular writing system; throws when the tag is not one of them.</summary>
    internal static CoreWritingSystemDefinition FindCurrentVernacular(LcmCache cache, string tag)
    {
        var current = cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems;
        var match = current.FirstOrDefault(system => string.Equals(system.Id, tag, StringComparison.Ordinal));
        if (match is not null) return match;
        var valid = string.Join(", ", current.Select(system => $"'{system.Id}'"));
        throw new InvalidOperationException(
            $"'{Kind}': '{tag}' is not one of this project's current vernacular writing systems ({valid}).");
    }

    private static JsonElement BuildPreview(
        string beforeWs,
        string afterWs,
        IReadOnlyList<ILexEntry> entries,
        IReadOnlyDictionary<Guid, int> beforeNumbers)
    {
        var changes = entries
            .Select(entry => (Entry: entry, Before: beforeNumbers[entry.Guid], After: entry.HomographNumber))
            .Where(item => item.Before != item.After)
            .OrderBy(item => item.Entry.Guid)
            .ToArray();

        var shown = changes.Take(PreviewRowLimit)
            .Select(item => new
            {
                entry = CanonicalId.FromGuid(item.Entry.Guid).Value,
                form = item.Entry.HomographFormKey ?? string.Empty,
                before = item.Before,
                after = item.After,
            })
            .ToArray();

        var beforeLabel = string.IsNullOrEmpty(beforeWs) ? "(unset)" : $"'{beforeWs}'";
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"Set HomographWs from {beforeLabel} to '{afterWs}' and reset homograph numbers: " +
            $"{changes.Length} {(changes.Length == 1 ? "entry" : "entries")} changed.");
        if (changes.Length > PreviewRowLimit)
            summary += string.Create(CultureInfo.InvariantCulture,
                $" Showing first {PreviewRowLimit} of {changes.Length}.");

        return JsonSerializer.SerializeToElement(new
        {
            homographWs = new { before = beforeWs, after = afterWs },
            changedCount = changes.Length,
            truncated = changes.Length > PreviewRowLimit,
            homographNumbers = shown,
            summary,
        });
    }

    private sealed class NoOpProgress : IProgress
    {
        public string Title { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public int Position { get; set; }
        public int StepSize { get; set; }
        public int Minimum { get; set; }
        public int Maximum { get; set; }
        public System.ComponentModel.ISynchronizeInvoke? SynchronizeInvoke => null;
        public bool IsIndeterminate { get; set; }
        public bool AllowCancel { get; set; }
        public void Step(int amount) { }
        public event System.ComponentModel.CancelEventHandler? Canceling
        {
            add { }
            remove { }
        }
    }
}
