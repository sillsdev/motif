namespace SIL.Motif.Worker.Corpus.Ledger;

internal enum CheckCompleteness { Unmeasured, Partial, Complete }

/// <summary>
/// The parse of one type at the live grammar. <see cref="ProducedReadings"/> holds the Reading projections the parse produced
/// (see <see cref="ReadingProjection"/>); an explicit empty set proves zero Readings, and null means the Readings were not read.
/// <see cref="Stopped"/> marks a parse that found no analysis before its work limit or timeout, so it proves neither a parse nor a
/// miss. <see cref="Failed"/> marks a word the batch never answered: an infrastructure miss, which says nothing about the grammar.
/// <see cref="DistinctReadings"/> counts the distinct analyses (form, analysis and inflection type ids in surface order) of every parsed type, not only those the ledger names; null
/// means they were not read. It is a lower bound unless <see cref="ReadingsComplete"/>, which is false when a search for one of the type's
/// forms stopped before it finished.
/// </summary>
internal sealed record TypeCheck(
    CheckCompleteness Completeness, bool ProvedPresent, bool AllProducedWrong = false,
    IReadOnlyCollection<string>? ProducedReadings = null, bool Stopped = false, bool Failed = false,
    int? DistinctReadings = null, bool ReadingsComplete = false)
{
    public static TypeCheck Unmeasured { get; } = new(CheckCompleteness.Unmeasured, false);
}

internal enum ReportState { Expected, Unverified, Disposition, Open, Lost, Failed }

internal enum StateFreshness { Current, Stale, Unavailable }

internal enum OpenKind { None, NoAnalysis, WrongOnly, Carried, Lost, UnsupportedDisposition, ParseStopped }

internal sealed record CoverageDecision(
    ReportState? State, StateFreshness Freshness, int Rule, OpenKind Open, string? Mechanism, string? DispositionKind,
    IReadOnlyList<string> MissingReadings, bool ComparisonUnmeasured, bool PresenceProved, IReadOnlyList<string> Reasons)
{
    public bool CountsAsOpen => State is ReportState.Open or ReportState.Lost;
}

/// <summary>Compares a Reading as a parser can name it: the parser cannot choose a sense, so the sense segment is left out of both sides.</summary>
internal static class ReadingProjection
{
    /// <summary>The <c>entry/sense/msa|morphs|features</c> projection with its sense removed; text of another shape is returned as it is.</summary>
    public static string SenseFree(string canonical)
    {
        var bar = canonical.IndexOf('|');
        if (bar < 0) return canonical;
        var head = canonical[..bar].Split('/');
        return head.Length == 3 ? $"{head[0]}//{head[2]}{canonical[bar..]}" : canonical;
    }
}

/// <summary>The first-applicable-row state rule: only a complete check proves absence, and only a complete one with Readings proves one lost.</summary>
internal static class CoverageStateRule
{
    public const string Unclassified = "unclassified";
    private static readonly string[] SameNamed = ["name", "loan", "other-language", "abbreviation", "numeral", "non-word"];
    private const string IntendedPrefix = "intended=";

    public static string? DispositionKind(LedgerRow row)
    {
        if (row.State != LedgerState.Disposition || row.Evidence is null) return null;
        var kind = row.Class;
        if (kind is null) return null;
        if (SameNamed.Contains(kind, StringComparer.Ordinal)) return kind;
        if (kind == "artifact") return "non-word";
        if (kind != "misspelling" || !row.Evidence.StartsWith(IntendedPrefix, StringComparison.Ordinal)) return null;
        return IntendedForm(row) is not null ? "misspelling" : null;
    }

    /// <summary>The intended form a misspelling row names in <c>intended=X | evidence</c>, or null when none is well formed.</summary>
    public static string? IntendedForm(LedgerRow row)
    {
        if (row.Evidence is null || !row.Evidence.StartsWith(IntendedPrefix, StringComparison.Ordinal)) return null;
        var form = row.Evidence[IntendedPrefix.Length..];
        var bar = form.IndexOf(" | ", StringComparison.Ordinal);
        if (bar >= 0) form = form[..bar];
        return form.Length > 0 && form.Trim() == form ? form : null;
    }

    public static CoverageDecision Decide(JoinedType type, TypeCheck? check)
    {
        var row = type.Row;
        check ??= TypeCheck.Unmeasured;
        var usable = check.Completeness != CheckCompleteness.Unmeasured;
        var complete = usable && check.Completeness == CheckCompleteness.Complete;
        var present = usable && check.ProvedPresent;
        var reasons = new List<string>();
        if (type.Missing) reasons.Add("ledger-row-missing");
        if (type.DuplicateRows.Count > 0) reasons.Add("duplicate-normalized-key");
        if (type.RevisionIncompatible) reasons.Add("incompatible-revision");
        if (type.ConflictingTokens is not null) reasons.Add("conflicting-weight");
        if (check.Completeness == CheckCompleteness.Unmeasured) reasons.Add("check-unmeasured");

        var protectedReadings = row?.ExpectedReadings.Select(item => item.Canonical).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var claimsReadings = row is { State: LedgerState.Expected or LedgerState.Lost };
        if (claimsReadings && protectedReadings.Length == 0) reasons.Add("expected-readings-empty");
        // Only an explicit produced set proves absence; a null set (Readings not read) proves nothing.
        var produced = check.ProducedReadings?.Select(ReadingProjection.SenseFree).ToHashSet(StringComparer.Ordinal);
        var identity = complete && produced is not null;
        var missing = identity ? protectedReadings.Where(reading => !produced!.Contains(ReadingProjection.SenseFree(reading))).ToArray() : [];
        var comparisonUnmeasured = protectedReadings.Length > 0 && !identity;
        var dispositionKind = row is null ? null : DispositionKind(row);
        var mechanism = row?.State is LedgerState.Open or LedgerState.Lost ? row.Class ?? Unclassified : Unclassified;

        CoverageDecision Make(int rule, ReportState? state, StateFreshness freshness, OpenKind open = OpenKind.None,
            string? kind = null, string[]? lost = null) => new(state, freshness, rule, open,
                state is ReportState.Open or ReportState.Lost ? mechanism : null, kind, lost ?? [],
                comparisonUnmeasured, present, reasons);

        if (missing.Length > 0) return Make(1, ReportState.Lost, StateFreshness.Current, OpenKind.Lost, lost: missing);
        var recovered = identity && protectedReadings.Length > 0;
        if (row is { State: LedgerState.Lost } && protectedReadings.Length > 0 && !recovered)
        {
            // A Lost word that parses again names no Reading set, so it is unverified, not recovered.
            if (present) return Make(2, ReportState.Unverified, StateFreshness.Current);
            return Make(2, ReportState.Lost, check.Stopped ? StateFreshness.Current : StateFreshness.Stale, OpenKind.Lost);
        }
        // A store disposition is a linguist's decision, so it is current with no check.
        if (type.FromStore && dispositionKind is not null)
        {
            reasons.Add("store-disposition");
            return Make(3, ReportState.Disposition, StateFreshness.Current, kind: dispositionKind);
        }
        if ((complete || present) && dispositionKind is not null)
            return Make(3, ReportState.Disposition, StateFreshness.Current, kind: dispositionKind);
        if (present && protectedReadings.Length > 0) return Make(4, ReportState.Expected, StateFreshness.Current);
        if (complete && present && check.AllProducedWrong) return Make(5, ReportState.Open, StateFreshness.Current, OpenKind.WrongOnly);
        if (present) return Make(6, ReportState.Unverified, StateFreshness.Current);
        if (complete) return Make(7, ReportState.Open, StateFreshness.Current, OpenKind.NoAnalysis);

        if (row is null) return Make(8, null, StateFreshness.Unavailable);
        if (check.Failed)
        {
            reasons.Add("parse-failed");
            // The batch never answered this word, so nothing is known of it; a ledger disposition still stands.
            return dispositionKind is not null
                ? Make(8, ReportState.Disposition, StateFreshness.Current, kind: dispositionKind)
                : Make(8, ReportState.Failed, StateFreshness.Current);
        }
        if (check.Stopped)
        {
            reasons.Add("parse-stopped");
            // The search ended at its limit with no analysis: a ledger disposition still stands, anything else is Open.
            return dispositionKind is not null
                ? Make(8, ReportState.Disposition, StateFreshness.Current, kind: dispositionKind)
                : Make(8, ReportState.Open, StateFreshness.Current, OpenKind.ParseStopped);
        }
        if (row.State == LedgerState.Disposition && dispositionKind is null)
        {
            reasons.Add("unsupported-disposition");
            return Make(8, ReportState.Open, StateFreshness.Stale, OpenKind.UnsupportedDisposition);
        }
        var prior = row.State switch
        {
            LedgerState.Expected => ReportState.Expected, LedgerState.Unverified => ReportState.Unverified,
            LedgerState.Disposition => ReportState.Disposition, LedgerState.Open => ReportState.Open, _ => ReportState.Lost,
        };
        return Make(8, prior, StateFreshness.Stale, prior == ReportState.Open ? OpenKind.Carried : prior == ReportState.Lost ? OpenKind.Lost : OpenKind.None,
            prior == ReportState.Disposition ? dispositionKind : null);
    }
}
