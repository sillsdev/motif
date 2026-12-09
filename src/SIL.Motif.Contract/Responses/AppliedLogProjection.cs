using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>One row of the <c>log</c> report — a successfully-parsed applied-change-log entry.</summary>
public sealed record AppliedLogEntryView(
    string ProposalId, string TimestampUtc, string User, string IntentDigest, string Description,
    string Mode = "person");

/// <summary>
/// The <c>log</c> report: every Motif entry recorded in one project's applied-change log, in
/// timestamp order, plus any entry that failed to parse.
/// </summary>
public sealed record AppliedLogProjection(
    string ProjectPath,
    int EntryCount,
    IReadOnlyList<AppliedLogEntryView> Entries,
    IReadOnlyList<string> Diagnostics)
{
    /// <summary>The cursor that starts the next page of entries; null at the end or when this is not a page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end or when not set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The file holding the entries, when <c>out</c> asked for one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public AppliedLogProjection WithNextStep(Func<string, string> step) => NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>One page of the entries from <paramref name="offset"/>; <see cref="EntryCount"/> still says how many the log holds.</summary>
    public AppliedLogProjection Window(int offset, int limit) => this with
    {
        Entries = ResultPaging.Window(Entries, offset, limit),
        NextCursor = ResultPaging.NextCursor(offset, Math.Min(limit, Math.Max(0, Entries.Count - offset)), Entries.Count),
    };
}
