# The call log

Motif keeps a small log of the commands and tools that were called on your computer. It helps you see which tools an assistant used and where it was refused. The log stays on your machine. Motif does not send it anywhere.

## What it records

Every command line call, every MCP tool call and every window action adds one line. The line holds the time, the command or tool name, the names and sizes of its arguments, a short hash of them, how the call ended and how long it took. It does not hold the values you typed. A short hash of a one-word value can be guessed, so do not share the files outside your team.

Motif writes one file per day and process under `calls` in the Motif worker root. On Windows the worker root defaults to `%LOCALAPPDATA%\SIL\Motif`. Motif deletes files older than 30 days. A failed write never fails or slows the call it records.

## Change where it goes, or turn it off

Set the `MOTIF_CALL_LOG` environment variable:

| Value | Effect |
|---|---|
| unset | Write the daily files under the worker root. |
| a folder path | Write the files there. |
| `off` | Write nothing. |
| `full` | Also record argument values. Do not use it with real grammar work. |

`MOTIF_LANE` and `MOTIF_AGENT` name who made the calls. `MOTIF_SESSION` names a session; when it is unset, command line calls started by one parent process share a derived session. `activity` also splits the calls by lane, surface, profile and session, and says how many have no lane.

## Read it

[`activity`](cmd:activity) summarizes the log: the calls by tool, how many failed, the refusals by code, how often an agent followed the advice it was given, the time span, repeated calls per lane and hour, and the verbs and default tools nobody called. Give it one day file or the `calls` folder with `--log`.

```powershell
motif activity --log "$env:LOCALAPPDATA\SIL\Motif\calls" --json
```
