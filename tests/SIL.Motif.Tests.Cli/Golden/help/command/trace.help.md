# Trace a word

`trace` runs PanGloss for one word against the project's current Baseline and reads the diagnostic shown by Why This Analysis?. Add `--proposal <id>` to trace the grammar after that Proposal: its Trial copy when the latest Trial is current for the Proposal as it is now, otherwise a scratch build of the Proposal on a copy of the Baseline. The output says which, labels the trace `after Proposal <id>`, and shows the Baseline analyses of the same word beside it. It never shows Baseline evidence in place of the after state: when the after state cannot be built, it refuses. It does not change the project or store a new Assessment. The trace runs under a parser work limit: the frozen limit of that Trial when you give `--proposal`, otherwise the limit a Trial would freeze now (a saved Default Selection's or scope's limit when it differs from the default of 20,000,000, then the project's `[parser] work-limit`, then the default). The response says which limit it used in `workLimitUsed`. A trace stops a word at the parser work limit, so a word that once traced to completion can now say "work limit reached" (used 100% of the work limit). Work is shown only as a percentage of the limit, never as a count. To trace it further, raise the limit with `[parser] work-limit` in the project's `motif.toml` (see [Show the project configuration](cmd:config%20show)).

## Trace a word now

```powershell
motif trace --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --word mirusi
```

Add `--json` to get the typed response, including the shared `reading` and the diagnostic's recorded provenance. A clean process exit does not establish that the parser's work limit or time safety net was not reached; when the diagnostic cannot report that, completion is unknown.

If the project has no Baseline, capture one with `motif baseline capture --project <fwdata>` before tracing. Trace uses that saved grammar; it does not inspect unsaved FieldWorks changes.

For an unparsed word, text output names the shape whose recorded lexical lookup found no root and explains recorded refusal codes. A stem that reaches an unapplied required template has a different reason from an attempt that builds the wrong surface. A recorded code can be explained without an owner's detailed explanation; absent details remain unavailable. A trace without recorded reasons says so, and an unfinished search cannot establish that the word has no analysis.

When Motif captures a trace, `hostCapture.lexiconEntryCount` records the number of lexical entries in the exact Baseline or Trial copy used. A completed trace with an empty lexicon names that fact and the word, instead of guessing which affix or spelling is wrong. A missing count is unknown. Saved traces retain this count and their recorded reasons without opening the current project.

## Trace a Trial report case

A report-bound trace selects an exact case and side: `motif proposal trial --project <fwdata> <proposalId> --report <reportId> --case <caseKey> --trace --side after`. Motif uses the recorded parser, grammar and limits or explains that the exact inputs are unavailable. The diagnostic has its own identity and completion; it does not alter the batch report.

## Read a saved trace

```powershell
motif trace --load "C:\Temp\mirusi.trace.json"
```

`--load` reads the saved PanGloss diagnostic without opening a project or running a parser. It uses the same reader as a live trace, so the returned word, analyses, attempts, and recorded tree share one interpretation. Why This Analysis? translates the recorded refusal code into a sentence while retaining the code and the original evidence. A rule or required feature is named only when recorded; neighboring events do not establish which rule caused a failure. The window folds forward building events into Plain and keeps the full parser order in Expert.

## Related commands

- [Load a saved trace](cmd:trace%20--load) reads a diagnostic without a parser.
- [Measure a Selection](cmd:assess) records parse results for chosen words.
- [Why a word lost a Reading](cmd:proposal%20why-lost) compares one word's trace at the Baseline and on a Proposal's Trial copy.
