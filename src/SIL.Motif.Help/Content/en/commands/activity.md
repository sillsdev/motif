# Summarize agent activity

`activity` reads Motif's call log and reports how its tools were used: the calls by tool, how many came back as errors, the refusals by code, and how often the agent followed the advice it was given. It also splits the calls by lane and surface, shows the time span, finds repeated calls, and lists what was never called.

Motif writes the call log by itself, one file a day under its worker root in a `calls` folder (see `MOTIF_CALL_LOG`). Pass one day file or the folder with `--log`. The files stay on your machine, and `activity` only reads them. Nothing is sent anywhere.

## When to use it

Use it after an agent session to see where the agent was refused and whether it acted on each response's next step. "Followed" means the call used the tool the previous response's next step named; its arguments are not compared. The first call of a session counts as neither followed nor ignored.

## Example

```powershell
motif activity --log "$HOME\.local\share\SIL\Motif\calls" --json
```

## What it prints

The response counts all calls, the calls that came back as errors, calls per tool, refusals per refusal code, and the calls that followed or ignored the previous next step. It also reports:

- Per lane: calls per tool, the share of calls with no lane, and the surface (`cli`, `mcp`, `window`) of each call.
- Span: the first and last call time.
- Repeats: for each lane and tool, the calls that repeated an argument set the lane had already used, how many carried `cursor`, `page` or `offset`, and the repeats per lane and UTC hour. Two calls match when their logged argument hashes match, so a log written without values still shows repeats.
- Never called: released catalog verbs, and tools of the default MCP profile, that no call in the log names.

A line that is not a log entry is skipped. When the file or folder is missing or unreadable, the command refuses.

The MCP tool `motif_activity` takes `log` and returns the same summary; without `log` it summarizes the calls of the running session, with its Proposals and jobs.

## Paging

A page holds as many rows, counted across the by-tool, refusal, lane, session, profile, surface, lane-tool and repeat-hour tables, then the repeats, then the never-called verbs and tools, in that order (the call totals stay whole) as fit the 8 KB read budget, or exactly `--limit` (from 1 to 200) when given. `total` says how many there are, and `nextCursor` (human output: `--cursor`) continues the read; pass it back unchanged.

A lane whose tool table alone would pass 8 KB keeps its busiest tools (most calls first); `notShown.byLaneTool` counts the tools left out and `nextStep` names the read (`--limit 1`, which is never cut) that returns them all.
