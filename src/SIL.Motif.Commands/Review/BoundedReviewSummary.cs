using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands.Review;

/// <summary>Where a field referenced by a Trial page or refusal actually lives.</summary>
internal enum SummaryFieldLocation
{
    InSummaryJson,
    FullReportOnly,
}

/// <summary>
/// Owns the bounded projection of a saved Trial report into <c>motif.trial.summary.v1</c> and the single table
/// saying which fields appear in that summary versus only in the full report export.
/// </summary>
internal static class BoundedReviewSummary
{
    internal sealed record SummaryBudget(
        int MaxBytes,
        int WordLimit,
        int NamedSets = 5,
        int MaxFeatureChanges = 10,
        int MaxDroppedForms = 5,
        int MaxLaterDeclarations = 10,
        int MaxFallbackCodes = 10,
        int MaxTextLength = 200)
    {
        internal static SummaryBudget Default(int wordLimit) => new(ProposalTrialRequest.BudgetBytes, wordLimit);
    }

    internal sealed record BoundedSummary(string? Json, Refusal? Refusal);

    internal sealed record DeltaFacts(
        ReadingDeltaCounts Counts,
        IReadOnlyList<string> Changed,
        IReadOnlyList<string> Gained,
        bool? ComparisonComplete,
        TrialPartialLosses? PartialLosses);

    // Letters of every script are written as they are, so a word costs its own size.
    internal static readonly JsonSerializerOptions Written = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Dictionary<string, SummaryFieldLocation> FieldLocations = new(StringComparer.Ordinal)
    {
        ["affected"] = SummaryFieldLocation.InSummaryJson,
        ["alerts.rows"] = SummaryFieldLocation.InSummaryJson,
        ["droppedGrammar"] = SummaryFieldLocation.InSummaryJson,
        ["hermitCrabDrops"] = SummaryFieldLocation.InSummaryJson,
        ["declaredGate"] = SummaryFieldLocation.InSummaryJson,
        ["retirementAttestation"] = SummaryFieldLocation.InSummaryJson,
        ["lossDeclarations"] = SummaryFieldLocation.InSummaryJson,
        ["laterDeclarations"] = SummaryFieldLocation.InSummaryJson,
        ["untrackedDeclaredWords"] = SummaryFieldLocation.InSummaryJson,
        ["unmatchedLostReadingLines"] = SummaryFieldLocation.InSummaryJson,
        ["canary"] = SummaryFieldLocation.InSummaryJson,
        ["build"] = SummaryFieldLocation.InSummaryJson,
        ["sizeGuidance"] = SummaryFieldLocation.InSummaryJson,

        ["meaningLosses"] = SummaryFieldLocation.FullReportOnly,
        ["affected.fallbacks"] = SummaryFieldLocation.FullReportOnly,
        ["losses"] = SummaryFieldLocation.FullReportOnly,
        ["gate.holds"] = SummaryFieldLocation.FullReportOnly,
        ["gate.expectedLosses"] = SummaryFieldLocation.FullReportOnly,
        ["gate.unexpectedLosses"] = SummaryFieldLocation.FullReportOnly,
        ["heldWords"] = SummaryFieldLocation.FullReportOnly,
        ["doubledWords"] = SummaryFieldLocation.FullReportOnly,
        ["splitListedWords"] = SummaryFieldLocation.FullReportOnly,
        ["openWords"] = SummaryFieldLocation.FullReportOnly,
        ["stoppedWords"] = SummaryFieldLocation.FullReportOnly,
        ["expectedCappedWords"] = SummaryFieldLocation.FullReportOnly,
        ["declaredCappedButParsed"] = SummaryFieldLocation.FullReportOnly,
        ["gainTargets"] = SummaryFieldLocation.FullReportOnly,
        ["changeFacts"] = SummaryFieldLocation.FullReportOnly,
        ["expectedWorkReason"] = SummaryFieldLocation.FullReportOnly,
        ["unusedWorkReason"] = SummaryFieldLocation.FullReportOnly,
        ["expectedSplitListedReason"] = SummaryFieldLocation.FullReportOnly,
        ["unusedSplitListedReason"] = SummaryFieldLocation.FullReportOnly,
        ["lossDeclarations.startTime"] = SummaryFieldLocation.FullReportOnly,
        ["laterDeclarations.lines"] = SummaryFieldLocation.FullReportOnly,
    };

    private static readonly string[] AffectedKeepKeys =
    [
        "scope", "universe", "count", "universeWords", "digest", "budgetWords", "noBaselineRow",
        "repairedBaselineRows", "gateWords", "marks", "screen", "screenCost", "maxWords",
        "wholeCorpusReason", "wholeCorpusOperationId",
    ];

    private static readonly string[] AffectedClipKeys =
    [
        "wholeCorpusDetail", "unmeasuredReason", "screenDetail",
    ];

    /// <summary>Returns whether <paramref name="field"/> is carried in summary JSON or only in the full report.</summary>
    internal static SummaryFieldLocation LocationOf(string field) =>
        FieldLocations.TryGetValue(field, out var location)
            ? location
            : throw new ArgumentOutOfRangeException(nameof(field), field, "Unknown summary field location.");

    /// <summary>Human-readable location hint matching <see cref="LocationOf"/>.</summary>
    internal static string WhereIs(string field) => LocationOf(field) switch
    {
        SummaryFieldLocation.InSummaryJson => "with --json",
        SummaryFieldLocation.FullReportOnly => "in the full report (--out <file.jsonl> --select report)",
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "Unknown summary field location."),
    };

    /// <summary>Projects <paramref name="result"/> into a bounded summary JSON or a budget refusal.</summary>
    internal static BoundedSummary Project(
        TrialReviewResult result,
        AlertRead? alerts,
        DeltaFacts? facts,
        TrialPage.Source? page,
        string? coverageNotice,
        ProposalTrialRequest? request,
        SummaryBudget budget,
        string? savedReportId = null)
    {
        var whole = JsonNode.Parse(JsonSerializer.Serialize(result, ReviewJson.Options))!.AsObject();
        if (result is not AvailableTrialResult available) return new(whole.ToJsonString(), null);
        var report = whole["report"]!.AsObject();
        var pins = report["pins"]?.AsObject();
        var summary = new JsonObject
        {
            ["schema"] = "motif.trial.summary.v1",
            ["state"] = whole["state"]?.DeepClone(),
            ["proposalId"] = pins?["proposalId"]?.DeepClone(),
            ["jobId"] = pins?["trialJobId"]?.DeepClone(),
            ["reportId"] = report["reportId"]?.DeepClone(),
            ["reportDigest"] = report["reportDigest"]?.DeepClone(),
            ["pins"] = new JsonObject
            {
                ["proposalId"] = pins?["proposalId"]?.DeepClone(),
                ["intentDigest"] = pins?["intentDigest"]?.DeepClone(),
                ["trialJobId"] = pins?["trialJobId"]?.DeepClone(),
                ["baselineSemanticDigest"] = pins?["baselineToken"]?["semanticSnapshotDigest"]?.DeepClone(),
            },
            ["freshness"] = report["freshness"]?.DeepClone(),
            ["gate"] = GateSummaryOf(report["gate"] as JsonObject, budget.NamedSets),
        };
        foreach (var key in new[] { "jobStatus", "exportPath", "exportSha256", "latestWorkingSetTrial" })
            if (whole[key] is { } value) summary[key] = value.DeepClone();
        var sizeGuidanceNode = whole["sizeGuidance"] as JsonObject;
        void ApplySizeGuidance(int maxDrafts, int maxText)
        {
            summary.Remove("sizeGuidance");
            if (sizeGuidanceNode is not null && maxDrafts >= 0)
                summary["sizeGuidance"] = BriefSizeGuidance(sizeGuidanceNode, maxDrafts, maxText);
        }
        ApplySizeGuidance(5, Math.Min(budget.MaxTextLength, 80));
        if (available.Report.StoppedUnheldLine() is { } unheld)
            summary["applyWillRefuse"] = unheld.Contains("motif ", StringComparison.Ordinal)
                ? unheld
                : DroppedGrammar.Cut(unheld, budget.MaxTextLength * 2);
        if (facts?.ComparisonComplete is { } comparisonComplete) summary["comparisonComplete"] = comparisonComplete;
        summary["next"] = new JsonArray(
            JsonValue.Create("motif proposal trial --project <fwdata> " + pins?["proposalId"] + " --job " + pins?["trialJobId"] + " --out <file.jsonl> --select report"));
        if (available.Report.DroppedGrammar is { } dropped)
            summary["droppedGrammar"] = BriefDroppedGrammar(dropped, budget.MaxTextLength);
        if (available.Report.HermitCrabDrops is { } unreadable)
            summary["hermitCrabDrops"] = ProjectionJson.ToNode(unreadable with
            {
                Introduced = unreadable.Introduced.Take(budget.MaxDroppedForms).ToArray(),
                Omitted = unreadable.Omitted + Math.Max(0, unreadable.Introduced.Count - budget.MaxDroppedForms),
            });
        var steps = summary["next"]!.AsArray();
        foreach (var step in DroppedGrammarSteps(available.Report).Reverse())
            steps.Insert(0, JsonValue.Create(step));
        if (report["summary"]?["wordsInNoText"] is { } inNoText) summary["wordsInNoText"] = inNoText.DeepClone();
        if (report["summary"]?["parseReuse"] is JsonObject parseReuse) summary["parseReuse"] = BriefParseReuse(parseReuse, budget.MaxTextLength);
        if (report["affected"] is JsonObject affected) summary["affected"] = BriefAffected(affected, budget);
        if (report["canary"] is { } canary) summary["canary"] = canary.DeepClone();
        if (report["build"] is { } build) summary["build"] = build.DeepClone();
        if (report["declaredGate"] is JsonObject declaredGate) summary["declaredGate"] = FirstSetsOf(declaredGate, budget.NamedSets);
        if (report["losses"]?["retirementAttestation"] is JsonObject attestation)
            summary["retirementAttestation"] = BriefAttestation(attestation, budget.NamedSets);
        // Flags only: the reason itself is read in the whole report.
        if (report["expectedWorkReason"] is not null) summary["workRiseDeclared"] = true;
        if (report["unusedWorkReason"] is not null) summary["workDeclarationUnused"] = true;
        if (report["expectedSplitListedReason"] is not null) summary["splitListedDeclared"] = true;
        if (report["unusedSplitListedReason"] is not null) summary["splitListedDeclarationUnused"] = true;
        if (report["lossDeclarations"] is JsonObject declarations)
            summary["lossDeclarations"] = new JsonObject
            {
                ["startTime"] = (declarations["startTime"] as JsonArray)?.Count ?? 0,
                ["afterTrial"] = (declarations["afterTrial"] as JsonArray)?.Count ?? 0,
                ["afterTrialExcused"] = (declarations["afterTrialExcused"] as JsonArray)?.Count ?? 0,
                ["afterTrialRefused"] = (declarations["afterTrialRefused"] as JsonArray)?.Count ?? 0,
                ["declaredUtc"] = declarations["declaredUtc"]?.DeepClone(),
            };
        // A mistyped line shows here; the report lists them all.
        if (report["losses"]?["unmatchedLostReadingLines"] is JsonArray { Count: > 0 } unmatched)
            summary["unmatchedLostReadingLines"] = new JsonObject
            {
                ["count"] = unmatched.Count,
                ["first"] = new JsonArray(unmatched.Take(5).Select(line => line?.DeepClone()).ToArray()),
            };
        // Counted here and listed whole in the report: the lines could crowd the summary out of its budget.
        if (report["laterDeclarations"] is JsonArray later)
            AddLaterDeclarations(summary, later, budget.MaxLaterDeclarations);
        // Counted and sampled here; the report lists all declared words that sit outside every kept word set.
        if (report["summary"]?["wordforms"]?["untrackedDeclaredWords"] is JsonArray { Count: > 0 } untrackedDeclared)
            summary["untrackedDeclaredWords"] = new JsonObject
            {
                ["count"] = untrackedDeclared.Count,
                ["first"] = new JsonArray(untrackedDeclared.Take(10).Select(word => word?.DeepClone()).ToArray()),
            };
        var gate = report["gate"] as JsonObject;
        foreach (var name in (string[])["totalSeconds", "phases", "parserWaitSeconds", "beforeParsedAgain"])
            if (whole[name] is { } times) summary[name] = times.DeepClone();
        int Count(JsonNode? node) => node is JsonArray array ? array.Count : 0;
        var openRecorded = report["openWords"] is not null || report["openWaivedWords"] is not null;
        summary["counts"] = new JsonObject
        {
            ["lost"] = gate?["lostWords"]?.DeepClone(),
            ["unexpectedLosses"] = Count(gate?["unexpectedLosses"]),
            ["expectedLosses"] = Count(gate?["expectedLosses"]),
            ["stopped"] = report["stoppedWordsTotal"]?.GetValue<long>() ?? Count(report["stoppedWords"]),
            ["held"] = Count(report["heldWords"]),
            ["heldWaived"] = Count(report["heldWaivedWords"]),
            ["doubled"] = Count(report["doubledWords"]),
            ["splitListed"] = Count(report["splitListedWords"]),
            ["open"] = openRecorded ? Count(report["openWords"]) : null,
            ["openWaived"] = openRecorded ? Count(report["openWaivedWords"]) : null,
            ["noLongerOpen"] = Count(report["declaredOpenButRead"]),
            ["incomplete"] = report["summary"]?["incomplete"]?.DeepClone(),
            ["flags"] = report["summary"]?["flags"]?.DeepClone(),
        };
        if (facts is not null && summary["counts"] is JsonObject counted)
        {
            counted["changed"] = facts.Counts.Changed;
            counted["gained"] = facts.Counts.Gained;
            counted["newReadings"] = facts.Counts.AddedReadings;
            counted["unmeasured"] = facts.Counts.Unmeasured;
        }
        if (summary["counts"] is JsonObject partialCounts)
        {
            if (report["losses"]?["partialLosses"] is JsonObject partialLosses)
            {
                partialCounts["partialLosses"] = partialLosses["wordCount"]?.DeepClone();
                partialCounts["undeclaredPartialLosses"] = partialLosses["undeclaredWordCount"]?.DeepClone();
            }
            else if (facts?.PartialLosses is { } fallbackPartial)
            {
                partialCounts["partialLosses"] = fallbackPartial.WordCount;
                partialCounts["undeclaredPartialLosses"] = fallbackPartial.UndeclaredWordCount;
            }
        }
        var partialSource = available.Report.Losses?.PartialLosses ?? facts?.PartialLosses;
        void ApplyAdvisory(int maxAdvisory)
        {
            if (summary["counts"] is JsonObject advisoryCounts)
            {
                advisoryCounts.Remove("featureOnlyChanges");
                advisoryCounts.Remove("allomorphOnlyChanges");
                advisoryCounts.Remove("senseReducedChanges");
                if (partialSource?.FeatureOnly is { } restated)
                    advisoryCounts["featureOnlyChanges"] = FeatureOnlyOf(restated, maxAdvisory);
                if (partialSource?.AllomorphOnly is { } allomorphOnly)
                    advisoryCounts["allomorphOnlyChanges"] = AllomorphOnlyOf(allomorphOnly, maxAdvisory);
                if (partialSource?.SenseReduced is { } senseReduced)
                    advisoryCounts["senseReducedChanges"] = SenseReducedOf(senseReduced, maxAdvisory);
            }
        }
        ApplyAdvisory(budget.MaxFeatureChanges);
        JsonArray? alertRows = null;
        var alertRead = alerts ?? new AlertRead(null, "The Alerts are not raised for this answer; read them with proposal trial.");
        summary = WithAlertsFirst(summary, AlertsOf(alertRead, out alertRows, budget.MaxFeatureChanges));
        if (coverageNotice is not null) summary["coverageNotice"] = coverageNotice;
        var headerBytes = Bytes(summary, budget);
        if (headerBytes > budget.MaxBytes)
        {
            // Shrink advisory change lists and guidance before touching audit details or refusing as over budget.
            for (var maxAdvisory = budget.MaxFeatureChanges / 2; headerBytes > budget.MaxBytes;)
            {
                ApplyAdvisory(maxAdvisory);
                ApplySizeGuidance(Math.Min(maxAdvisory, 2), 40);
                summary = WithAlertsFirst(summary, AlertsOf(alertRead, out alertRows, maxAdvisory));
                headerBytes = Bytes(summary, budget);
                if (maxAdvisory == 0) break;
                maxAdvisory = maxAdvisory / 2;
            }
            if (headerBytes > budget.MaxBytes && summary.Remove("sizeGuidance"))
                headerBytes = Bytes(summary, budget);
        }
        if (headerBytes > budget.MaxBytes && report["affected"]?["audit"] is JsonObject rawAudit &&
            summary["affected"] is JsonObject summaryAffected)
        {
            var initialMissed = (rawAudit["missedWords"] as JsonArray)?.Count ?? 0;
            for (var maxMissed = Math.Min(initialMissed / 2, initialMissed); headerBytes > budget.MaxBytes;)
            {
                summaryAffected["audit"] = BriefAudit(rawAudit, budget, maxMissed);
                headerBytes = Bytes(summary, budget);
                if (maxMissed == 0) break;
                maxMissed = maxMissed / 2;
            }
            if (headerBytes > budget.MaxBytes)
            {
                summaryAffected.Remove("audit");
                headerBytes = Bytes(summary, budget);
            }
        }
        if (headerBytes > budget.MaxBytes)
        {
            var biggest = summary.Where(pair => pair.Key is not ("counts" or "pins" or "gate"))
                .OrderByDescending(pair => pair.Value is null ? 0 : pair.Value.ToJsonString().Length)
                .First().Key;
            return new(null, OverBudget(biggest, headerBytes, request, savedReportId, budget.MaxBytes));
        }
        var lists = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["unexpectedLosses"] = Words(gate?["unexpectedLosses"]),
            ["stopped"] = Words(report["stoppedWords"]),
            ["lost"] = Words(report["losses"]?["newNoParseWords"])
                .Concat(Words(report["losses"]?["newApprovedLossWords"]))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            ["held"] = Words(report["heldWords"]),
            ["doubled"] = Words(report["doubledWords"]),
            ["splitListed"] = Words(report["splitListedWords"]),
        };
        if (openRecorded) lists["open"] = Words(report["openWords"]);
        lists["noLongerOpen"] = Words(report["declaredOpenButRead"]);
        if (facts is not null)
        {
            lists["changed"] = [.. facts.Changed];
            lists["gained"] = [.. facts.Gained];
        }
        var shown = lists.ToDictionary(pair => pair.Key, pair => Math.Min(budget.WordLimit, pair.Value.Count), StringComparer.Ordinal);
        JsonObject Top(Func<string, int> count)
        {
            var top = new JsonObject();
            foreach (var (name, words) in lists)
                top[name] = new JsonObject
                {
                    ["words"] = new JsonArray(words.Take(count(name)).Select(word => (JsonNode?)JsonValue.Create(word)).ToArray()),
                    ["omitted"] = TotalOf(name, words.Count, facts, report["stoppedWordsTotal"]?.GetValue<long>()) - count(name),
                };
            return top;
        }
        if (page is not null)
        {
            summary["top"] = Top(_ => 0);
            FitPage(summary, page, available.Report.Pins.ProposalId, budget.MaxBytes);
        }
        while (true)
        {
            summary["top"] = Top(name => shown[name]);
            var json = summary.ToJsonString(Written);
            var byteCount = Encoding.UTF8.GetByteCount(json);
            if (byteCount <= budget.MaxBytes)
            {
                // The Alert rows are never cut and are outside the budget; everything else fits it.
                if (alertRows is not null) summary["alerts"]!["rows"] = alertRows;
                return new(summary.ToJsonString(Written), null);
            }
            var longest = shown.OrderByDescending(pair => pair.Value).First();
            if (longest.Value == 0)
            {
                if (summary.Remove("sizeGuidance")) continue;
                if (summary.Remove("page")) continue;
                return new(null, OverBudget("top", byteCount, request, savedReportId, budget.MaxBytes));
            }
            shown[longest.Key] = longest.Value / 2;
        }
    }

    /// <summary>Builds a budget refusal repeating the caller's selector and declaration flags.</summary>
    internal static Refusal OverBudget(string field, int bytes, ProposalTrialRequest? request, string? savedReportId = null,
        int maxBytes = ProposalTrialRequest.BudgetBytes)
    {
        var command = new StringBuilder("motif proposal trial --project <fwdata> ");
        command.Append(request?.ProposalId ?? "<proposalId>");
        if (!string.IsNullOrWhiteSpace(request?.JobId)) command.Append(" --job ").Append(request.JobId);
        if (!string.IsNullOrWhiteSpace(request?.ReportId)) command.Append(" --report ").Append(request.ReportId);
        if (request?.RefreshReport == true) command.Append(" --refresh-report");
        if (request?.ExpectLoss is not null) command.Append(" --expect-loss <file>");
        if (request?.ExpectGoldDoubled is not null) command.Append(" --expect-gold-doubled <file>");
        if (request?.ExpectCapped is not null) command.Append(" --expect-capped <file>");
        if (request?.ExpectOpen is not null) command.Append(" --expect-open <file>");
        if (request?.ExpectLostReading is not null) command.Append(" --expect-lost-reading <file>");
        if (request?.ExpectWork is not null) command.Append(" --expect-work <reason>");
        if (request?.ExpectSplitListed is not null) command.Append(" --expect-split-listed <reason>");
        if (request?.ExpectDeclaredSets is not null) command.Append(" --expect-declared-sets <digest>");
        command.Append(" --out <file.jsonl> --select report");
        var message = $"The answer holds {bytes} bytes in '{field}', over the {maxBytes} byte budget, and no list is ever cut. " +
            $"Write it to a file with: {command}";
        if (request?.RefreshReport == true && !string.IsNullOrWhiteSpace(savedReportId))
            message += $" The refresh already saved report {savedReportId}; pass --report {savedReportId} instead of --refresh-report to write it without refreshing again.";
        return new(RefusalCodes.TrialSummaryOverBudget, FailureReason.Refused, message,
            new Dictionary<string, string> { ["field"] = field, ["bytes"] = bytes.ToString(), ["budget"] = maxBytes.ToString() });
    }

    /// <summary>The summary's alerts block with the rows held apart, so the budget need not count them.</summary>
    internal static JsonObject AlertsOf(AlertRead read, out JsonArray? rows, int? featureChangesLimit = null)
    {
        rows = null;
        if (read.Result is not { } result) return new JsonObject { ["status"] = "unavailable", ["reason"] = read.Unavailable };
        var summary = result.Alerts.Summary;
        rows = new JsonArray([.. result.Alerts.Rows.Select(alert =>
        {
            var row = new JsonObject { ["word"] = alert.Word, ["changeId"] = alert.ChangeId, ["group"] = alert.Group, ["kind"] = alert.Kind };
            if (alert.Mechanism is not null) row["mechanism"] = alert.Mechanism;
            return (JsonNode)row;
        })]);
        var alerts = new JsonObject
        {
            ["status"] = "available",
            ["regressions"] = summary.Regressions,
            ["total"] = summary.Total,
            ["kinds"] = new JsonObject([.. summary.Kinds.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)JsonValue.Create(pair.Value)))]),
            ["doubled"] = new JsonObject
            {
                ["words"] = summary.DoubledWords,
                ["parsedBefore"] = summary.ParsedBefore,
                ["share"] = summary.DoubledShare,
                ["slop"] = summary.Slop,
            },
        };
        if (summary.FeatureChanges is { Count: > 0 } featureChanges)
        {
            var shown = featureChangesLimit is { } cap ? featureChanges.Take(cap) : featureChanges;
            alerts["featureChanges"] = new JsonArray([.. shown.Select(item => (JsonNode)new JsonObject
            {
                ["morpheme"] = item.Morpheme,
                ["feature"] = item.Feature,
                ["value"] = item.Value,
                ["change"] = item.Change,
                ["count"] = item.Count,
                ["exampleWord"] = item.ExampleWord,
            })]);
            if (featureChangesLimit is { } max && featureChanges.Count > max)
                alerts["featureChangesOmitted"] = featureChanges.Count - max;
        }
        return alerts;
    }

    private static JsonObject BriefSizeGuidance(JsonObject guidance, int maxDrafts, int maxText)
    {
        var brief = new JsonObject();
        if (guidance["runningWordsChanged"] is { } words) brief["runningWordsChanged"] = words.DeepClone();
        if (guidance["runningWordsFrom"] is { } from) brief["runningWordsFrom"] = from.DeepClone();
        if (guidance["largestOpenIssue"] is JsonObject largest)
        {
            var title = largest["title"]?.GetValue<string>() ?? "";
            brief["largestOpenIssue"] = new JsonObject
            {
                ["id"] = largest["id"]?.DeepClone(),
                ["size"] = largest["size"]?.DeepClone(),
                ["title"] = DroppedGrammar.Cut(title, maxText),
            };
        }
        if (guidance["finishedDrafts"] is JsonArray { Count: > 0 } drafts)
        {
            var shown = new JsonArray();
            var limit = Math.Min(maxDrafts, drafts.Count);
            for (var i = 0; i < limit; i++)
            {
                if (drafts[i] is not JsonObject item) continue;
                shown.Add(new JsonObject
                {
                    ["draftName"] = DroppedGrammar.Cut(item["draftName"]?.GetValue<string>() ?? "", maxText),
                    ["proposalId"] = item["proposalId"]?.DeepClone(),
                    ["label"] = DroppedGrammar.Cut(item["label"]?.GetValue<string>() ?? "", maxText),
                    ["operationCount"] = item["operationCount"]?.DeepClone(),
                });
            }
            if (shown.Count > 0) brief["finishedDrafts"] = shown;
            var omitted = drafts.Count - shown.Count;
            if (omitted > 0) brief["finishedDraftsOmitted"] = omitted;
        }
        return brief;
    }

    private static JsonObject BriefAffected(JsonObject affected, SummaryBudget budget)
    {
        var brief = new JsonObject();
        foreach (var key in AffectedKeepKeys)
            if (affected.ContainsKey(key)) brief[key] = affected[key]?.DeepClone();
        foreach (var key in AffectedClipKeys)
        {
            if (affected[key] is JsonValue value && value.TryGetValue<string>(out var text))
                brief[key] = DroppedGrammar.Cut(text, budget.MaxTextLength);
            else if (affected.ContainsKey(key))
                brief[key] = affected[key]?.DeepClone();
        }
        if (affected["audit"] is JsonObject audit)
            brief["audit"] = BriefAudit(audit, budget, maxMissedWords: (audit["missedWords"] as JsonArray)?.Count ?? 0);
        if (affected["fallbacks"] is JsonArray fallbacks)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var entry in fallbacks)
            {
                var code = entry?["code"] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0
                    ? text : "unknown";
                counts[code] = counts.TryGetValue(code, out var existing) ? existing + 1 : 1;
            }
            var ordered = counts
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .ToArray();
            var kept = ordered
                .Take(budget.MaxFallbackCodes)
                .OrderBy(pair => pair.Key, StringComparer.Ordinal);
            var byCode = new JsonObject();
            foreach (var (code, count) in kept)
            {
                var key = DroppedGrammar.Cut(code, budget.MaxTextLength) ?? code;
                byCode[key] = byCode[key] is JsonValue existing && existing.TryGetValue<int>(out var prev)
                    ? prev + count
                    : count;
            }
            brief["fallbackCount"] = fallbacks.Count;
            brief["fallbacksByCode"] = byCode;
            brief["fallbacksOmitted"] = fallbacks.Count;
            if (ordered.Length > budget.MaxFallbackCodes)
            {
                var rest = ordered.Skip(budget.MaxFallbackCodes).ToArray();
                brief["otherFallbackCodes"] = rest.Length;
                brief["otherFallbackCount"] = rest.Sum(pair => pair.Value);
            }
        }
        return brief;
    }

    private static JsonObject BriefAudit(JsonObject audit, SummaryBudget budget, int maxMissedWords)
    {
        var brief = new JsonObject();
        foreach (var key in new[] { "setSize", "universeWords", "screenSeconds", "missedCount", "class", "backend", "digest" })
            if (audit.ContainsKey(key)) brief[key] = audit[key]?.DeepClone();
        if (audit["noScreenReason"] is JsonValue reasonValue && reasonValue.TryGetValue<string>(out var reason))
            brief["noScreenReason"] = DroppedGrammar.Cut(reason, budget.MaxTextLength);
        else if (audit.ContainsKey("noScreenReason"))
            brief["noScreenReason"] = audit["noScreenReason"]?.DeepClone();
        if (audit["missedWords"] is JsonArray missedWords)
        {
            var keptCount = Math.Max(0, Math.Min(maxMissedWords, missedWords.Count));
            var omitted = missedWords.Count - keptCount;
            if (keptCount > 0)
            {
                brief["missedWords"] = new JsonArray(missedWords.Take(keptCount).Select(item =>
                    item is JsonValue value && value.TryGetValue<string>(out var word)
                        ? (JsonNode?)JsonValue.Create(DroppedGrammar.Cut(word, budget.MaxTextLength))
                        : item?.DeepClone()).ToArray());
            }
            if (omitted > 0) brief["missedWordsOmitted"] = omitted;
        }
        else if (audit.ContainsKey("missedWords"))
        {
            brief["missedWords"] = audit["missedWords"]?.DeepClone();
        }
        return brief;
    }

    private static void AddLaterDeclarations(JsonObject summary, JsonArray later, int maxEntries)
    {
        var entries = new JsonArray(later.Take(maxEntries).Select(item => (JsonNode?)new JsonObject
        {
            ["kind"] = item!["kind"]?.DeepClone(),
            ["declaredBy"] = item["declaredBy"]?.DeepClone(),
            ["declaredUtc"] = item["declaredUtc"]?.DeepClone(),
            ["words"] = (item["lines"] as JsonArray)?.Count ?? 0,
            ["notMeasured"] = (item["notMeasured"] as JsonArray)?.Count ?? 0,
        }).ToArray());
        summary["laterDeclarations"] = entries;
        if (later.Count > maxEntries)
        {
            summary["laterDeclarationsCount"] = later.Count;
            summary["laterDeclarationsOmitted"] = later.Count - maxEntries;
        }
    }

    private static JsonObject GateSummaryOf(JsonObject? gate, int namedSets)
    {
        var node = new JsonObject { ["state"] = gate?["state"]?.DeepClone(), ["reason"] = gate?["reason"]?.DeepClone() };
        if (gate?["unlistedWordSets"] is JsonArray { Count: > 0 } unlistedSets)
        {
            node["unlistedWordSetsCount"] = unlistedSets.Count;
            node["unlistedWordSets"] = new JsonArray([.. unlistedSets.Take(namedSets).Select(item => item?.DeepClone())]);
            if (unlistedSets.Count > namedSets) node["unlistedWordSetsOmitted"] = unlistedSets.Count - namedSets;
        }
        if (gate?["unregisteredWordSets"] is JsonArray { Count: > 0 } unregisteredSets)
        {
            node["unregisteredWordSetsCount"] = unregisteredSets.Count;
            node["unregisteredWordSets"] = new JsonArray([.. unregisteredSets.Take(namedSets).Select(item => item?.DeepClone())]);
            if (unregisteredSets.Count > namedSets) node["unregisteredWordSetsOmitted"] = unregisteredSets.Count - namedSets;
        }
        if (gate?["unreadableWordSets"] is JsonArray { Count: > 0 } unreadableSets)
        {
            node["unreadableWordSetsCount"] = unreadableSets.Count;
            node["unreadableWordSets"] = new JsonArray([.. unreadableSets.Take(namedSets).Select(item => item?.DeepClone())]);
            if (unreadableSets.Count > namedSets) node["unreadableWordSetsOmitted"] = unreadableSets.Count - namedSets;
        }
        return node;
    }

    // PanGloss's messages and the findings past the first few stay in the report; a name can be long in any script.
    private static JsonObject BriefDroppedGrammar(DroppedGrammar dropped, int maxTextLength)
    {
        var brief = dropped.Brief();
        var node = new JsonObject
        {
            ["checked"] = dropped.Checked,
            ["count"] = dropped.Introduced.Count + dropped.OmittedFindings,
            ["preExisting"] = dropped.PreExisting,
            ["introduced"] = new JsonArray([.. brief.Introduced.Select((finding, index) => (JsonNode)new JsonObject
            {
                ["code"] = finding.Code,
                ["objects"] = ProjectionJson.ToNode(finding.Objects),
                ["objectsOmitted"] = dropped.Introduced[index].Objects.Count - finding.Objects.Count,
            })]),
            ["omitted"] = brief.OmittedFindings,
        };
        if (DroppedGrammar.Cut(dropped.NotCheckedReason, maxTextLength) is { } reason) node["notCheckedReason"] = reason;
        return node;
    }

    // The commands that show and fix what Apply will refuse, ahead of the reads of the report.
    private static IEnumerable<string> DroppedGrammarSteps(ReportView report)
    {
        if (report.DroppedGrammar is not { Introduced: { Count: > 0 } introduced }) yield break;
        yield return "motif warnings --project <fwdata> --proposal " + report.Pins.ProposalId;
        if (introduced.Any(finding => finding.Code == SIL.Motif.Host.Assess.Readiness.TemplateDroppedForNoSlots))
            yield return "motif compose-retire-affix-template --project <fwdata> --draft <draft> --intent '{\"template\":\"<id>\"}'";
    }

    // A project can declare many word sets, so the summary keeps digests compact and names the first few sets.
    private static JsonObject FirstSetsOf(JsonObject declaredGate, int namedSets)
    {
        var brief = new JsonObject();
        if (declaredGate["policyDigest"] is { } policy) brief["policyDigest"] = ShortDigest(policy);
        if (declaredGate["scopeDigest"] is { } scope) brief["scopeDigest"] = ShortDigest(scope);
        if (declaredGate["wordSets"] is JsonArray wordSets)
        {
            brief["wordSetCount"] = wordSets.Count;
            brief["wordSets"] = new JsonArray([.. wordSets.Take(namedSets).Select(item =>
                item is JsonObject obj ? (JsonNode?)new JsonObject { ["id"] = obj["id"]?.DeepClone() } : item?.DeepClone())]);
            if (wordSets.Count > namedSets) brief["wordSetsOmitted"] = wordSets.Count - namedSets;
        }
        if (declaredGate["declaredSets"] is JsonObject declaredSets)
        {
            var briefDeclared = new JsonObject();
            if (declaredSets["digest"] is { } digest) briefDeclared["digest"] = digest.DeepClone();
            if (declaredSets["sets"] is JsonArray sets)
            {
                briefDeclared["setCount"] = sets.Count;
                briefDeclared["sets"] = new JsonArray([.. sets.Take(namedSets).Select(item =>
                    item is JsonObject obj
                        ? (JsonNode?)new JsonObject
                        {
                            ["id"] = obj["id"]?.DeepClone(),
                            ["kind"] = obj["kind"]?.DeepClone(),
                            ["count"] = obj["count"]?.DeepClone(),
                            ["sha256"] = ShortDigest(obj["sha256"]),
                        }
                        : item?.DeepClone())]);
                if (sets.Count > namedSets) briefDeclared["setsOmitted"] = sets.Count - namedSets;
            }
            brief["declaredSets"] = briefDeclared;
        }
        return brief;
    }

    private static JsonObject BriefAttestation(JsonObject attestation, int namedSets)
    {
        var brief = new JsonObject
        {
            ["reportDigest"] = attestation["reportDigest"]?.DeepClone(),
            ["complete"] = attestation["complete"]?.DeepClone(),
            ["caseCount"] = attestation["caseCount"]?.DeepClone(),
            ["lostCopies"] = attestation["lostCopies"]?.DeepClone(),
            ["rowCount"] = attestation["rowCount"]?.DeepClone(),
            ["limitations"] = attestation["limitations"]?.DeepClone(),
        };
        foreach (var (key, omitted) in new[] { ("waivedWords", "waivedWordsOmitted"), ("unresolvedWords", "unresolvedWordsOmitted") })
        {
            if (attestation[key] is not JsonArray all)
            {
                brief[key] = attestation[key]?.DeepClone();
                continue;
            }
            if (all.Count <= namedSets)
            {
                brief[key] = all.DeepClone();
                continue;
            }
            brief[key] = new JsonArray([.. all.Take(namedSets).Select(item => item?.DeepClone())]);
            brief[omitted] = all.Count - namedSets;
        }
        return brief;
    }

    private static JsonObject BriefParseReuse(JsonObject parseReuse, int maxTextLength)
    {
        JsonObject Side(JsonObject side)
        {
            var brief = new JsonObject
            {
                ["reusedWords"] = side["reusedWords"]?.DeepClone(),
                ["parsedWords"] = side["parsedWords"]?.DeepClone(),
            };
            if (side["reuseRefusedReason"] is JsonValue reasonValue &&
                reasonValue.TryGetValue<string>(out var reason) && !string.IsNullOrWhiteSpace(reason))
            {
                brief["reuseRefusedReason"] = DroppedGrammar.Cut(reason.ReplaceLineEndings(" ").Trim(), maxTextLength);
            }
            return brief;
        }
        var result = new JsonObject();
        if (parseReuse["before"] is JsonObject before) result["before"] = Side(before);
        if (parseReuse["after"] is JsonObject after) result["after"] = Side(after);
        return result;
    }

    private static JsonObject FeatureOnlyOf(TrialFeatureOnlyChanges changed, int maxFeatureChanges)
    {
        var shown = new JsonObject
        {
            ["words"] = changed.WordCount,
            ["changes"] = new JsonArray([.. changed.Changes.Take(maxFeatureChanges).Select(item => (JsonNode)new JsonObject
            {
                ["morpheme"] = item.Morpheme,
                ["feature"] = item.Feature,
                ["value"] = item.Value,
                ["change"] = item.Change,
                ["words"] = item.Count,
                ["exampleWord"] = item.ExampleWord,
            })]),
        };
        if (changed.Changes.Count > maxFeatureChanges)
            shown["changesOmitted"] = changed.Changes.Count - maxFeatureChanges;
        return shown;
    }

    private static JsonObject AllomorphOnlyOf(TrialAllomorphOnlyChanges changed, int maxChanges)
    {
        var shown = new JsonObject
        {
            ["words"] = changed.WordCount,
            ["changes"] = new JsonArray([.. changed.Changes.Take(maxChanges).Select(item => (JsonNode)new JsonObject
            {
                ["entryId"] = item.EntryId,
                ["msaId"] = item.MsaId,
                ["oldAllomorphId"] = item.OldAllomorphId,
                ["newAllomorphId"] = item.NewAllomorphId,
                ["words"] = item.Count,
                ["exampleWord"] = item.ExampleWord,
            })]),
        };
        if (changed.Changes.Count > maxChanges)
            shown["changesOmitted"] = changed.Changes.Count - maxChanges;
        return shown;
    }

    private const int MaxRemovedSenseIdsShown = 5;

    private static JsonObject SenseReducedOf(TrialSenseReducedChanges changed, int maxChanges)
    {
        var shown = new JsonObject
        {
            ["words"] = changed.WordCount,
            ["changes"] = new JsonArray([.. changed.Changes.Take(maxChanges).Select(item =>
            {
                var row = new JsonObject
                {
                    ["entryId"] = item.EntryId,
                    ["msaId"] = item.MsaId,
                    ["removedSenseIds"] = new JsonArray([.. item.RemovedSenseIds.Take(MaxRemovedSenseIdsShown).Select(id => (JsonNode)id)]),
                    ["words"] = item.Count,
                    ["exampleWord"] = item.ExampleWord,
                };
                if (item.RemovedSenseIds.Count > MaxRemovedSenseIdsShown)
                    row["removedSenseIdsOmitted"] = item.RemovedSenseIds.Count - MaxRemovedSenseIdsShown;
                return (JsonNode)row;
            })]),
        };
        if (changed.Changes.Count > maxChanges)
            shown["changesOmitted"] = changed.Changes.Count - maxChanges;
        return shown;
    }

    // Shorter names until the page fits, then the further questions asked for.
    private static void FitPage(JsonObject summary, TrialPage.Source source, string proposal, int maxBytes)
    {
        for (var level = 0; level < TrialPage.Source.Levels; level++)
        {
            var page = source.Build(level);
            var decisions = page["decisions"]!.AsArray();
            var beyond = new List<JsonNode?>();
            while (decisions.Count > TrialPage.DecisionsShown)
            {
                beyond.Insert(0, decisions[^1]);
                decisions.RemoveAt(decisions.Count - 1);
            }
            var unasked = (int?)page["notShown"] ?? 0;
            if (beyond.Count > 0) TrialPage.More(page, proposal, unasked + beyond.Count);
            summary["page"] = page;
            if (Encoding.UTF8.GetByteCount(summary.ToJsonString(Written)) > maxBytes) continue;
            var added = 0;
            foreach (var question in beyond)
            {
                decisions.Add(question);
                var left = unasked + beyond.Count - added - 1;
                if (left > 0) TrialPage.More(page, proposal, left);
                else
                {
                    page.Remove("moreDecisions");
                    page.Remove("notShown");
                }
                if (Encoding.UTF8.GetByteCount(summary.ToJsonString(Written)) > maxBytes)
                {
                    decisions.RemoveAt(decisions.Count - 1);
                    TrialPage.More(page, proposal, unasked + beyond.Count - added);
                    return;
                }
                added++;
            }
            return;
        }
        summary["page"] = source.Least();
        // With no room for even that, answer without a page rather than refuse.
        if (Encoding.UTF8.GetByteCount(summary.ToJsonString(Written)) > maxBytes) summary.Remove("page");
    }

    private static int Bytes(JsonObject summary, SummaryBudget budget) =>
        Encoding.UTF8.GetByteCount(summary.ToJsonString(Written));

    private static JsonNode? ShortDigest(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return node?.DeepClone();
        var prefix = text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? text[..7] : "";
        var hex = prefix.Length > 0 ? text[7..] : text;
        return JsonValue.Create(hex.Length > 12 ? prefix + hex[..12] : text);
    }

    private static JsonObject WithAlertsFirst(JsonObject summary, JsonObject alerts)
    {
        var ordered = new JsonObject();
        var entries = summary.Where(pair => pair.Key != "alerts").ToList();
        summary.Clear();
        foreach (var (key, value) in entries.Take(2)) ordered[key] = value;
        ordered["alerts"] = alerts;
        foreach (var (key, value) in entries.Skip(2)) ordered[key] = value;
        return ordered;
    }

    private static long TotalOf(string list, int listed, DeltaFacts? facts, long? stoppedTotal) => list switch
    {
        "changed" when facts is not null => facts.Counts.Changed,
        "gained" when facts is not null => facts.Counts.Gained,
        "stopped" when stoppedTotal is { } total => total,
        _ => listed,
    };

    private static List<string> Words(JsonNode? list) => list is JsonArray array
        ? [.. array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text :
            item?["word"]?.GetValue<string>() ?? item?["submittedForm"]?.GetValue<string>() ?? "").Where(word => word.Length > 0)]
        : [];
}
