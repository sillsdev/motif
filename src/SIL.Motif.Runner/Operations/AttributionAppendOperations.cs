using System.Runtime.CompilerServices;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Names the two operation kinds that append one run of text to a writing-system alternative of an entry's Bibliography or
/// of the project's Description. They append to the existing string, so its styles and writing-system runs survive.
/// </summary>
public static class AttributionOperationKinds
{
    public const string AppendToBibliography = "lexical/lexEntry/appendBibliography";
    public const string ReplaceInBibliography = "lexical/lexEntry/replaceBibliography";
    public const string AppendToDescription = "project/langProject/appendDescription";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(AppendToBibliography);
        OperationKindRegistry.Register(ReplaceInBibliography);
        OperationKindRegistry.Register(AppendToDescription);
        OperationHandlerRegistry.Register(AppendToBibliography, new AttributionAppendHandler<ILexEntry>(
            AppendToBibliography, SnapshotFields.LexEntryBibliography, entry => entry.Bibliography));
        OperationHandlerRegistry.Register(ReplaceInBibliography, new BibliographyReplaceHandler());
        OperationHandlerRegistry.Register(AppendToDescription, new AttributionAppendHandler<ILangProject>(
            AppendToDescription, SnapshotFields.LangProjectDescription, project => project.Description));
        OperationSlotRegistry.RegisterAlternativeAppend(AppendToBibliography, SnapshotFields.LexEntryBibliography);
        OperationSlotRegistry.RegisterAlternative(ReplaceInBibliography, SnapshotFields.LexEntryBibliography);
        OperationSlotRegistry.RegisterAlternativeAppend(AppendToDescription, SnapshotFields.LangProjectDescription);
    }
#pragma warning restore CA2255
}

/// <summary>The closed <c>after</c> payload <c>{ "ws": tag, "oldText": oldItem, "newText": newItem }</c> of a replace/remove bibliography operation.</summary>
public static class BibliographyReplacePayload
{
    /// <summary>Reads the payload, refusing an unknown property or an empty <c>oldText</c>. An empty <c>newText</c> removes <c>oldText</c>.</summary>
    public static (string WritingSystemTag, string OldText, string NewText) Parse(JsonElement after, string kind)
    {
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["ws", "oldText", "newText"], kind);
        var oldText = ClosedPayloadParsing.GetRequiredString(after, "oldText", kind);
        if (oldText.Length == 0) throw new ContractParseException($"'{kind}' operation 'after.oldText' must not be empty.");
        var newText = after.TryGetProperty("newText", out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()!
            : throw new ContractParseException($"'{kind}' operation 'after.newText' must be a string.");
        return (ClosedPayloadParsing.GetRequiredString(after, "ws", kind), oldText, newText);
    }

    /// <summary>Replaces or removes the first trimmed segment matching <paramref name="oldText"/> in <paramref name="builder"/>.</summary>
    internal static bool Apply(ITsStrBldr builder, int ws, string oldText, string newText)
    {
        var text = builder.Text ?? string.Empty;
        if (FindSegment(text, oldText) is not { } span) return false;
        if (string.Equals(oldText, newText, StringComparison.Ordinal)) return true;
        if (newText.Length > 0 && !AttributionAppendPayload.Holds(text, newText))
            builder.ReplaceTsString(span.ContentStart, span.ContentStart + span.ContentLength, TsStringUtils.MakeString(newText, ws));
        else
            builder.Replace(span.RemoveStart, span.RemoveStart + span.RemoveLength, string.Empty, null);
        return true;
    }

    private readonly record struct SegmentSpan(int ContentStart, int ContentLength, int RemoveStart, int RemoveLength);

    private static SegmentSpan? FindSegment(string text, string target)
    {
        var index = 0;
        var prevDelimiter = -1;
        while (index <= text.Length)
        {
            var next = text.IndexOfAny([';', '\n', '\u2028'], index);
            var end = next < 0 ? text.Length : next;
            var contentStart = index;
            while (contentStart < end && char.IsWhiteSpace(text[contentStart])) contentStart++;
            var contentEnd = end;
            while (contentEnd > contentStart && char.IsWhiteSpace(text[contentEnd - 1])) contentEnd--;
            if (text.AsSpan(contentStart, contentEnd - contentStart).Equals(target, StringComparison.Ordinal))
            {
                if (next >= 0)
                {
                    var afterDelimiter = next + 1;
                    while (afterDelimiter < text.Length && text[afterDelimiter] == ' ') afterDelimiter++;
                    return new(contentStart, contentEnd - contentStart, index, afterDelimiter - index);
                }
                if (prevDelimiter >= 0)
                    return new(contentStart, contentEnd - contentStart, prevDelimiter, end - prevDelimiter);
                return new(contentStart, contentEnd - contentStart, 0, text.Length);
            }
            if (next < 0) break;
            prevDelimiter = next;
            index = next + 1;
        }
        return null;
    }
}

internal sealed class BibliographyReplaceHandler : IOperationHandler
{
    private const string Kind = AttributionOperationKinds.ReplaceInBibliography;

    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{Kind}' requires 'after'.");
        var (tag, oldText, newText) = BibliographyReplacePayload.Parse(after, Kind);
        var (id, owner) = TargetResolution.Resolve<ILexEntry>(cache, operation, Kind);
        touchedTargets.Add(id);

        var before = MultiAlternativesFieldSnapshotting.ReadAlternatives(cache, owner.Bibliography);
        var ws = cache.WritingSystemFactory.GetWsFromStr(tag);
        if (ws == 0)
            throw new InvalidOperationException($"'{Kind}' operation: writing system tag '{tag}' is not known to this project.");
        var current = owner.Bibliography.get_String(ws);
        if (current is null)
            throw new InvalidOperationException($"'{Kind}' operation: Bibliography in '{tag}' does not hold '{oldText}'.");
        var builder = current.GetBldr();
        if (!BibliographyReplacePayload.Apply(builder, ws, oldText, newText))
            throw new InvalidOperationException($"'{Kind}' operation: Bibliography in '{tag}' does not hold '{oldText}'.");
        owner.Bibliography.set_String(ws, builder.GetString());
        return new ExpectedEffect(id, SnapshotFields.LexEntryBibliography, before,
            MultiAlternativesFieldSnapshotting.ReadAlternatives(cache, owner.Bibliography));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, owner) = TargetResolution.Resolve<ILexEntry>(cache, operation, Kind);
        var current = MultiAlternativesFieldSnapshotting.ReadAlternatives(cache, owner.Bibliography);
        return new ExpectedEffect(id, SnapshotFields.LexEntryBibliography, current, current);
    }
}

/// <summary>The closed <c>after</c> payload <c>{ "ws": tag, "text": item, "separator": joiner }</c> of an append operation.</summary>
public static class AttributionAppendPayload
{
    /// <summary>Reads the payload, refusing an unknown property or an empty text.</summary>
    public static (string WritingSystemTag, string Text, string Separator) Parse(JsonElement after, string kind)
    {
        ClosedPayloadParsing.RequireObject(after, kind);
        ClosedPayloadParsing.RejectUnknownProperties(after, ["ws", "text", "separator"], kind);
        var text = ClosedPayloadParsing.GetRequiredString(after, "text", kind);
        if (text.Length == 0) throw new ContractParseException($"'{kind}' operation 'after.text' must not be empty.");
        return (ClosedPayloadParsing.GetRequiredString(after, "ws", kind), text,
            ClosedPayloadParsing.GetRequiredString(after, "separator", kind));
    }

    /// <summary>Whether <paramref name="current"/> already holds <paramref name="item"/> as one of its segments.</summary>
    public static bool Holds(string current, string item) =>
        current.Split([';', '\n', '\u2028']).Any(part => part.Trim() == item);
}

internal sealed class AttributionAppendHandler<TOwner>(string kind, string field, Func<TOwner, IMultiString> accessor) : IOperationHandler
    where TOwner : class, ICmObject
{
    public ExpectedEffect ApplyAndCaptureEffect(LcmCache cache, OperationEnvelope operation, List<CanonicalId> touchedTargets)
    {
        var after = operation.After ?? throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{kind}' requires 'after'.");
        var (tag, text, separator) = AttributionAppendPayload.Parse(after, kind);
        var (id, owner) = Resolve(cache, operation);
        touchedTargets.Add(id);

        var before = ReadField(cache, owner);
        var ws = cache.WritingSystemFactory.GetWsFromStr(tag);
        if (ws == 0)
            throw new InvalidOperationException($"'{kind}' operation: writing system tag '{tag}' is not known to this project.");
        var multi = accessor(owner);
        var current = multi.get_String(ws);
        if (current is null || !AttributionAppendPayload.Holds(current.Text ?? string.Empty, text))
        {
            var builder = (current ?? TsStringUtils.MakeString(string.Empty, ws)).GetBldr();
            var addition = builder.Length == 0 ? text : separator + text;
            builder.ReplaceTsString(builder.Length, builder.Length, TsStringUtils.MakeString(addition, ws));
            multi.set_String(ws, builder.GetString());
        }
        return new ExpectedEffect(id, field, before, ReadField(cache, owner));
    }

    public ExpectedEffect ReadCurrentFootprint(LcmCache cache, OperationEnvelope operation)
    {
        var (id, owner) = Resolve(cache, operation);
        var current = ReadField(cache, owner);
        return new ExpectedEffect(id, field, current, current);
    }

    private (CanonicalId Id, TOwner Owner) Resolve(LcmCache cache, OperationEnvelope operation)
    {
        var (id, owner) = TargetResolution.Resolve<TOwner>(cache, operation, kind);
        if (owner is ILangProject project && project.Guid != cache.LangProject.Guid)
            throw new InvalidOperationException($"'{kind}': the Description is changed only in this project.");
        return (id, owner);
    }

    private IReadOnlyDictionary<string, string> ReadField(LcmCache cache, TOwner owner) =>
        MultiAlternativesFieldSnapshotting.ReadAlternatives(cache, accessor(owner));
}
