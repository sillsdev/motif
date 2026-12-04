# Call-log practice

## When it is required

The call-log step is proportional to the change:

- **Required:** a new verb or tool, a retirement, a profile change. It is the first line of the PR description.
- **Not required:** a refusal wording tweak, a Help fix, a golden regeneration, a bug fix that adds no surface.

## What to ask the log

Run the usage and misuse queries in [docs/call-log.md](../../../../docs/call-log.md), or
`motif activity --log <calls folder>` for a quick count, over the lane's MOTIF_CALL_LOG folder or the default
one (paths below). Ask:

- Which surface do the lanes use (CLI, MCP, window)? A tool nobody can reach is not evidence of use.
- Is that what the skills prescribe? A verb in a skill that is never called, or a verb called thousands
  of times that no skill names, means the skill or the verb is wrong.
- Which calls repeat with the same arguments, page in a loop, or end in `user_error`? Fix the verb
  (one call that returns the whole answer, a `next` on the refusal) before adding another.
- Are lane scripts doing work a verb should do? Count lane `*.py` files that read the corpus or the
  store; each cluster is a candidate verb.

Cite the numbers (calls, misuse %, refusal codes, the date range) in the PR. Re-run the same query
after the lanes switch to the build and put the delta on the issue. An absent log (`lane=unknown`, no
`MOTIF_LANE`, zero calls on a surface) is itself a finding: fix the tag first.

## The log

The call log records which interfaces are actually called, and how well. The reference is
[docs/call-log.md](../../../../docs/call-log.md); the writer is `src/SIL.Motif.Host/CallLog.cs`.
Do not restate fields here; read that file.

## What writes it

Every surface writes: each CLI invocation, each MCP tool call, and each window action (argument
names only). One JSON line per call, in a shard under `<worker root>/calls/`, named
`calls-YYYY-MM-DD-<pid>.jsonl` (one file per UTC day and process). Query with the glob `calls-*.jsonl`.
Normally the folder is `~/.local/share/SIL/Motif/calls/`.

## Settings and tags

| Variable | Use |
|---|---|
| `MOTIF_CALL_LOG` | a folder to write in, `off` to write nothing, `full` to also record argument values (never for real grammar work) |
| `MOTIF_LANE` | the lane that made the call; `unknown` when unset |
| `MOTIF_AGENT` | the agent that made the call; `unknown` when unset |
| `MOTIF_SESSION` | session id for CLI calls, since each CLI call is its own process; MCP uses one id per server |

The herdr lane launcher exports the lane and agent tags. When you run a rig or a test by hand, set
them so your calls do not read `unknown`.

## Outcome classes

`outcome` is one of `ok`, `user_error`, `refused`, `internal_error`, `transient`, derived from the
refusal reason. A bot's mistake is `user_error`; a policy gate is `refused`; a Motif bug is
`internal_error`.

## Queries

Run the DuckDB queries in docs/call-log.md: usage per lane and tool, error classes by tool, and the
misuse rate per lane. `motif activity --log <file or calls folder>` reads the same files and gives the per-lane, repeat, never-called and time-span views.

## The evidence rule

Adding or keeping a default-profile tool needs call-log evidence after the first week: its call
count, its misuse rate and whether agents followed its `next`. A tool with no calls in a week of
real lane work is a retirement candidate ([retiring.md](retiring.md)). The log is local and its
`argHash` is guessable for low-entropy values, so never paste raw lines outside the team; share
aggregates.
