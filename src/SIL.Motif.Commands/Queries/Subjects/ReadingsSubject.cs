using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Queries.Subjects;

/// <summary>The <c>readings</c> subject: one row per Reading a Trial retired, added or changed in sense resolution, read from the evidence the Trial retained.</summary>
internal static class ReadingsSubject
{
    /// <summary>The <c>--format</c> value that writes the four manifest files; <c>manifests:keep-case</c> keeps each word as measured.</summary>
    internal const string ManifestsFormat = "manifests";

    internal static bool IsManifests(string? format) =>
        format is not null && (format == ManifestsFormat || format == ManifestsFormat + ":keep-case");

    internal static CommandOutcome<JsonObject> Run(SubjectQueryRequest request, SubjectQuery query, SubjectOut? output)
    {
        var subject = ReadSubjects.Readings;
        var next = subject.Example;
        if (string.IsNullOrWhiteSpace(request.ProjectPath))
            return SubjectEngine.Refuse<JsonObject>(subject, "readings reads a Trial of a known project: give --project.", "project", [], next);
        if (!QueryState.TryParse("in", request.In, [QueryStateKind.Trial], next, out var source, out var refusal)) return CommandOutcome<JsonObject>.Refused(refusal);
        if (request.At is not null &&
            (!QueryState.TryParse("at", request.At, [QueryStateKind.Trial], next, out var at, out refusal) || at.Value != source.Value))
            return refusal is not null ? CommandOutcome<JsonObject>.Refused(refusal)
                : SubjectEngine.Refuse<JsonObject>(subject, $"--at names {request.At} but --in names {source}; a readings read has one Trial.", "at", [source.ToString()], next);
        if (request.Vs is not null && !QueryState.TryParse("vs", request.Vs, [QueryStateKind.Baseline], next, out _, out refusal))
            return CommandOutcome<JsonObject>.Refused(refusal);
        if (output is not null && IsManifests(output.Format)) return Manifests(request, query, output, source);

        var plan = SubjectEngine.Plan(subject, query);
        if (!plan.Succeeded) return CommandOutcome<JsonObject>.Refused(plan.Refusal!);
        var needed = plan.Value!.Needed;
        return TrialReadingDelta.ReadMeasured(request.ProjectPath, source.Value, new ManifestOptions(AliasCreated: false), needed.Contains("slot") || needed.Contains(GuideSubject.Column),
            request.Vs is not null, measure =>
            {
                if (needed.Contains(GuideSubject.Column) && measure.Causes?.Guides([]) is null)
                    return SubjectEngine.Refuse<JsonObject>(subject, "The Guide is read from the current Baseline's project copy, which could not be opened. Take a new Baseline.", "guide", [], next);
                if (needed.Contains(GuideSubject.Column))
                    foreach (var name in GuideSubject.Named(query.Where, GuideSubject.Column))
                        if (measure.Causes!.FindGuide(name) is { Count: 0 })
                            return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.GdrNotFound, FailureReason.NotFound,
                                $"No Grammar Guide section is named '{name}'. List the sections with: motif query guide --project <fwdata>."));
                if (needed.Contains("slot") && measure.Causes is { CanNameSlots: false })
                    return SubjectEngine.Refuse<JsonObject>(subject, "Slots are read from the current Baseline's project copy, which could not be opened. Group by entry, or take a new Baseline.", "group", [], next);
                IReadOnlyDictionary<string, string>? alerts = null;
                if (needed.Contains("alert"))
                {
                    var read = measure.Alerts.Value;
                    if (read.Result is null)
                        return SubjectEngine.Refuse<JsonObject>(subject, read.Unavailable!, "alert", [], next);
                    alerts = read.Result.ByChange;
                }
                var result = SubjectEngine.Run(plan.Value, Rows(measure, alerts, needed.Contains(GuideSubject.Column)));
                if (!result.Succeeded) return CommandOutcome<JsonObject>.Refused(result.Refusal!);
                var header = new JsonObject
                {
                    ["in"] = source.ToString(), ["at"] = source.ToString(), ["jobId"] = measure.Receipt.JobId,
                    ["counts"] = JsonSerializer.SerializeToNode(measure.Measured.Counts, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    ["limitations"] = new JsonArray([.. measure.Measured.Limitations.Select(item => (JsonNode)item)]),
                };
                if (request.Vs is not null) header["vs"] = "baseline";
                return output is null
                    ? CommandOutcome<JsonObject>.Success(SubjectEngine.Page(plan.Value, result.Value!, header))
                    : SubjectRunner.WriteOut(plan.Value, result.Value!, output, header);
            });
    }

    private static CommandOutcome<JsonObject> Manifests(SubjectQueryRequest request, SubjectQuery query, SubjectOut output, QueryState source)
    {
        var subject = ReadSubjects.Readings;
        var next = subject.Example + " --out <dir> --format manifests";
        var cut = new[] { ("where", query.Where), ("select", query.Select), ("having", query.Having), ("sort", query.Sort), ("cursor", query.Cursor) }
            .Concat(query.Group is { Count: > 0 } ? [("group", "x")] : []).FirstOrDefault(pair => !string.IsNullOrWhiteSpace(pair.Item2));
        if (cut.Item1 is not null)
            return SubjectEngine.Refuse<JsonObject>(subject, $"--format manifests writes the whole delta of the Trial; drop --{cut.Item1}.", cut.Item1, [], next);
        var keepCase = output.Format.EndsWith(":keep-case", StringComparison.Ordinal);
        return TrialReadingDelta.ReadMeasured(request.ProjectPath!, source.Value, new ManifestOptions(AliasCreated: true, KeepCase: keepCase), false,
            request.Vs is not null, measure =>
            {
                var measured = measure.Measured;
                if (measured.Unmeasured.Count > 0)
                    return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.TrialCheckIncomplete, FailureReason.Refused,
                        $"{measured.Unmeasured.Count} forms were not measured on both sides or have no complete Reading identity " +
                        "(" + string.Join(", ", measured.Limitations) + "), so a manifest would not enumerate the whole delta."));
                ReadingManifestSet set;
                try { set = ReadingManifestSetWriter.Write(output.Path, measured.Forms, measure.Receipt.JobId, measure.Aliases, keepCase); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return CommandOutcome<JsonObject>.Refused(new Refusal(RefusalCodes.TrialDeltaManifestUnwritable, FailureReason.InvalidArgument,
                        $"The manifests could not be written to '{output.Path}': {exception.Message}"));
                }
                return CommandOutcome<JsonObject>.Success(Receipt(set, measure));
            });
    }

    private static JsonObject Receipt(ReadingManifestSet set, TrialReadingDelta.TrialMeasure measure) => new()
    {
        ["dir"] = set.Directory,
        ["jobId"] = measure.Receipt.JobId,
        ["reportId"] = measure.Receipt.ReportId,
        ["reportDigest"] = measure.Receipt.ReportDigest,
        ["counts"] = JsonSerializer.SerializeToNode(measure.Measured.Counts, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        ["manifests"] = new JsonArray([.. set.Manifests.Select(item => (JsonNode)new JsonObject
            { ["kind"] = item.Kind, ["path"] = item.Path, ["rows"] = item.Rows, ["readings"] = item.Readings, ["sha256"] = item.Sha256 })]),
        ["remapped"] = new JsonObject
            { ["path"] = set.Remapped.Path, ["rows"] = set.Remapped.Rows, ["readings"] = set.Remapped.Readings, ["digest"] = set.Remapped.Digest },
        ["senseChanges"] = new JsonObject
            { ["path"] = set.SenseChanges.Path, ["rows"] = set.SenseChanges.Rows, ["pairs"] = set.SenseChanges.Pairs, ["digest"] = set.SenseChanges.Digest },
    };

    /// <summary>Every row of the Trial's delta: a row per retired Reading, per added Reading and per sense change.</summary>
    internal static IEnumerable<SubjectRow> Rows(TrialReadingDelta.TrialMeasure measure, IReadOnlyDictionary<string, string>? alerts = null, bool withGuide = false)
    {
        foreach (var form in measure.Measured.Forms)
        {
            var changes = new JsonArray([.. form.Classes.Order(StringComparer.Ordinal).Select(item => (JsonNode)item)]);
            var index = 0;
            foreach (var (readings, retired) in new[] { (form.Retired, true), (form.Added, false) })
            {
                var other = (retired ? form.Added : form.Retired).Select(item => item.Signature).ToArray();
                var ordered = readings.OrderBy(item => ReadingManifestFormat.Key(item.Signature), StringComparer.Ordinal).ToArray();
                var mechanisms = ReadingMechanisms.ClassifyWithChange([.. ordered.Select(item => item.Signature)], other, retired, form.EntryMerges);
                for (var i = 0; i < ordered.Length; i++)
                    yield return Row(form, changes, ordered[i].Signature, ordered[i].Count, retired ? "retired" : "added", mechanisms[i].Mechanism, null, null, ++index, measure, alerts, withGuide);
            }
            foreach (var (before, after, count) in form.SenseChanges ?? [])
                yield return Row(form, changes, after, count, null, null, before, after, ++index, measure, alerts, withGuide);
        }
    }

    private static SubjectRow Row(ReadingDeltaForm form, JsonArray changes, SIL.Motif.Contract.HandAnalysis.ReadingSignature signature, long count,
        string? side, string? mechanism, SIL.Motif.Contract.HandAnalysis.ReadingSignature? before, SIL.Motif.Contract.HandAnalysis.ReadingSignature? after,
        int index, TrialReadingDelta.TrialMeasure measure, IReadOnlyDictionary<string, string>? alerts, bool withGuide)
    {
        var changeId = before is null ? ReadingChangeIds.Of(form.Word, side!, signature) : ReadingChangeIds.OfSense(form.Word, before, after!);
        static JsonNode? Node(SIL.Motif.Contract.HandAnalysis.ReadingSignature? item) =>
            item is null ? null : JsonNode.Parse(ReadingManifestFormat.ToElement(item).GetRawText());
        var entries = signature.Morphemes.Select(morph => morph.EntryId ?? "").ToArray();
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
        {
            ["word"] = form.Word, ["case"] = form.CaseKey, ["signature"] = Node(signature), ["count"] = count, ["side"] = side, ["bucket"] = side ?? "sense",
            ["change"] = changes.DeepClone(), ["mechanism"] = mechanism, ["sense-before"] = Node(before), ["sense-after"] = Node(after),
            ["change-id"] = changeId,
            ["group"] = before is null ? ReadingChangeIds.GroupOf(side!, signature) : ReadingChangeIds.GroupOfSense(before, after!),
            ["alert"] = alerts?.GetValueOrDefault(changeId),
            ["morph"] = new JsonArray([.. entries.Select(item => (JsonNode)item)]),
            ["entry"] = new JsonArray([.. entries.Distinct(StringComparer.Ordinal).Select(item => (JsonNode)item)]),
        };
        var flats = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["signature"] = [string.Join(" + ", entries)],
            ["sense-before"] = before is null ? [] : [ReadingManifestFormat.Key(before)],
            ["sense-after"] = after is null ? [] : [ReadingManifestFormat.Key(after)],
            ["slot"] = measure.Causes is null ? [] : Slots(signature, measure.Causes),
        };
        if (withGuide && measure.Causes?.Guides(signature.Morphemes.SelectMany(morph => new[] { morph.EntryId, morph.MsaId, morph.AllomorphId, morph.SenseId }).OfType<string>().Distinct(StringComparer.Ordinal)) is { } sections)
        {
            values["guide"] = new JsonArray([.. sections.Select(section => (JsonNode)GuideSubject.Cell(section))]);
            flats["guide"] = [.. sections.SelectMany(section => section.Number.Length > 0 ? new[] { section.CanonicalIdText, section.Number } : [section.CanonicalIdText])];
        }
        return new SubjectRow($"{form.Word}\0{form.CaseKey}\0{side}\0{index:D6}", values, flats);
    }

    // The distinct slots the Reading's affixes fill; a stem names none.
    private static IReadOnlyList<string> Slots(SIL.Motif.Contract.HandAnalysis.ReadingSignature signature, IReadingCauseSource source)
    {
        var seen = new List<string>();
        foreach (var morph in signature.Morphemes.Where(item => !item.IsStem))
        {
            var slots = morph.MsaId is { } msa ? source.Slots(msa) : null;
            if (slots is null || slots.Count == 0) seen.Add(slots is null ? ReadingDeltaGroupings.UnknownMsa : ReadingDeltaGroupings.NoSlot);
            else seen.AddRange(slots.Select(slot => slot.Id));
        }
        return [.. seen.Distinct(StringComparer.Ordinal)];
    }
}
