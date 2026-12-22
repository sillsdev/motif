# Inspect a job

`jobs show` reads the stored status of one durable job for a project.

## When to use it

Use this after a command returns a job id, or when a job appears in the queue. A job can represent a Dry Run, Trial, or Parsimony measurement; its status shows where that work is in its lifecycle.

## Example

```powershell
motif jobs show <jobId> --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
```

## What it prints

Human output shows the job kind, status, attempt number, update time, queue order, and the stage a Parsimony job is in when available. JSON returns the structured status, cancellation and failure details, queue order, Trial word progress, and the Parsimony stage (`stageProgress`) when available.

## The PanGloss runs a job made

Motif records the `pangloss` processes it starts through its runner (the parse index's `import` and `batch` runs among them), plus the `--describe` runs and the start of each resident `serve` process, and each request such a process answers (try-word, forms explain, phonology matching: subcommand `serve-request`, label `warm-parse`, `warm-generate`, `warm-effects`, `warm-match` or `warm-inventory`; one input `request:<op>` with the request line's `bytes` and `sha256`, never its text; `wallSeconds`, `status`, `stopReason` and `serveProcessId`, the id the `serve` start record also carries), so a slow or wrong run can be reproduced after the job. `jobs show <jobId> --invocations` adds `panGlossInvocations`: `total`, `dropped` (shown only when above 0: the records lost to the 200-record cap or to a failed write, so `total` is not the number of requests made), a page of `items` (newest first) and `nextCursor`. Each item has the `label` of the work, the `subcommand` (`screen`, `batch`, `parse` and the rest), `argv` (the executable then each argument, with home directories and project names exactly as run), `workingDirectory`, `inputs` (every existing file the arguments named, with `bytes` and `sha256`, taken before the process started; a file over 256 MB has no digest), `panGlossVersion`, `startedUtc`, `wallSeconds`, `exitCode`, `status` (`completed`, `failed` (a serve request that threw), `refused`, `incomplete`, `unavailable`, `timed-out`, `memory-limit` or `cancelled`), `stopReason` (`deadline` when the wall-clock cap killed it, `cap` when the memory ceiling stopped it, `failure`, `cancelled`) and `keptScratch`. A request is queued and written in the background in batches, so a record can appear a moment after its reply. A job keeps its newest 200 records and loses them when the job is purged. `--limit` (1 to 200) sets the page size; without it the page stops before the reply passes 8 KB, and `--cursor` reads the next page.

Runs made outside any job, such as the Affected screen a query runs itself, are filed under the job id `unscoped`: `jobs show unscoped --invocations --project <fwdata>`. Set `MOTIF_KEEP_AFFECTED_SCREEN=1` to keep each Affected screen's scratch folder (words, queries, rows, summaries) instead of deleting it; the folder path is the run's `keptScratch`, so the exact inputs can be handed to PanGloss. The MCP `motif_job` tool takes `invocations`, `limit` and `cursor` the same way.

## A job whose runner stopped

A job a runner claimed keeps a lease that the runner renews. If the lease runs out, the runner stopped and nothing is working on the job. JSON then adds `"claimLost": true` and a `warnings` entry with the code `job.claim-lost`; human output prints the same note. When the job was parked waiting for something that now exists, the status shown is `queued`, the status the next runner gives it, and the warning names the stored status. A job a runner parked on purpose, such as `waiting-for-project-host`, is not claimed, so it shows its stored status and no warning. `claimLost` and `warnings` are left out when the claim is fine.

The CLI starts a runner from `jobs show` when the job is queued or its claim was lost, so the job moves without another command. The MCP `motif_job` tool only reports; it does not start a runner.

## Related commands

- [List queued jobs](cmd:jobs%20list) finds jobs across Known projects.
- [Read job Assessments](cmd:jobs%20assessments) lists results from a completed job.
