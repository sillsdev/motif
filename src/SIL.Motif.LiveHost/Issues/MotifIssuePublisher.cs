using System.Text;
using System.Text.RegularExpressions;
using SIL.LCModel;
using SIL.LCModel.Application;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>A kept issue whose text names issues that the copy does not hold.</summary>
public sealed record MotifIssueMention(string Issue, IReadOnlyList<string> Names);

/// <summary>The file, web and FieldWorks links a kept issue's title and description hold.</summary>
public sealed record MotifIssueLinks(string Issue, IReadOnlyList<string> Targets);

/// <summary>What leaving issues out of a project did.</summary>
/// <param name="LeftOut">How many issue records were removed.</param>
/// <param name="Kept">The ids of the kept issues.</param>
/// <param name="ParentLeftOut">The kept issues whose parent was removed.</param>
/// <param name="Mentions">The kept issues whose title or description names a removed issue.</param>
/// <param name="Links">The links the kept issues hold.</param>
/// <param name="RemovedGuids">The removed records and everything they owned, none of which the saved file may name.</param>
public sealed record MotifIssuePublication(
    int LeftOut, IReadOnlyList<string> Kept, IReadOnlyList<string> ParentLeftOut,
    IReadOnlyList<MotifIssueMention> Mentions, IReadOnlyList<MotifIssueLinks> Links, IReadOnlySet<Guid> RemovedGuids);

/// <summary>The project's records cannot be cut down safely, so no copy may be published.</summary>
public sealed class MotifPublishUnsafeException(string message) : Exception(message);

/// <summary>
/// Cuts the issues of a private project copy down to what may be published. What a kept issue holds is an allowlist:
/// every other field of its record is emptied, so a field added later is not published.
/// </summary>
public static class MotifIssuePublisher
{
    private const string FieldPrefix = "MotifIssue";

    private static readonly Regex Mention = new(@"\bBI-(\d+)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex GuidText = new(
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);

    private static readonly Regex ExternalLink = new(" externalLink=\"([^\"]*)\"", RegexOptions.CultureInvariant);

    private sealed record Fields(int[] Number, int[] Status, int[] Data, int[] Parent, int[] All);

    private sealed record Found(IRnGenericRec Record, string Number)
    {
        public string Id => Number.Length > 0 ? "BI-" + Number : Record.Guid.ToString();
    }

    /// <summary>Removes every issue without <paramref name="keepLabel"/> and empties the other fields of the kept ones.</summary>
    /// <exception cref="MotifPublishUnsafeException">A record is shaped so that cutting it would lose or publish a person's text.</exception>
    public static MotifIssuePublication LeaveOut(LcmCache cache, string? keepLabel)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var state = MotifIssueSchema.Inspect(cache);
        if (state is MotifIssueSchemaState.Incompatible or MotifIssueSchemaState.Ambiguous)
            throw new MotifPublishUnsafeException(
                $"The project's Motif issue fields are {state.ToString().ToLowerInvariant()}, so Motif cannot tell which records are issues.");
        var fields = ResolveFields(cache);
        var (issues, unnumbered) = Scan(cache, fields);
        if (unnumbered.Count > 0)
            throw new MotifPublishUnsafeException(
                $"{unnumbered.Count} Notebook record(s) hold Motif issue fields but no issue number ({string.Join(", ", unnumbered.Take(5))}). " +
                "In FieldWorks, give each one its number or clear its Motif issue fields.");
        var notebook = cache.LangProject.ResearchNotebookOA;
        foreach (var issue in issues)
            if (issue.Record.SubRecordsOS.Count > 0 || issue.Record.Owner != notebook)
                throw new MotifPublishUnsafeException(
                    $"{issue.Id} has records below it, or is itself below a record. In FieldWorks, move them so that the issue is a " +
                    "top-level record without subrecords.");

        var kept = issues.Where(issue => keepLabel is not null && Labels(cache, fields, issue.Record).Contains(keepLabel, StringComparer.Ordinal))
            .ToList();
        var removed = issues.Except(kept).ToList();
        var keptNumbers = kept.Select(issue => issue.Number).ToHashSet(StringComparer.Ordinal);
        var leftNumbers = removed.Select(issue => issue.Number).Where(number => number.Length > 0 && !keptNumbers.Contains(number))
            .ToHashSet(StringComparer.Ordinal);
        var removedRecords = removed.Select(issue => issue.Record.Guid).ToHashSet();
        var removedGuids = new HashSet<Guid>(removedRecords);
        foreach (var issue in removed)
            removedGuids.UnionWith(issue.Record.AllOwnedObjects.Select(owned => owned.Guid));

        var links = new List<MotifIssueLinks>();
        foreach (var issue in kept)
        {
            RequireRecognisableClosure(cache, fields, issue);
            var targets = LinkTargets(issue.Record);
            var named = removed.Where(other => targets.Any(target => GuidText.Matches(target)
                    .Any(match => Guid.Parse(match.Value) == other.Record.Guid)))
                .Select(other => other.Id).ToList();
            if (named.Count > 0)
                throw new MotifPublishUnsafeException(
                    $"The title or description of {issue.Id} links to {string.Join(", ", named)}, which the copy leaves out, and the " +
                    "link's words may be that issue's title. Take the link out, or keep both issues.");
            if (targets.Count > 0) links.Add(new MotifIssueLinks(issue.Id, targets));
        }

        var parentLeftOut = kept
            .Where(issue => Guid.TryParse(Text(cache, issue.Record, fields.Parent), out var parent) && removedRecords.Contains(parent))
            .Select(issue => issue.Id).ToList();
        var mentions = new List<MotifIssueMention>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var issue in removed) issue.Record.Delete();
            foreach (var issue in kept)
            {
                Cut(cache, fields, issue.Record);
                var text = (issue.Record.Title?.Text ?? "") + "\n" + string.Join("\n",
                    Paragraphs(issue.Record.DescriptionOA).Select(paragraph => paragraph.Contents?.Text ?? ""));
                var names = Mention.Matches(text).Select(match => match.Groups[1].Value).Where(leftNumbers.Contains)
                    .Distinct(StringComparer.Ordinal).Select(number => "BI-" + number).ToList();
                if (names.Count > 0) mentions.Add(new MotifIssueMention(issue.Id, names));
            }
        });
        return new MotifIssuePublication(
            removed.Count, kept.Select(issue => issue.Id).ToList(), parentLeftOut, mentions, links, removedGuids);
    }

    // The closing note is cut by its opening words, which a person can edit.
    private static void RequireRecognisableClosure(LcmCache cache, Fields fields, Found issue)
    {
        var status = Text(cache, issue.Record, fields.Status);
        if (status == MotifIssueStatuses.Open || Paragraphs(issue.Record.DescriptionOA).Any(IsClosure)) return;
        throw new MotifPublishUnsafeException(
            $"{issue.Id} is {status} but no paragraph of its description begins '{MotifIssueWriter.ClosurePrefix}', so its closing " +
            $"note cannot be told apart. In FieldWorks, begin the closing note with '{MotifIssueWriter.ClosurePrefix}{status})'.");
    }

    private static List<string> LinkTargets(IRnGenericRec record) =>
        Paragraphs(record.DescriptionOA).TakeWhile(paragraph => !IsClosure(paragraph)).Select(paragraph => paragraph.Contents)
            .Prepend(record.Title)
            .Where(text => text is not null)
            .SelectMany(text => Enumerable.Range(0, text!.RunCount)
                .Select(run => text.get_Properties(run).GetStrPropValue((int)FwTextPropType.ktptObjData)))
            .Where(data => data is { Length: > 1 } && data[0] == (char)FwObjDataTypes.kodtExternalPathName)
            .Select(data => data[1..]).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Takes out of a saved project file every hyperlink to a removed record, keeping its text.</summary>
    /// <returns>How many links were taken out.</returns>
    /// <exception cref="MotifPublishUnsafeException">The file still names a removed record afterwards.</exception>
    public static int RemoveLinks(string fwDataPath, IReadOnlySet<Guid> removed)
    {
        ArgumentNullException.ThrowIfNull(removed);
        if (removed.Count == 0) return 0;
        bool Names(string text) => GuidText.Matches(text).Any(match => removed.Contains(Guid.Parse(match.Value)));
        var links = 0;
        var left = 0;
        var cut = fwDataPath + ".cut";
        var encoding = new UTF8Encoding(false);
        using (var reader = new StreamReader(fwDataPath, encoding, detectEncodingFromByteOrderMarks: false))
        using (var writer = new StreamWriter(cut, false, encoding))
        {
            var line = new StringBuilder();
            while (ReadWithEnding(reader, line))
            {
                var text = ExternalLink.Replace(line.ToString(), link =>
                {
                    if (!Names(link.Groups[1].Value)) return link.Value;
                    links++;
                    return "";
                });
                if (Names(text)) left++;
                writer.Write(text);
            }
        }
        if (left > 0)
            throw new MotifPublishUnsafeException(
                "The copy still names a removed issue record in something other than a hyperlink.");
        File.Move(cut, fwDataPath, overwrite: true);
        return links;
    }

    // A line with its own ending, so the file's line breaks and byte order mark pass through unchanged.
    private static bool ReadWithEnding(StreamReader reader, StringBuilder line)
    {
        line.Clear();
        int next;
        while ((next = reader.Read()) >= 0)
        {
            line.Append((char)next);
            if (next == '\n') break;
        }
        return line.Length > 0;
    }

    private static Fields ResolveFields(LcmCache cache)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var named = metadata.GetFieldIds()
            .Where(flid => metadata.GetFieldName(flid).StartsWith(FieldPrefix, StringComparison.Ordinal) &&
                metadata.GetOwnClsName(flid) == MotifIssueSchema.DeclaringClass &&
                (CellarPropertyType)metadata.GetFieldType(flid) == CellarPropertyType.String)
            .ToList();
        int[] Of(string name) => named.Where(flid => metadata.GetFieldName(flid) == name).ToArray();
        return new Fields(Of(MotifIssueSchema.NumberField), Of(MotifIssueSchema.StatusField), Of(MotifIssueSchema.DataField),
            Of(MotifIssueSchema.ParentField), named.ToArray());
    }

    // Every record, not only the top-level ones: a person can drag an issue under another record in FieldWorks.
    private static (List<Found> Issues, List<Guid> Unnumbered) Scan(LcmCache cache, Fields fields)
    {
        var issues = new List<Found>();
        var unnumbered = new List<Guid>();
        foreach (var record in cache.ServiceLocator.GetInstance<IRnGenericRecRepository>().AllInstances())
        {
            var number = Text(cache, record, fields.Number);
            if (number.Length > 0) issues.Add(new Found(record, number));
            else if (fields.All.Any(flid => Text(cache, record, [flid]).Length > 0)) unnumbered.Add(record.Guid);
            else if (record.TypeRA?.Guid == MotifIssueSchema.RecordTypeGuid) issues.Add(new Found(record, ""));
        }
        return (issues.OrderBy(issue => issue.Number.Length).ThenBy(issue => issue.Number, StringComparer.Ordinal).ToList(), unnumbered);
    }

    private static string Text(LcmCache cache, IRnGenericRec record, int[] flids) =>
        flids.Select(flid => cache.DomainDataByFlid.get_StringProp(record.Hvo, flid)?.Text)
            .FirstOrDefault(text => !string.IsNullOrEmpty(text))?.Trim() ?? "";

    private static string[] Labels(LcmCache cache, Fields fields, IRnGenericRec record) =>
        MotifIssueData.TryParse(Text(cache, record, fields.Data), out var data, out _) && data.Values.TryGetValue("labels", out var labels)
            ? labels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

    private static IEnumerable<IStTxtPara> Paragraphs(IStText? text) => text?.ParagraphsOS.OfType<IStTxtPara>() ?? [];

    private static bool IsClosure(IStTxtPara paragraph) =>
        (paragraph.Contents?.Text ?? "").StartsWith(MotifIssueWriter.ClosurePrefix, StringComparison.Ordinal);

    // All but title, description, number, status, type and timestamps.
    private static IEnumerable<int> OtherFields(LcmCache cache, Fields fields, IRnGenericRec record)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        var allowed = new HashSet<int>(fields.Number.Concat(fields.Status))
        {
            RnGenericRecTags.kflidTitle, RnGenericRecTags.kflidDescription, RnGenericRecTags.kflidType,
            RnGenericRecTags.kflidDateCreated, RnGenericRecTags.kflidDateModified,
        };
        // Field ids below 1000 are CmObject's own: owner, class and the like.
        return metadata.GetFields(record.ClassID, true, (int)CellarPropertyTypeFilter.All)
            .Where(flid => flid >= 1000 && !allowed.Contains(flid) && !metadata.get_IsVirtual(flid))
            .ToList();
    }

    private static bool HoldsValue(LcmCache cache, ICmObject target, int flid)
    {
        var data = (ISilDataAccessManaged)cache.DomainDataByFlid;
        var hvo = target.Hvo;
        switch ((CellarPropertyType)cache.MetaDataCacheAccessor.GetFieldType(flid))
        {
            case CellarPropertyType.String:
                // An empty run (such as MotifIssueParent on a top-level issue) still serialises in XML.
                return data.get_StringProp(hvo, flid) is { } text && (!string.IsNullOrEmpty(text.Text) || text.RunCount > 0);
            case CellarPropertyType.MultiString:
            case CellarPropertyType.MultiUnicode:
                var multi = data.get_MultiStringProp(hvo, flid);
                return Enumerable.Range(0, multi.StringCount).Any(i => !string.IsNullOrEmpty(multi.GetStringFromIndex(i, out _)?.Text));
            case CellarPropertyType.Unicode:
                return !string.IsNullOrEmpty(data.get_UnicodeProp(hvo, flid));
            case CellarPropertyType.OwningAtomic:
            case CellarPropertyType.ReferenceAtomic:
                var held = data.get_ObjectProp(hvo, flid);
                return held > 0 && (OwnedText(cache, target, held) is not { } heldText || heldText.ParagraphsOS.Count > 0);
            case CellarPropertyType.OwningCollection:
            case CellarPropertyType.OwningSequence:
            case CellarPropertyType.ReferenceCollection:
            case CellarPropertyType.ReferenceSequence:
                return data.get_VecSize(hvo, flid) > 0;
            case CellarPropertyType.Integer:
                return data.get_IntProp(hvo, flid) != 0;
            case CellarPropertyType.Boolean:
                return data.get_BooleanProp(hvo, flid);
            case CellarPropertyType.Time:
                return data.get_TimeProp(hvo, flid) != 0;
            case CellarPropertyType.Guid:
                return data.get_GuidProp(hvo, flid) != Guid.Empty;
            case CellarPropertyType.GenDate:
                return !data.get_GenDateProp(hvo, flid).IsEmpty;
            default:
                return true;
        }
    }

    private static IStText? OwnedText(LcmCache cache, ICmObject owner, int hvo) =>
        cache.ServiceLocator.ObjectRepository.GetObject(hvo) is IStText text && text.Owner == owner ? text : null;

    private static void Empty(LcmCache cache, ICmObject target, int flid)
    {
        var data = (ISilDataAccessManaged)cache.DomainDataByFlid;
        var hvo = target.Hvo;
        switch ((CellarPropertyType)cache.MetaDataCacheAccessor.GetFieldType(flid))
        {
            case CellarPropertyType.String:
                data.SetString(hvo, flid, null);
                break;
            case CellarPropertyType.MultiString:
            case CellarPropertyType.MultiUnicode:
                var multi = data.get_MultiStringProp(hvo, flid);
                var writingSystems = Enumerable.Range(0, multi.StringCount).Select(i =>
                {
                    multi.GetStringFromIndex(i, out var ws);
                    return ws;
                }).ToList();
                foreach (var ws in writingSystems) data.SetMultiStringAlt(hvo, flid, ws, null);
                break;
            case CellarPropertyType.Unicode:
                data.set_UnicodeProp(hvo, flid, null);
                break;
            case CellarPropertyType.OwningAtomic:
            case CellarPropertyType.ReferenceAtomic:
                // A record's text object may not be null, only empty.
                if (OwnedText(cache, target, data.get_ObjectProp(hvo, flid)) is { } text) text.ParagraphsOS.Clear();
                else data.SetObjProp(hvo, flid, 0);
                break;
            case CellarPropertyType.OwningCollection:
            case CellarPropertyType.OwningSequence:
                while (data.get_VecSize(hvo, flid) > 0)
                    cache.ServiceLocator.ObjectRepository.GetObject(data.get_VecItem(hvo, flid, 0)).Delete();
                break;
            case CellarPropertyType.ReferenceCollection:
            case CellarPropertyType.ReferenceSequence:
                data.Replace(hvo, flid, 0, data.get_VecSize(hvo, flid), [], 0);
                break;
            case CellarPropertyType.Integer:
                data.SetInt(hvo, flid, 0);
                break;
            case CellarPropertyType.Boolean:
                data.SetBoolean(hvo, flid, false);
                break;
            case CellarPropertyType.Time:
                data.SetTime(hvo, flid, 0);
                break;
            case CellarPropertyType.Guid:
                data.SetGuid(hvo, flid, Guid.Empty);
                break;
            case CellarPropertyType.GenDate:
                data.SetGenDate(hvo, flid, default);
                break;
            default:
                throw new MotifPublishUnsafeException($"An issue holds field {flid}, which Motif cannot empty.");
        }
    }

    private static void Cut(LcmCache cache, Fields fields, IRnGenericRec record)
    {
        foreach (var flid in OtherFields(cache, fields, record))
            if (HoldsValue(cache, record, flid)) Empty(cache, record, flid);
        record.TypeRA = cache.ServiceLocator.ObjectRepository.TryGetObject(MotifIssueSchema.RecordTypeGuid, out var type)
            ? (ICmPossibility)type
            : null;

        var description = record.DescriptionOA;
        if (description is null) return;
        foreach (var paragraph in Paragraphs(description).SkipWhile(paragraph => !IsClosure(paragraph)).ToList())
            description.ParagraphsOS.Remove(paragraph);
        // The text and style stay; segments, notes, translations and tags do not.
        KeepOnly(cache, description, StTextTags.kflidParagraphs);
        foreach (var paragraph in Paragraphs(description).ToList())
            KeepOnly(cache, paragraph, StTxtParaTags.kflidContents, StParaTags.kflidStyleRules);
    }

    private static void KeepOnly(LcmCache cache, ICmObject target, params int[] kept)
    {
        var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
        foreach (var flid in metadata.GetFields(target.ClassID, true, (int)CellarPropertyTypeFilter.All))
            if (flid >= 1000 && !kept.Contains(flid) && !metadata.get_IsVirtual(flid) &&
                (CellarPropertyType)metadata.GetFieldType(flid) != CellarPropertyType.Time && HoldsValue(cache, target, flid))
                Empty(cache, target, flid);
    }
}
