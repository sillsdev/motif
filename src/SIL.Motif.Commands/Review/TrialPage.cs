using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Review;

/// <summary>
/// The one-screen page of a Trial: what needs a decision, then what the change does. It is written from what the saved
/// report counted; only the few words it names are looked up in the Baseline, for their meanings.
/// </summary>
internal static class TrialPage
{
    /// <summary>The most decisions written out unless a longer list is asked for.</summary>
    internal const int DecisionsShown = 3;

    private const int MostLines = 25;

    private const string FullReport = "motif proposal trial --project <fwdata> {0} --out <file.jsonl> --select report,rows";

    /// <summary>The page as compact JSON, or null when the result has no report.</summary>
    /// <param name="projectPath">The project whose Baseline names the meanings.</param>
    /// <param name="result">The saved report.</param>
    /// <param name="limit">A read that asks for longer lists than the default gets every question up to it.</param>
    internal static JsonObject? Of(string projectPath, TrialReviewResult result,
        int limit = ProposalTrialRequest.DefaultLimit)
    {
        if (result is not AvailableTrialResult { Report: { } report }) return null;
        using var meanings = new Meanings(projectPath);
        var proposal = report.Pins.ProposalId;
        var facts = report.ChangeFacts;
        var decisions = Decisions(report, meanings).ToArray();
        var shown = limit > ProposalTrialRequest.DefaultLimit ? limit : DecisionsShown;
        var page = new JsonObject
        {
            ["heading"] = decisions.Length switch
            {
                0 => "Nothing needs you.",
                1 => "One decision for you.",
                var count => Number(count) + " decisions for you.",
            },
            ["decisions"] = new JsonArray([.. decisions.Take(shown)]),
        };
        if (decisions.Length > shown)
        {
            var more = decisions.Length - shown;
            page["moreDecisions"] = "And " + Number(more) + (more == 1 ? " more question" : " more questions") +
                ": motif proposal trial --project <fwdata> " + proposal + " --limit " + ProposalTrialRequest.MaxLimit;
        }
        var changes = new JsonArray();
        var notes = new JsonArray();
        if (facts is null)
            notes.Add("What this change does was not counted in this saved report. Add --refresh-report to count it.");
        else
        {
            foreach (var kind in facts.Kinds.OrderByDescending(item => item.Group.Uses ?? item.Group.Words)
                         .ThenBy(item => item.Kind))
                changes.Add(Change(kind, meanings));
            if (facts.Kinds.Count == 0)
                changes.Add(facts.Incomplete ? "Motif could not compare the readings word by word."
                    : "No word's readings changed.");
            if (facts.Kinds.Any(item => item.Group.Uses is null))
                notes.Add("How often the words are used is not known: Motif has no word counts for this Trial's Baseline.");
            if (facts.Incomplete && facts.Kinds.Count > 0)
                notes.Add("Some words could not be compared, so these counts may be short.");
            if (meanings.Missing)
                notes.Add("Some meanings could not be read from the Baseline.");
        }
        page["changes"] = changes;
        // One line, so the page keeps to its length whatever is missing.
        page["notes"] = notes.Count == 0 ? new JsonArray()
            : new JsonArray(string.Join(" ", notes.Select(note => (string)note!)));
        page["fullReport"] = string.Format(CultureInfo.InvariantCulture, FullReport, proposal);
        return page;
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

    private static string Counted(long words) => words == 1 ? "1 word" : Number(words) + " words";

    private static string Used(long? uses) => uses switch
    {
        null => "uses unknown",
        1 => "1 use",
        { } count => Number(count) + " uses",
    };

    private static string Quoted(string word) => "\"" + word.Normalize(NormalizationForm.FormC) + "\"";

    private static string Change(TrialKindCount kind, Meanings meanings)
    {
        var words = kind.Group.Words;
        var one = words == 1;
        var what = kind.Kind switch
        {
            TrialChangeKind.CannotBeRead => " can no longer be read",
            TrialChangeKind.ReadingGone => (one ? " loses" : " lose") + " a reading",
            TrialChangeKind.OtherGrammar => (one ? " keeps" : " keep") + " the same parts with other grammatical information",
            TrialChangeKind.AnotherMeaning => (one ? " keeps" : " keep") + " the same parts with another meaning",
            TrialChangeKind.DuplicateGone => (one ? " loses" : " lose") + " a duplicate reading only",
            TrialChangeKind.SecondReadingAdded => (one ? " gains" : " gain") + " another reading",
            _ => " can now be read",
        };
        var line = Counted(words) + what + " (" + Used(kind.Group.Uses) + ").";
        if (kind.Expected is { } expected)
            line += " " + (expected == 0 ? "None was" : Number(expected) + (expected == 1 ? " was" : " were")) + " expected.";
        return kind.Group.Top.Count == 0 ? line
            : line + Named(kind.Group.Uses) + Example(kind.Kind, kind.Group.Top[0], meanings) + ".";
    }

    // Without use counts the words named are only examples.
    private static string Named(long? uses) => uses is null ? " For example: " : " Most used: ";

    private static string Example(TrialChangeKind kind, TrialChangeWord word, Meanings meanings)
    {
        var before = meanings.Of(word.Before);
        var after = meanings.Of(word.After);
        static string All(IEnumerable<string> list) => string.Join(" or ", list);
        var stays = after.Length == 0 ? "" : All(after);
        var goes = before.Except(after, StringComparer.Ordinal).ToArray();
        var text = kind switch
        {
            TrialChangeKind.CannotBeRead => before.Length == 0 ? "" : " was " + All(before),
            TrialChangeKind.NowRead => after.Length == 0 ? "" : " is " + All(after),
            TrialChangeKind.SecondReadingAdded => after.Length == 0 ? "" :
                " also " + All(after.Except(before, StringComparer.Ordinal).DefaultIfEmpty(stays)),
            TrialChangeKind.ReadingGone or TrialChangeKind.AnotherMeaning => goes.Length == 0 || after.Length == 0 ? "" :
                ": " + stays + " stays, " + All(goes) + " goes",
            _ => stays.Length == 0 ? "" : " stays " + stays,
        };
        return Quoted(word.Word) + text;
    }

    private static IEnumerable<JsonNode> Decisions(ReportView report, Meanings meanings)
    {
        if (report.Gate is not { } gate)
        {
            yield return Decision("This saved report has no gate, so Motif cannot say whether anything needs you.",
                [("Count it again", Refresh(report, ""))]);
            yield break;
        }
        if (gate.State == TrialGateState.Green) yield break;
        if (gate.Holds is not { Count: > 0 } holds)
        {
            yield return Decision("This Trial is held: " + Clip(gate.Reason ?? "no reason was saved"),
                Answers(report, ("Count it again", Refresh(report, ""))));
            yield break;
        }
        foreach (var hold in holds)
        {
            if (hold.Kind == TrialHoldKind.LostGoldReadings)
            {
                var causes = report.Losses?.LostGoldReadings?.Where(group => group.Reason is null).ToArray() ?? [];
                for (var cause = 0; cause < causes.Length; cause++)
                    yield return Question(report, hold, cause, causes[cause].WordCount,
                        " that people approved lost a reading. Was the lost reading right?", meanings,
                        SendBack(report, "It was right: send the change back"),
                        ("It was wrong: accept that it is lost", Refresh(report, " --expect-lost-reading <file>")));
                continue;
            }
            var (question, answers) = hold.Kind switch
            {
                TrialHoldKind.LostWords => Lost(report),
                TrialHoldKind.HeldWords => (" with an approved reading would get a second one. Is the new reading right too?",
                    [("Both are right: accept the second reading", Refresh(report, " --expect-gold-doubled <file>")),
                        SendBack(report)]),
                TrialHoldKind.DoubledWords => (" would get a second reading. Is the new reading right too?",
                    [("Both are right: accept the second reading", Refresh(report, " --expect-gold-doubled <file>")),
                        SendBack(report)]),
                TrialHoldKind.OpenWords => (" you approved still cannot be read. Is that meant, for now?",
                    [("Meant: accept that they stay unread", Refresh(report, " --expect-open <file>")), SendBack(report)]),
                TrialHoldKind.StoppedWords => (" could not be finished by the parser, so the result is not known.",
                    [("Intended: accept that they stay unfinished", Refresh(report, " --expect-capped <file>")),
                        SendBack(report)]),
                _ => ((string?)null, Array.Empty<(string, string)>()),
            };
            if (question is not null)
                yield return Question(report, hold, 0, hold.Count, question, meanings, answers);
            else
                yield return Decision(Unsure(hold), Answers(report, SendBack(report)));
        }
    }

    // A word with a person-approved analysis is not offered as a misprint first.
    private static (string?, (string, string)[]) Lost(ReportView report)
    {
        var unexpected = report.Gate!.UnexpectedLosses;
        var approved = report.Losses?.NewApprovedLossWords.Intersect(unexpected, StringComparer.Ordinal).Count() ?? 0;
        var accept = ("Misprints: accept that they are no longer read", Refresh(report, " --expect-loss <file>"));
        var back = SendBack(report, "Real words: send the change back");
        const string Lose = " can no longer be read, or lost a confirmed reading.";
        return approved == 0
            ? (Lose + " Are they misprints, or real words to keep?", [accept, back])
            : (Lose + " A person approved a reading of " + Number(approved) + " of them. Are they real words to keep?",
                [back, accept]);
    }

    // A hold that is about the Trial and not about a word a linguist can judge.
    private static string Unsure(TrialHold hold) => hold.Kind switch
    {
        TrialHoldKind.ParserWork => "The parser has to work much harder after this change. Is that acceptable?",
        TrialHoldKind.MaxWords or TrialHoldKind.NoMeasuredWords or TrialHoldKind.NotMeasuredCases or
            TrialHoldKind.RunInterrupted or TrialHoldKind.NoBaselineParse or TrialHoldKind.NoCorpusWords or
            TrialHoldKind.StoppedCases => "Not every word was tested, so this Trial cannot be relied on yet. " + Clip(hold.Remedy),
        _ => "This Trial is held and cannot be relied on yet. " + Clip(hold.Remedy),
    };

    private static JsonNode Question(ReportView report, TrialHold hold, int cause, long words, string question,
        Meanings meanings, params (string Say, string Command)[] answers)
    {
        var group = report.ChangeFacts?.Questions.FirstOrDefault(item => item.Hold == hold.Kind && item.Cause == cause)?.Group;
        var ask = Counted(words) + question;
        var named = group?.Top.Select(item =>
        {
            var lost = hold.Kind is TrialHoldKind.LostWords or TrialHoldKind.LostGoldReadings ? meanings.Of(item.Before) : [];
            var was = lost.Length == 0 ? "" : ", was " + string.Join(" or ", lost);
            return Quoted(item.Word) + " (" + Used(item.Uses) + was + ")";
        }).ToArray() ?? [.. hold.Words.Take(TrialChangeFacts.WordsKept).Select(Quoted)];
        if (named.Length > 0)
            ask += (words > named.Length ? Named(group?.Uses) : " ") + string.Join(", ", named) + ".";
        return Decision(ask, Answers(report, answers));
    }

    private static (string, string)[] Answers(ReportView report, params (string, string)[] answers) =>
        [.. answers, ("Not sure, keep it held", "motif proposal comment add " + report.Pins.ProposalId +
            " --project <fwdata> --text \"<your question>\"")];

    private static (string, string) SendBack(ReportView report, string say = "No: send the change back") =>
        (say, "motif reject --proposal " + report.Pins.ProposalId + " --project <fwdata>");

    private static string Refresh(ReportView report, string declaration) =>
        "motif proposal trial --project <fwdata> " + report.Pins.ProposalId + " --refresh-report" + declaration;

    private static JsonNode Decision(string ask, (string Say, string Command)[] answers) => new JsonObject
    {
        ["ask"] = ask,
        ["answers"] = new JsonArray([.. answers.Select(answer =>
            (JsonNode)new JsonObject { ["say"] = answer.Say, ["command"] = answer.Command })]),
    };

    private static string Clip(string text) => text.Length <= 240 ? text : text[..237] + "...";

    // Names the entries and senses of the words the page names, from the Baseline, opened only when one is named.
    private sealed class Meanings(string projectPath) : IDisposable
    {
        private BaselineReadLease? _lease;
        private bool _tried;

        internal bool Missing { get; private set; }

        /// <summary>The distinct meanings of the readings that can be named, each quoted.</summary>
        internal string[] Of(IReadOnlyList<IReadOnlyList<TrialMorphemeIds>> readings) =>
            [.. readings.Select(Meaning).OfType<string>().Distinct(StringComparer.Ordinal)];

        private string? Meaning(IReadOnlyList<TrialMorphemeIds> reading)
        {
            var glosses = reading.Select(Gloss).ToArray();
            if (glosses.All(gloss => gloss is null))
            {
                Missing = true;
                return null;
            }
            Missing |= glosses.Any(gloss => gloss is null);
            return "\"" + string.Join("-", glosses.Select(gloss => gloss ?? "?")).Normalize(NormalizationForm.FormC) + "\"";
        }

        private string? Gloss(TrialMorphemeIds morpheme)
        {
            if (Cache() is not { } cache) return null;
            var repository = cache.ServiceLocator.ObjectRepository;
            ILexSense? sense = null;
            if (CanonicalId.TryParse(morpheme.SenseId ?? "", out var senseId) &&
                repository.TryGetObject(senseId.ToGuid(), out var found))
                sense = found as ILexSense;
            if (sense is null && CanonicalId.TryParse(morpheme.EntryId ?? "", out var entryId) &&
                repository.TryGetObject(entryId.ToGuid(), out var entry))
                sense = (entry as ILexEntry)?.SensesOS.FirstOrDefault();
            var text = sense?.Gloss.BestAnalysisAlternative?.Text;
            return string.IsNullOrWhiteSpace(text) || text == "***" ? null : text;
        }

        private LcmCache? Cache()
        {
            if (_tried) return _lease?.Cache;
            _tried = true;
            try
            {
                var path = ProjectStoreCommand.ReadExisting(projectPath, CommandOutcome<string?>.Success(null),
                    (database, project) => CommandOutcome<string?>.Success(new BaselineRepository(database)
                        .GetCurrentPublished(ProjectWorkspaceKey.Compute(project))?.FwDataPath)).Value;
                if (path is not null && File.Exists(path)) _lease = TrialProjectRead.OpenBaseline(path);
            }
            // A meaning that cannot be read is said to be missing; it never hides the page.
            catch (Exception exception) when (exception is not OperationCanceledException) { }
            return _lease?.Cache;
        }

        public void Dispose() => _lease?.Dispose();
    }
}
