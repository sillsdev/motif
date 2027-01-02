# Change an issue

Changes an issue's title, intent, scope, rung, size, parent or place among its siblings. `--intent` replaces the whole intent, so text a person added in FieldWorks goes with it.

## Example

```text
motif issue edit BI-12 --project <fwdata> --title "Plural -ti after vowel stems" --parent BI-3 --at 2
```

`--size <n>` gives the running words the change affects. `--count-size` counts them again from the issue's word set or words, as `issue add` does, and is refused with `issue.invalid` when they cannot be counted. `--clear-size` removes the stored size, source and corpus. A size is not counted again by itself, so it stays as it was when the corpus changes.

`--rung-tried 1,2` records the lower rungs of the mechanism ladder that were tried. An issue that `finalize` filed by itself carries the mark `filedBy: finalize`, which lets a published list leave it out; the mark stays through edits until you clear it with `--clear-filed-by`.

An issue cannot become part of itself or of anything below it. Positions are whole numbers; --at renumbers only the siblings that must move, and an agent's is refused with `issue.not-yours` when one of those is not an issue it created. An agent may change only the issues it created, and is refused with `issue.not-yours` for others; it may still add a note with `issue comment`. An agent's `--intent` is refused the same way when the issue already has intent text, because it cannot tell a person's additions from its own; add a note instead.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none. An MCP caller's identity includes its session, so an agent in a new session is refused `issue.not-yours` on issues it filed in an earlier one.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).
