# List issues

Lists the issues of the project, with each one's state: Open (and Draft or Proposed while a linked Proposal says so), Done, Answered or Dropped, and under each the Proposals that resolve it.

## Example

```text
motif issue list --project <fwdata> --open --label area:noun
motif issue list --project <fwdata> --found-during BI-7 --open --json
motif issue list --project <fwdata> --needs-decision owner
```

Filters combine: --open or --closed, --outcome done|answered|dropped, --question, --needs-decision [ROLE], --stage draft|proposed, --label, --parent, --blocked, --blocked-by and --found-during. A parent shows how many of its issues are done, such as `3 of 20 done`. A project that holds a damaged issue (a repeated number, a parent that is missing) lists it with a warning that says what to fix in FieldWorks.

With `--open` the issue with the largest size comes first; issues with no size come last, shown as `size none` (`"size": null`), never as 0. Each size says whether it was given by hand, counted, or read from a `size:<n>` label (`sizeFrom`), and a counted one names its corpus (`sizeCorpus`). An explicit size always takes precedence over a `size:<n>` label. Without `--open` the issues keep their place in the tree.

`--group-by <label-prefix>`, such as `layer:`, counts the matches per label. `--without-finalize-filed` leaves out the issues that `finalize` filed by itself (`filedBy` is `finalize` on those).

With `--json`, `issue list` and `issue show` give everything needed to show a plan without reading the records: `number`, `recordId`, `title`, `status`, `parent`, `position`, `size`, `sizeFrom`, `sizeCorpus`, `rollup`, `intent` (FieldWorks Markdown), `labels`, `links`, `closingNote`, `filedBy`, `comments` and `findings`.

The page holds as many issues as fit the 8 KB read budget, at least one. `total` says how many match and, when more remain, `nextCursor` says where to read on; follow it until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page (MCP `limit` and `cursor`). A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).
