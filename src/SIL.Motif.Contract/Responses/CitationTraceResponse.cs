using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// The <c>citations</c> report: every operation of every Applied Proposal in the project, with the source it cites,
/// so a grammar built from published descriptions can show where each change came from.
/// </summary>
/// <param name="AppliedProposals">How many Applied Proposals the report read.</param>
/// <param name="Operations">How many operations those Proposals hold.</param>
/// <param name="Cited">How many of those operations cite a source.</param>
/// <param name="Rows">One row per operation, or per uncited operation when only those were asked for.</param>
public sealed record CitationTraceResponse(
    int AppliedProposals,
    int Operations,
    int Cited,
    IReadOnlyList<CitedOperationRow> Rows)
{
    /// <summary>How many rows the report holds when <see cref="Rows"/> is one page of it; null when the answer is whole.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Total { get; init; }

    /// <summary>The cursor that starts the next page of rows; null at the end or when this is not a page.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }

    /// <summary>The command that reads the next page with the caller's own flags; null at the end or when not set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextStep { get; init; }

    /// <summary>The file holding the rows, when <c>out</c> asked for one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutReceipt? Out { get; init; }

    /// <summary>This page with the command for the next one, built from its cursor; unchanged at the end.</summary>
    public CitationTraceResponse WithNextStep(Func<string, string> step) => NextCursor is { } next ? this with { NextStep = step(next) } : this;

    /// <summary>One page of the rows from <paramref name="offset"/>; the total still says how many the report holds.</summary>
    public CitationTraceResponse Window(int offset, int limit) => this with
    {
        Rows = ResultPaging.Window(Rows, offset, limit),
        Total = Total ?? Rows.Count,
        NextCursor = ResultPaging.NextCursor(offset, Math.Min(limit, Math.Max(0, Rows.Count - offset)), Rows.Count),
    };
}

/// <summary>One Applied operation and the source it cites.</summary>
/// <param name="ProposalId">The Applied Proposal holding the operation.</param>
/// <param name="Label">The Proposal's short description, when it has one.</param>
/// <param name="OperationId">The operation's identity within the Proposal.</param>
/// <param name="Kind">The operation kind.</param>
/// <param name="Target">The existing entity the operation changed, when it has a target.</param>
/// <param name="EntityId">The entity the operation created, when it created one.</param>
/// <param name="Citation">The source the operation cites, or <c>null</c> when it cites none.</param>
public sealed record CitedOperationRow(
    string ProposalId,
    string? Label,
    string OperationId,
    string Kind,
    string? Target,
    string? EntityId,
    CitationView? Citation);
