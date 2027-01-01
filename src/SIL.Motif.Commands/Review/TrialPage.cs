using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Projection.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The one-screen page of a Trial: what stands in the way of Apply or needs a decision, then what the change does. It
/// judges nothing itself: whether Apply would go through is <see cref="ApplyVerdict"/>'s answer. Only the few words it names are looked up in
/// the Baseline, for their meanings.
/// </summary>
internal static class TrialPage
{
    /// <summary>The most decisions written out unless a longer list is asked for.</summary>
    internal const int DecisionsShown = 3;

    private const int MostLines = 25;

    private const string FullReport = "motif proposal trial --project <fwdata> {0} --out <file.jsonl> --select report,rows";

    private const string Unknown = "meaning not known";

    private const string NotKnown = "Not known whether Apply would go through: ";

    /// <summary>What reading a page costs, when a test counts it.</summary>
    internal sealed class Work
    {
        public int ReadingsNamed { get; set; }
        public int BaselineOpens { get; set; }
        public int AlertRows { get; set; }
        public int Writes { get; set; }
    }

    internal static readonly AsyncLocal<Work?> Counted = new();

    // How much of a named word is written, from the whole page to the least of it.
    private readonly record struct Detail(int Words, int Letters, bool Examples, int Message = int.MaxValue);

    private static readonly Detail[] Details =
    [
        new(TrialChangeFacts.WordsKept, int.MaxValue, true), new(3, int.MaxValue, true), new(1, int.MaxValue, true),
        new(1, 24, true, 1200), new(1, 12, true, 500), new(0, 12, false, 240),
    ];

    /// <summary>One Trial's page, written at whichever detail fits.</summary>
    /// <param name="projectPath">The project whose Baseline names the meanings.</param>
    /// <param name="report">The saved report as this answer reads it.</param>
    /// <param name="alerts">The Trial's Alerts, or why they could not be raised.</param>
    /// <param name="verdict">Whether Apply would go through for the one asking.</param>
    /// <param name="asker">Who is asking, so the page offers only commands they may run.</param>
    /// <param name="coverageNotice">What the answer says about coverage, or null.</param>
    /// <param name="limit">A read that asks for longer lists than the default gets every question up to it.</param>
    internal sealed class Source(string projectPath, ReportView report, AlertRead alerts, ApplyVerdict.Answer verdict,
        Actor asker, string? coverageNotice, int limit) : IDisposable
    {
        private readonly Meanings _meanings = new(projectPath, report.Pins.BaselineToken);

        /// <summary>How many ever shorter ways there are to write the page.</summary>
        internal static int Levels => Details.Length;

        /// <summary>The page with every question, at the given shortness.</summary>
        internal JsonObject Build(int level)
        {
            if (Counted.Value is { } work) work.Writes++;
            return TrialPage.Build(report, alerts, verdict, asker, coverageNotice, _meanings, Details[level], limit);
        }

        /// <summary>The heading and where to read the rest, for an answer with no room for more.</summary>
        internal JsonObject Least()
        {
            var page = Build(Levels - 1);
            var questions = page["decisions"]!.AsArray().Count + (int?)page["notShown"] ?? page["decisions"]!.AsArray().Count;
            return new JsonObject
            {
                // The reason an unknown answer gives is in the full report.
                ["heading"] = ((string)page["heading"]!).StartsWith(NotKnown, StringComparison.Ordinal)
                    ? NotKnown.TrimEnd(':', ' ') + "." : page["heading"]!.DeepClone(),
                ["decisions"] = new JsonArray(),
                ["changes"] = new JsonArray(),
                ["notes"] = new JsonArray("This page does not fit here" + (questions == 0 ? "" : ", its questions included") +
                    "; read the full report."),
                ["fullReport"] = page["fullReport"]!.DeepClone(),
            };
        }

        public void Dispose() => _meanings.Dispose();
    }

    /// <summary>The whole page as JSON, or null when the result has no report.</summary>
    internal static JsonObject? Of(string projectPath, TrialReviewResult result, AlertRead alerts, ApplyVerdict.Answer verdict,
        Actor asker, string? coverageNotice = null, int limit = ProposalTrialRequest.DefaultLimit)
    {
        if (result is not AvailableTrialResult { Report: { } report }) return null;
        using var source = new Source(projectPath, report, alerts, verdict, asker, coverageNotice, limit);
        return source.Build(0);
    }

    private static JsonObject Build(ReportView report, AlertRead alerts, ApplyVerdict.Answer verdict,
        Actor asker, string? coverageNotice, Meanings meanings, Detail detail, int limit)
    {
        var proposal = report.Pins.ProposalId;
        var writer = new Writer(report, meanings, detail);
        var decisions = new List<JsonNode>();
        // Why nobody can say what Apply would do; a known refusal needs no such reason.
        string? unknown = null;
        var closed = verdict.Status is ManifestStatus.Rejected or ManifestStatus.Withdrawn or ManifestStatus.Superseded;
        var applied = verdict.Status == ManifestStatus.Applied;
        if (closed)
            decisions.Add(writer.Closed(verdict.Status!, asker));
        else if (applied)
        {
            if (verdict.Refusal is { } lost) decisions.Add(writer.Refused(lost, asker));
            unknown = verdict.Unknown;
        }
        else
        {
            var held = verdict.Refusal is not null || verdict.Unknown is not null;
            var holds = held ? writer.Held().ToList() : [];
            var stale = writer.Stale();
            // The gate's own questions are how its refusal is settled, for the Trial this report is of.
            var asked = verdict.Refusal is { } gate && ApplyAdmission.IsGateHold(gate) && holds.Count > 0 && stale is null;
            if (verdict.Refusal is { } refusal && !asked) decisions.Add(writer.Refused(refusal, asker));
            else if (verdict.Refusal is null && stale is not null) decisions.Add(stale);
            var notChecked = alerts.Result is not null ? null : "what people approved and marked could not be checked. " +
                Clip(alerts.Unavailable ?? "No reason was given.");
            if (notChecked is not null && verdict.Refusal is not null)
                decisions.Add(Decision("Also, " + notChecked,
                    [("Check again", "motif proposal trial --project <fwdata> " + proposal)]));
            if (alerts.Result is { } raised && writer.Against(raised.Alerts.Rows, holds.Count > 0) is { } against)
                decisions.Add(against);
            decisions.AddRange(holds);
            if (verdict.Refusal is null) unknown = verdict.Unknown is { } why ? Clip(why) : notChecked;
        }
        var shown = limit > ProposalTrialRequest.DefaultLimit ? limit : DecisionsShown;
        var page = new JsonObject
        {
            ["heading"] = unknown is not null ? NotKnown + unknown : decisions.Count switch
            {
                0 => "Nothing needs you.",
                1 => "One decision for you.",
                var count => Number(count) + " decisions for you.",
            },
            ["decisions"] = new JsonArray([.. decisions.Take(shown)]),
        };
        if (decisions.Count > shown) More(page, proposal, decisions.Count - shown);
        var changes = new List<string>();
        var notes = new List<string>();
        if (applied) notes.Add("This Proposal is already applied.");
        else if (!closed) notes.Add("This holds for now: Apply checks the project again when it runs.");
        if (verdict.NoNotebook && !closed && !applied)
            notes.Add("This project has no Research Notebook, so Apply with --note is refused.");
        if (coverageNotice is not null) notes.Add(coverageNotice);
        if (report.HermitCrabDrops is { Introduced.Count: > 0 } dropped)
            notes.Add("FieldWorks's HermitCrab would drop " + Number(dropped.Introduced.Count + dropped.Omitted) +
                " form(s) because of this change; see hermitCrabDrops " + BoundedReviewSummary.WhereIs("hermitCrabDrops") + ".");
        if (report.ChangeFacts is not { } facts)
            notes.Add("What this change does was not counted in this saved report. Add --refresh-report to count it.");
        else
        {
            var ordered = facts.Kinds.OrderByDescending(item => item.Group.Uses ?? item.Group.Words)
                .ThenBy(item => item.Kind).ToList();
            // Other new second readings always appear before splits of a listed word, whatever the counts.
            var otherSecond = ordered.FindIndex(item => item.Kind == TrialChangeKind.SecondReadingAdded);
            var splitSecond = ordered.FindIndex(item => item.Kind == TrialChangeKind.SecondReadingSplitsListedWord);
            if (otherSecond > splitSecond && splitSecond >= 0)
            {
                var moved = ordered[otherSecond];
                ordered.RemoveAt(otherSecond);
                ordered.Insert(splitSecond, moved);
            }
            foreach (var kind in ordered)
                changes.Add(writer.Change(kind));
            if (facts.Kinds.Count == 0)
                changes.Add(facts.Incomplete ? "Motif could not compare the readings word by word."
                    : "No word's readings changed.");
            if (facts.Kinds.Any(item => item.Group.Uses is null))
                notes.Add("How often some words are used is not known.");
            if (facts.Incomplete && facts.Kinds.Count > 0)
                notes.Add("Some words could not be compared, so these counts may be short.");
            if (meanings.Missing) notes.Add("Meanings could not be read from this Trial's Baseline.");
            else if (meanings.Unnamed) notes.Add("Some meanings are not known.");
        }
        if (report.MeaningLosses is { TotalChanges: > 0 } meaningLosses)
            changes.Add(writer.MeaningLosses(meaningLosses));
        page["changes"] = OneScreen(page, changes, notes.Count > 0);
        // One line, so the page keeps to its length whatever is missing.
        page["notes"] = notes.Count == 0 ? new JsonArray() : new JsonArray(string.Join(" ", notes));
        page["fullReport"] = string.Format(CultureInfo.InvariantCulture, FullReport, proposal);
        return page;
    }

    /// <summary>Says how many questions are not written out, and where they are.</summary>
    internal static void More(JsonObject page, string proposal, int more)
    {
        page["notShown"] = more;
        var count = "And " + Number(more) + (more == 1 ? " more question" : " more questions");
        page["moreDecisions"] = page["decisions"]!.AsArray().Count > DecisionsShown
            ? count + " that do not fit here: read the full report."
            : count + ": motif proposal trial --project <fwdata> " + proposal + " --limit " + ProposalTrialRequest.MaxLimit;
    }

    // Kinds past the screen share the last line, so no count is ever cut.
    private static JsonArray OneScreen(JsonObject page, List<string> changes, bool noted)
    {
        var taken = 3 + (noted ? 1 : 0) + (page["moreDecisions"] is null ? 0 : 1) +
            page["decisions"]!.AsArray().Take(DecisionsShown).Sum(decision => 1 + decision!["answers"]!.AsArray().Count);
        var room = Math.Max(1, MostLines - taken);
        if (changes.Count <= room) return new JsonArray([.. changes.Select(line => (JsonNode)JsonValue.Create(line)!)]);
        static string Short(string line)
        {
            var paren = line.IndexOf(").", StringComparison.Ordinal);
            if (paren >= 0) return line[..(paren + 1)];
            var period = line.IndexOf('.', StringComparison.Ordinal);
            return period >= 0 ? line[..period] : line;
        }
        var rest = changes.Skip(room - 1).Select(Short);
        return new JsonArray([.. changes.Take(room - 1).Append(string.Join("; ", rest) + ".")
            .Select(line => (JsonNode)JsonValue.Create(line)!)]);
    }

    /// <summary>The page as the lines a person reads, at most 25 of them.</summary>
    internal static IEnumerable<string> Lines(JsonObject page)
    {
        yield return (string)page["heading"]!;
        var number = 0;
        foreach (var decision in page["decisions"]!.AsArray())
        {
            yield return Number(++number) + ". " + (string)decision!["ask"]!;
            foreach (var answer in decision["answers"]!.AsArray())
                yield return "   " + (string)answer!["say"]! + ": " + (string)answer["command"]!;
        }
        if ((string?)page["moreDecisions"] is { } more) yield return more;
        var changes = page["changes"]!.AsArray();
        if (changes.Count > 0) yield return "What this change does:";
        foreach (var change in changes) yield return "- " + (string)change!;
        foreach (var note in page["notes"]!.AsArray()) yield return (string)note!;
        yield return "Full report: " + (string)page["fullReport"]!;
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Words(long words) => words == 1 ? "1 word" : Number(words) + " words";

    private static string Used(long? uses) => uses switch
    {
        null => "uses unknown",
        1 => "1 use",
        { } count => Number(count) + " uses",
    };

    private static string Cut(string text, int letters)
    {
        var composed = text.Normalize(NormalizationForm.FormC);
        if (letters == int.MaxValue) return composed;
        var elements = new StringInfo(composed);
        return elements.LengthInTextElements <= letters ? composed : elements.SubstringByTextElements(0, letters) + "...";
    }

    // A command is only of use whole.
    private static string Clip(string text) =>
        text.Length <= 240 || text.Contains("motif ", StringComparison.Ordinal) ||
            text.Contains(ParseEnding.DepthWayOutPrefix, StringComparison.Ordinal) ? text : text[..237] + "...";

    private static JsonNode Decision(string ask, (string Say, string Command)[] answers) => new JsonObject
    {
        ["ask"] = ask,
        ["answers"] = new JsonArray([.. answers.Select(answer =>
            (JsonNode)new JsonObject { ["say"] = answer.Say, ["command"] = answer.Command })]),
    };

    private sealed class Writer(ReportView report, Meanings meanings, Detail detail)
    {
        private string Proposal => report.Pins.ProposalId;

        private string Quoted(string word) => "\"" + Cut(word, detail.Letters) + "\"";

        internal (string, string) RunAgain(string option = "") =>
            ("Run the Trial again", "motif trial --project <fwdata> " + Proposal + option);

        private string Refresh(string declaration) =>
            "motif proposal trial --project <fwdata> " + Proposal + " --refresh-report" + declaration;

        private (string, string) SendBack(string say = "No: send the change back") =>
            (say, "motif reject --proposal " + Proposal + " --project <fwdata>");

        private (string, string)[] Answers(params (string, string)[] answers) =>
            [.. answers, ("Not sure, keep it held", "motif proposal comment add " + Proposal +
                " --project <fwdata> --text \"<your question>\"")];

        // Reopening is an Autonomous command, which an MCP caller has no tool for and a person is refused.
        internal JsonNode Closed(string status, Actor asker) => Decision(
            "This Proposal is " + (status == ManifestStatus.Rejected ? "declined" : status) +
                (status == ManifestStatus.Superseded ? " by another" : "") + ", so Apply will refuse it.",
            status == ManifestStatus.Superseded || !asker.IsAgent || asker.McpCaller is not null ? []
                : [("Reopen it", "motif reopen --proposal " + Proposal + " --project <fwdata>")]);

        /// <summary>Apply's own refusal, as one decision with what settles it. Others may stand behind it.</summary>
        internal JsonNode Refused(Refusal refusal, Actor asker)
        {
            var message = refusal.Message.Replace(report.StoppedProjectArg ?? "<fwdata>", "<fwdata>", StringComparison.Ordinal);
            if (message.Length > detail.Message)
                message = message[..detail.Message] + "... (shortened; " + Number(message.Length) + " letters in all)";
            return Decision("Apply will refuse this change: " + message, Settles(refusal, asker));
        }

        private (string, string)[] Settles(Refusal refusal, Actor asker)
        {
            var declarable = report.StoppedDeclarableWords ?? 0;
            return refusal.Code switch
            {
                RefusalCodes.ApplyTrialLimited => [RunAgain(" --max-words all")],
                RefusalCodes.ApplyNotReady when declarable > 0 =>
                    [($"Meant for {Number(declarable)} of them: accept that they stay unfinished",
                        Refresh(" --expect-capped <file>")), RunAgain()],
                RefusalCodes.ApplyRegression => [RunAgain(), SendBack()],
                RefusalCodes.ApplyStaleLinks => asker.IsAgent && asker.McpCaller is null
                    ?
                    [
                        ("Reopen it and reaffirm the patterns",
                            "motif reopen --proposal " + Proposal + " --project <fwdata>"),
                        ("Reaffirm the patterns in a Draft",
                            "motif guide reaffirm --project <fwdata> --reason \"<why they still hold>\""),
                        SendBack(),
                    ]
                    :
                    [
                        ("Reaffirm the patterns in a Draft",
                            "motif guide reaffirm --project <fwdata> --reason \"<why they still hold>\""),
                        SendBack("Decline it and replace it with a Draft that reaffirms them"),
                    ],
                RefusalCodes.ApplyDanglingLinks =>
                    [
                        ("Retire the dangling pattern in a Draft",
                            "motif guide pattern retire " +
                            (refusal.Facts.TryGetValue("pattern", out var pattern) ? pattern : "<pattern-id>") +
                            " --project <fwdata>"),
                        SendBack(),
                    ],
                "apply.trial-missing" or "apply.trial-stale" or RefusalCodes.ApplyUnmeasuredWords or
                    RefusalCodes.ApplyDroppedGrammar or RefusalCodes.ApplyNotReady => [RunAgain()],
                "proposal.rationale-empty" => [("Write the Rationale",
                    "motif proposal rationale " + Proposal + " --project <fwdata> --text <markdown>")],
                _ => ApplyAdmission.Settles(refusal.Code, Proposal, RunAgain(), asker.IsAgent),
            };
        }

        internal JsonNode? Stale()
        {
            if (report.Freshness is { Relation: FreshnessRelation.Current }) return null;
            var reasons = report.Freshness?.Reasons ?? [];
            var why = string.Join(", ", reasons.Select(reason => reason switch
            {
                "baseline-changed" => "the project changed",
                "proposal-changed" => "the Proposal changed",
                "prerequisite-changed" => "a Proposal it builds on changed",
                "prerequisite-unavailable" => "a Proposal it builds on cannot be read",
                "newer-trial" => "a newer Trial exists",
                "parser-changed" => "the parser changed",
                "parser-unavailable" => "the parser could not be checked",
                _ => "Motif cannot tell what it was measured on",
            }).Distinct(StringComparer.Ordinal));
            var ask = report.Freshness?.Relation == FreshnessRelation.Historical
                ? "This report is out of date" : "Motif cannot say that this report is still current";
            return Decision(ask + (why.Length == 0 ? "" : ": " + why) + ". Do not rely on it for Apply.", [RunAgain()]);
        }

        // Regressions a declaration or a question of the gate already speaks for are not asked twice.
        internal JsonNode? Against(IReadOnlyList<ReadingAlert> rows, bool asked)
        {
            static string Key(string word) => word.Normalize(NormalizationForm.FormC);
            if (Counted.Value is { } work) work.AlertRows += rows.Count;
            var gate = asked ? report.Gate : null;
            var spoken = (gate?.ExpectedLosses ?? [])
                .Concat(gate?.UnexpectedLosses ?? [])
                .Concat(report.Losses?.DeclaredLostReadings?.Select(item => item.Word) ?? [])
                .Concat(gate?.Holds?.SelectMany(hold => hold.Words) ?? [])
                .Select(Key).ToHashSet(StringComparer.Ordinal);
            var words = rows.Where(row => ReadingAlertKinds.Find(row.Kind)?.Regression != false && !spoken.Contains(Key(row.Word)))
                .Select(row => row.Word).Distinct(StringComparer.Ordinal).ToArray();
            if (words.Length == 0) return null;
            var named = words.Take(detail.Words).Select(Quoted).ToArray();
            return Decision(Words(words.Length) + (words.Length == 1 ? " goes" : " go") +
                " against what people approved or marked as wrong." + Named(words.Length, named, " For example: "),
                Answers(("See each one", "motif proposal trial --project <fwdata> " + Proposal + " --json"),
                    SendBack("It is wrong: send the change back")));
        }

        private static string Named(long words, string[] named, string lead)
        {
            if (named.Length == 0) return " " + Words(words) + " not named here.";
            var more = words - named.Length;
            return (more > 0 ? lead : " ") + string.Join(", ", named) +
                (more > 0 ? ", and " + Number(more) + " more." : ".");
        }

        /// <summary>One question per thing to decide, and one per kind of declaration, since a later file replaces it.</summary>
        internal IEnumerable<JsonNode> Held()
        {
            if (report.Gate is not { } gate)
            {
                yield return Decision("This saved report has no gate, so Motif cannot say whether anything needs you.",
                    [("Count it again", Refresh(""))]);
                yield break;
            }
            if (gate.State == TrialGateState.Green) yield break;
            var holds = gate.Holds ?? [];
            var doubled = holds.Where(hold => hold.Kind is TrialHoldKind.HeldWords or TrialHoldKind.DoubledWords).ToArray();
            foreach (var hold in holds)
            {
                switch (hold.Kind)
                {
                    case TrialHoldKind.LostWords:
                        yield return Lost(hold);
                        break;
                    case TrialHoldKind.LostGoldReadings:
                        yield return LostReadings(hold);
                        break;
                    case TrialHoldKind.HeldWords or TrialHoldKind.DoubledWords:
                        if (hold == doubled[0]) yield return Doubled(doubled);
                        break;
                    case TrialHoldKind.SplitListedWords:
                        yield return Question(hold.Count, [hold],
                            " would get a second reading that splits a listed word. The mark does not say each split is right. Accept this group together?",
                            " Give one reason for the group.",
                            ("Splits intended: accept the group", Refresh(" --expect-split-listed \"<reason>\"")), SendBack());
                        break;
                    case TrialHoldKind.OpenWords:
                        yield return Question(hold.Count, [hold],
                            " you approved still cannot be read. Is that meant, for now?",
                            " The file has one word<TAB>why per line." + Replaces(TrialDeclarationKinds.Open),
                            ("Meant: accept that they stay unread", Refresh(" --expect-open <file>")), SendBack());
                        break;
                    case TrialHoldKind.StoppedWords:
                        yield return Question(hold.Count, [hold],
                            " could not be finished by the parser, so the result is not known.",
                            DepthAdvice(hold) + " The file has one word per line." +
                            Replaces(TrialDeclarationKinds.ExpectedCapped),
                            ("Intended: accept that they stay unfinished", Refresh(" --expect-capped <file>")), SendBack());
                        break;
                    case TrialHoldKind.ParserWork:
                        yield return Decision("The parser has to work much harder after this change. Is that acceptable?",
                            Answers(("Yes: say why it is expected", Refresh(" --expect-work \"<reason>\"")), SendBack()));
                        break;
                    default:
                        yield return Other(hold);
                        break;
                }
            }
        }

        // The gate's words for a depth stop, which no limit changes.
        private static string DepthAdvice(TrialHold hold)
        {
            var index = hold.Remedy.IndexOf(ParseEnding.DepthWayOutPrefix, StringComparison.Ordinal);
            return index >= 0 ? " " + hold.Remedy[index..] : "";
        }

        private string Replaces(string kind) => report.LaterDeclarations?.Any(item => item.Kind == kind) == true
            ? " A new file replaces the one given before, so keep its lines." : "";

        // A word with a person-approved analysis is not offered as a misprint first.
        private JsonNode Lost(TrialHold hold)
        {
            var unexpected = report.Gate!.UnexpectedLosses;
            var approved = report.Losses?.NewApprovedLossWords.Intersect(unexpected, StringComparer.Ordinal).Count() ?? 0;
            var accept = ("Misprints: accept that they are no longer read", Refresh(" --expect-loss <file>"));
            var back = SendBack("Real words: send the change back");
            const string Lose = " can no longer be read, or lost a confirmed reading.";
            var format = " The file has one word per line." + Replaces(TrialDeclarationKinds.Loss);
            return approved == 0
                ? Question(hold.Count, [hold], Lose + " Are they misprints, or real words to keep?", format, accept, back)
                : Question(hold.Count, [hold],
                    Lose + " A person approved a reading of " + Number(approved) + " of them. Are they real words to keep?",
                    format, back, accept);
        }

        private JsonNode LostReadings(TrialHold hold)
        {
            var causes = report.Losses?.LostGoldReadings?.Where(group => group.Reason is null).ToArray() ?? [];
            if (causes.Length == 0) return Other(hold);
            var lines = string.Join(" and ", causes.Take(DecisionsShown).Select(cause => cause.DeclarationLine("<why>")
                .Replace("\t", "<TAB>", StringComparison.Ordinal)));
            var rest = causes.Length - DecisionsShown;
            var format = " The file has word<TAB>why lines, or one line per cause: " + lines +
                (rest > 0 ? ", and " + Number(rest) + " more in the full report" : "") + "." +
                Replaces(TrialDeclarationKinds.LostReading);
            return Question(hold.Count, [hold], " that people approved lost a reading. Was the lost reading right?", format,
                SendBack("It was right: send the change back"),
                ("It was wrong: accept that it is lost", Refresh(" --expect-lost-reading <file>")));
        }

        private JsonNode Doubled(TrialHold[] holds)
        {
            var approved = holds.Where(hold => hold.Kind == TrialHoldKind.HeldWords).Sum(hold => (long)hold.Count);
            var words = holds.Sum(hold => (long)hold.Count);
            var whose = approved == 0 ? "" : approved == words
                ? " A person approved a reading of each."
                : " A person approved a reading of " + Number(approved) + " of them.";
            return Question(words, holds, " would get a second reading." + whose + " Is the new reading right too?",
                " The file has one word<TAB>why per line, for every one of them." +
                Replaces(TrialDeclarationKinds.GoldDoubled),
                ("Both are right: accept the second reading", Refresh(" --expect-gold-doubled <file>")), SendBack());
        }

        // A hold that is about the Trial and not about a word a linguist can judge.
        private JsonNode Other(TrialHold hold)
        {
            var remedy = Clip(hold.Remedy.Replace("<proposalId>", Proposal, StringComparison.Ordinal));
            var untested = hold.Kind is TrialHoldKind.MaxWords or TrialHoldKind.NoMeasuredWords or
                TrialHoldKind.NotMeasuredCases or TrialHoldKind.RunInterrupted or TrialHoldKind.NoBaselineParse or
                TrialHoldKind.NoCorpusWords or TrialHoldKind.StoppedCases;
            var ask = (untested ? "Not every word was tested, so this Trial cannot be relied on yet. "
                : "This Trial is held and cannot be relied on yet. ") + remedy;
            var resolve = hold.Kind switch
            {
                TrialHoldKind.DroppedGrammar => ("See what the parser would drop",
                    "motif warnings --project <fwdata> --proposal " + Proposal),
                TrialHoldKind.MaxWords => RunAgain(" --max-words all"),
                _ => RunAgain(),
            };
            return Decision(ask, Answers(resolve, SendBack()));
        }

        private JsonNode Question(long words, TrialHold[] holds, string question, string format,
            params (string Say, string Command)[] answers)
        {
            var kinds = holds.Select(hold => hold.Kind).ToHashSet();
            var groups = report.ChangeFacts?.Questions.Where(item => kinds.Contains(item.Hold))
                .Select(item => item.Group).ToArray() ?? [];
            var lost = kinds.Contains(TrialHoldKind.LostWords) || kinds.Contains(TrialHoldKind.LostGoldReadings);
            var named = groups.Length > 0
                ? groups.SelectMany(group => group.Top).OrderByDescending(item => item.Uses ?? 0)
                    .ThenBy(item => item.Word, StringComparer.Ordinal).Take(detail.Words).Select(item =>
                    {
                        var was = lost && detail.Examples ? Quoted(meanings.Of(item.Before, detail.Letters)) : "";
                        return Quoted(item.Word) + " (" + Used(item.Uses) + (was.Length == 0 ? "" : ", was " + was) + ")";
                    }).ToArray()
                : holds.SelectMany(hold => hold.Words).Take(detail.Words).Select(Quoted).ToArray();
            var lead = groups.All(group => group.Uses is null) ? " For example: " : " Most used: ";
            return Decision(Words(words) + question + Named(words, named, lead) + format, Answers(answers));
        }

        private static string Quoted(string[] meanings) => string.Join(" or ", meanings);

        internal string Change(TrialKindCount kind)
        {
            var words = kind.Group.Words;
            var one = words == 1;
            var what = kind.Kind switch
            {
                TrialChangeKind.CannotBeRead => " can no longer be read",
                TrialChangeKind.CannotBeSegmented =>
                    " can no longer be split into the grammar's sounds, so the parser cannot try " + (one ? "it" : "them"),
                TrialChangeKind.ReadingGone => (one ? " loses" : " lose") + " a reading",
                TrialChangeKind.OtherGrammar => (one ? " keeps" : " keep") + " the same parts with other grammatical information",
                TrialChangeKind.AnotherMeaning => (one ? " keeps" : " keep") + " the same parts with another meaning",
                TrialChangeKind.NotCompared => (one ? " was" : " were") +
                    " not finished or not tested by the parser, so what changed for " + (one ? "it" : "them") + " is not known",
                TrialChangeKind.DuplicateGone => (one ? " loses" : " lose") + " a duplicate reading only",
                TrialChangeKind.SecondReadingAdded => (one ? " gains" : " gain") + " another reading",
                TrialChangeKind.SecondReadingSplitsListedWord => (one ? " gains" : " gain") + " a second reading that splits a listed word",
                _ => " can now be read",
            };
            var line = Words(words) + what + " (" + Used(kind.Group.Uses) + ").";
            if (kind.Expected is { } expected)
                line += " " + (expected == 0 ? "None was" : Number(expected) + (expected == 1 ? " was" : " were")) + " expected.";
            if (!detail.Examples || detail.Words == 0 || kind.Group.Top.Count == 0) return line;
            // Without use counts the words named are only examples.
            return line + (kind.Group.Uses is null ? " For example: " : " Most used: ") +
                Example(kind.Kind, kind.Group.Top[0]) + ".";
        }

        internal string MeaningLosses(MeaningLossSummary summary)
        {
            if (!summary.ReadingsAvailable)
                return "Meaning change: " + Number(summary.TotalChanges) +
                    " sense/entry change(s); saved readings were not available.";
            if (summary.Changes.Count == 0)
                return "Meaning change: " + Number(summary.TotalChanges) + " sense/entry change(s); see meaningLosses " +
                    BoundedReviewSummary.WhereIs("meaningLosses") + ".";
            var first = summary.Changes[0];
            var kindLabel = first.Kind switch
            {
                MeaningLossKind.RemovedEntry => "Entry removed",
                MeaningLossKind.RemovedSense => "Sense removed",
                _ => "Sense gloss dropped",
            };
            var dropped = string.Join(", ", first.Dropped.Take(3).Select(part => "\"" + Cut(part.Text, detail.Letters) + "\"")) +
                (first.Dropped.Count > 3 ? " +" + Number(first.Dropped.Count - 3) : "");
            var headword = first.Headword.Length == 0 ? first.TargetId : Cut(first.Headword, detail.Letters);
            var line = first.TotalWords == 0
                ? kindLabel + " (" + dropped + ") on " + headword + ": 0 words in project Texts or dictionary examples."
                : kindLabel + " (" + dropped + ") on " + headword + ": " + Words(first.TotalWords) + " (" +
                    Used(first.TotalUses) + ", " + Number(first.NowhereElseWords) + " nowhere else).";
            if (detail.Examples && detail.Words > 0 && first.Words.Count > 0)
            {
                var top = first.Words[0];
                var where = top.Texts.Count == 0 ? ""
                    : ", in " + string.Join(", ", top.Texts.Take(2).Select(t => Cut(t.Title, detail.Letters))) +
                        (top.TextsTotal > 2 ? " +" + Number(top.TextsTotal - 2) : "");
                var nowhere = top.NowhereElse ? ", nowhere else" : "";
                line += " Most used: " + Quoted(top.Word) + " (" + Used(top.Uses) + where + nowhere + ").";
            }
            if (summary.TotalChanges > 1)
                line += " +" + Number(summary.TotalChanges - 1) + " more; see meaningLosses " +
                    BoundedReviewSummary.WhereIs("meaningLosses") + ".";
            return line;
        }

        private string Example(TrialChangeKind kind, TrialChangeWord word)
        {
            if (kind == TrialChangeKind.NotCompared) return Quoted(word.Word);
            var before = meanings.Of(word.Before, detail.Letters);
            var after = meanings.Of(word.After, detail.Letters);
            static string All(IEnumerable<string> list) => string.Join(" or ", list);
            var stays = after.Length == 0 ? "" : All(after);
            var goes = before.Except(after, StringComparer.Ordinal).ToArray();
            var text = kind switch
            {
                TrialChangeKind.CannotBeRead or TrialChangeKind.CannotBeSegmented =>
                    before.Length == 0 ? "" : " was " + All(before),
                TrialChangeKind.NowRead => after.Length == 0 ? "" : " is " + All(after),
                TrialChangeKind.SecondReadingAdded or TrialChangeKind.SecondReadingSplitsListedWord => after.Length == 0 ? "" :
                    " also " + All(after.Except(before, StringComparer.Ordinal).DefaultIfEmpty(stays)),
                TrialChangeKind.ReadingGone or TrialChangeKind.AnotherMeaning => goes.Length == 0 || after.Length == 0 ? "" :
                    ": " + stays + " stays, " + All(goes) + " goes",
                _ => stays.Length == 0 ? "" : " stays " + stays,
            };
            return Quoted(word.Word) + text;
        }
    }

    // Names the senses of the words the page names, from the Baseline the report is pinned to.
    private sealed class Meanings(string projectPath, Contract.Baselines.BaselineToken pinned) : IDisposable
    {
        private BaselineReadLease? _lease;
        private bool _tried;

        /// <summary>The pinned Baseline could not be read, so no meaning is written.</summary>
        internal bool Missing { get; private set; }

        /// <summary>Some part of a named reading has no sense the Baseline knows.</summary>
        internal bool Unnamed { get; private set; }

        /// <summary>The distinct meanings of the readings, each quoted or said to be unknown.</summary>
        internal string[] Of(IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> readings, int letters)
        {
            if (Counted.Value is { } work) work.ReadingsNamed += readings.Count;
            if (readings.Count == 0 || Cache() is not { } cache) return [];
            return [.. readings.Select(reading => Meaning(cache, reading, letters)).Distinct(StringComparer.Ordinal)];
        }

        private string Meaning(LcmCache cache, IReadOnlyList<TrialMorphemeIds> reading, int letters)
        {
            var glosses = reading.Select(morpheme => Gloss(cache, morpheme)).ToArray();
            Unnamed |= glosses.Any(gloss => gloss is null);
            return glosses.All(gloss => gloss is null) ? Unknown
                : "\"" + Cut(string.Join("-", glosses.Select(gloss => gloss ?? "?")), letters) + "\"";
        }

        // Only the reading's own sense: an entry's other senses would say something the reading does not.
        private static string? Gloss(LcmCache cache, TrialMorphemeIds morpheme)
        {
            if (!CanonicalId.TryParse(morpheme.SenseId ?? "", out var id) ||
                !cache.ServiceLocator.ObjectRepository.TryGetObject(id.ToGuid(), out var found))
                return null;
            var text = (found as ILexSense)?.Gloss.BestAnalysisAlternative?.Text;
            return string.IsNullOrWhiteSpace(text) || text == "***" ? null : text;
        }

        private LcmCache? Cache()
        {
            if (_tried) return _lease?.Cache;
            _tried = true;
            try
            {
                var path = ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<string?>.Success(null),
                    (database, project) =>
                    {
                        var current = new BaselineRepository(database)
                            .GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
                        return CommandOutcome<string?>.Success(
                            current?.Token.HasSameSemanticIdentity(pinned) == true ? current.FwDataPath : null);
                    }).Value;
                if (path is not null && File.Exists(path))
                {
                    if (Counted.Value is { } work) work.BaselineOpens++;
                    _lease = TrialProjectRead.OpenBaseline(path);
                }
            }
            // A meaning that cannot be read is said to be missing; it never hides the page.
            catch (Exception exception) when (exception is not OperationCanceledException) { }
            Missing = _lease is null;
            return _lease?.Cache;
        }

        public void Dispose() => _lease?.Dispose();
    }
}
