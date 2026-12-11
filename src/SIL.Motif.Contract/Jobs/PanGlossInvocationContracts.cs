using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Jobs;

/// <summary>One file a PanGloss run read: where it was, how big, and its SHA-256 so the exact input can be told from a later one.</summary>
/// <param name="Path">The file's full path when the run started.</param>
/// <param name="Bytes">The file's size when the run started.</param>
/// <param name="Sha256">The file's SHA-256 as <c>sha256:</c> followed by lower-case hex, or null when it was too large to digest (see <see cref="Bytes"/>).</param>
public sealed record PanGlossInvocationInput(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("sha256"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256);

/// <summary>What Motif recorded about one <c>pangloss</c> process it ran, so a slow or wrong run can be reproduced.</summary>
/// <param name="Sequence">The record's place in its scope's file, from 0 for the oldest.</param>
/// <param name="Label">The work the run was for, such as <c>affected-before</c>.</param>
/// <param name="Subcommand">The PanGloss subcommand, such as <c>screen</c>, <c>batch</c> or <c>parse</c>.</param>
/// <param name="Argv">The executable then each argument, one item each, exactly as started (long items are shortened).</param>
/// <param name="WorkingDirectory">The directory the process started in.</param>
/// <param name="Inputs">Every existing file the arguments named, with size and digest, taken before the process started.</param>
/// <param name="PanGlossVersion">The executable's version, or null when it could not be read.</param>
/// <param name="StartedUtc">When Motif started the run, ISO 8601.</param>
/// <param name="WallSeconds">Wall time from the start of the launch to its end.</param>
/// <param name="ExitCode">The process's exit code, or null when it never ran to an exit.</param>
/// <param name="Status">completed, refused, incomplete, unavailable, timed-out, memory-limit or cancelled.</param>
/// <param name="StopReason">deadline (the wall-clock cap killed it), cap (the memory ceiling stopped it), failure (it refused or did not finish), cancelled, or null for a completed run.</param>
/// <param name="Detail">One sentence from the outcome for a run that did not complete; null otherwise.</param>
/// <param name="KeptScratch">The scratch folder the caller kept for hand-off, or null when it was not kept.</param>
/// <param name="ServeProcessId">For a request a resident <c>serve</c> process answered (subcommand <c>serve-request</c>), the operating-system id of that process, so the request can be tied to the <c>serve</c> start record; null for a process run.</param>
public sealed record PanGlossInvocation(
    [property: JsonPropertyName("sequence")] int Sequence,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("subcommand")] string Subcommand,
    [property: JsonPropertyName("argv")] IReadOnlyList<string> Argv,
    [property: JsonPropertyName("workingDirectory")] string WorkingDirectory,
    [property: JsonPropertyName("inputs")] IReadOnlyList<PanGlossInvocationInput> Inputs,
    [property: JsonPropertyName("panGlossVersion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PanGlossVersion,
    [property: JsonPropertyName("startedUtc")] string StartedUtc,
    [property: JsonPropertyName("wallSeconds")] double WallSeconds,
    [property: JsonPropertyName("exitCode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ExitCode,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("stopReason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StopReason,
    [property: JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail,
    [property: JsonPropertyName("keptScratch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? KeptScratch,
    [property: JsonPropertyName("serveProcessId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ServeProcessId = null);

/// <summary>One bounded page of a scope's PanGloss run records.</summary>
/// <param name="Scope">The job id the records belong to, or <c>unscoped</c> for runs made outside a job.</param>
/// <param name="Total">How many records the scope holds.</param>
/// <param name="Items">This page's records, newest first; the page stops before the reply passes its byte budget.</param>
/// <param name="NextCursor">The cursor that reads the next page, or null at the end.</param>
/// <param name="Dropped">How many records the scope lost beyond <paramref name="Total"/>: the oldest ones pushed out by the 200-record cap, and any batch that could not be written; 0 (omitted) when none, so a total is not mistaken for the number of requests made.</param>
public sealed record PanGlossInvocationPage(
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("items")] IReadOnlyList<PanGlossInvocation> Items,
    [property: JsonPropertyName("nextCursor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor,
    [property: JsonPropertyName("dropped"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Dropped = 0);
