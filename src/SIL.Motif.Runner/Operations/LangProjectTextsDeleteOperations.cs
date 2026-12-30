using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>Names the operation kind that deletes a Text and the words only it held.</summary>
/// <remarks>Targets the Text; the closed <c>after</c> payload is <c>{}</c>. A Text Motif wrote is refused.</remarks>
public static class LangProjectTextsDeleteOperationKinds
{
    public const string Delete = "texts/text/delete";

    /// <summary>The field of the effect that lists what goes, in <c>before</c>, and what stays, in <c>after</c>.</summary>
    public const string Field = "texts/text/deletion";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Delete);
        OperationHandlerRegistry.Register(Delete, DeleteTextHandler.Instance);
        OperationSlotRegistry.RegisterEntityDeletion(Delete);
    }
#pragma warning restore CA2255
}

/// <summary>Motif's own Text holds recorded decisions, so it is never deleted this way.</summary>
internal sealed class TextDeleteMotifWrittenException(CanonicalId text)
    : ProposalRefusalException(RefusalCodes.TextDeleteMotifWritten, FailureReason.Refused,
        $"Motif wrote Text {text.Value}; withdraw what it records through a word decision (`word-decision import`, " +
        "a `withdrawn` row) instead of deleting it. Nothing was applied.",
        new Dictionary<string, string> { ["text"] = text.Value });

/// <summary>Repeats each deletion's warning as a Dry Run warning, so an answer without effects carries it.</summary>
internal static class TextDeleteWarnings
{
    internal static void Append(List<ExpectedEffect> effects)
    {
        foreach (var effect in effects.ToArray())
        {
            if (effect.Field != LangProjectTextsDeleteOperationKinds.Field || effect.Preview is not { } preview) continue;
            var warning = preview.GetProperty("warning").GetString()!;
            effects.Add(new(effect.CanonicalId, ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new { warning })));
        }
    }
}

internal sealed class DeleteTextHandler : IOperationHandler
{
    internal static readonly DeleteTextHandler Instance = new();
    private const string Kind = LangProjectTextsDeleteOperationKinds.Delete;

    // The Texts the running Proposal deletes, so a word two of them share is judged by the last.
    private static readonly ConditionalWeakTable<LcmCache, IReadOnlySet<Guid>> Together = new();

    internal static IDisposable DeletedTogether(LcmCache cache, IEnumerable<OperationEnvelope> operations)
    {
        Together.AddOrUpdate(cache, operations.Where(operation => operation.Kind == Kind && operation.Target is not null)
            .Select(operation => operation.Target!.Value.ToGuid()).ToHashSet());
        return new Forget(cache);
    }

    private sealed class Forget(LcmCache cache) : IDisposable
    {
        public void Dispose() => Together.Remove(cache);
    }

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        if (operation.Placement is not null || operation.EntityId is not null || operation.StorageIdOverride is not null)
            throw new InvalidOperationException($"'{Kind}' takes no placement, entityId or storage GUID.");
        LangProjectTextsCreatePayload.Object(Kind, OperationSlotRegistry.After(operation));
        var (id, deletion) = Plan(cache, operation);
        var effect = Effect(id, deletion);
        deletion.Execute(cache);
        touchedTargets.Add(id);
        return effect;
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, deletion) = Plan(cache, operation);
        var effect = Effect(id, deletion);
        return effect with { After = effect.Before, Preview = null };
    }

    private static (CanonicalId, TextDeletion) Plan(LcmCache cache, OperationEnvelope operation)
    {
        var (id, text) = TargetResolution.Resolve<IText>(cache, operation, Kind);
        if (MotifGenre.Holds(text) || MotifGenre.Lost(text)) throw new TextDeleteMotifWrittenException(id);
        var others = Together.TryGetValue(cache, out var all)
            ? all.Where(other => other != text.Guid).ToHashSet() : null;
        return (id, TextDeletion.Of(cache, text, others));
    }

    private static ExpectedEffect Effect(CanonicalId id, TextDeletion deletion)
    {
        var goes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var stays = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Add(SortedDictionary<string, string> to, Guid item, string what)
        {
            var key = CanonicalId.FromGuid(item).Value;
            to[key] = to.TryGetValue(key, out var held) ? held + "; " + what : what;
        }
        Add(goes, id.ToGuid(), $"Text \"{deletion.Text.Name.BestVernacularAnalysisAlternative?.Text}\"");
        foreach (var (item, what) in deletion.Carried()) Add(goes, item, what);
        foreach (var (item, kind) in deletion.Work) Add(goes, item, "a person's " + kind);
        foreach (var word in deletion.Removed) Add(goes, word.Guid, $"wordform \"{TextDeletion.Form(word)}\"");
        foreach (var (from, name) in deletion.Links) Add(goes, from.Guid, "link from " + name);
        foreach (var (paragraph, name) in deletion.Hyperlinks) Add(goes, paragraph.Guid, "hyperlink in " + name);
        foreach (var kept in deletion.Kept)
            Add(stays, kept.Word.Guid, $"kept \"{TextDeletion.Form(kept.Word)}\": {kept.Why}" +
                (kept.InNoText ? "; in no Text any more" : ""));

        var gone = deletion.Removed.Select(TextDeletion.Form)
            .Concat(deletion.Kept.Where(word => word.InNoText).Select(word => TextDeletion.Form(word.Word)))
            .OrderBy(form => form, StringComparer.Ordinal).ToArray();
        var lead = deletion.CanAgentDelete
            ? "Motif-owned corpus Text with no human-approved words or person work; an agent may Apply this deletion."
            : "Only a person may Apply this deletion.";
        var summary = $"{lead} {deletion.Describe()} " +
            $"Delete the Text: {(deletion.Work.Count == 0 ? "no work of a person" : deletion.WorkCounts)}; " +
            $"{deletion.Removed.Count} wordforms removed, {deletion.Kept.Count} kept; " +
            $"{deletion.Links.Count + deletion.Hyperlinks.Count} links cleared. " +
            "Links in notes and definitions were not searched. " +
            (gone.Length == 0 ? "No word leaves the Texts."
                : $"{gone.Length} words in no Text any more: {string.Join(", ", gone.Take(TextDeletion.Shown))}" +
                    (gone.Length > TextDeletion.Shown ? ", and more." : "."));
        return new ExpectedEffect(id, LangProjectTextsDeleteOperationKinds.Field, goes, stays,
            JsonSerializer.SerializeToElement(new { summary, wordsInNoText = gone, warning = deletion.Warning() }));
    }
}
