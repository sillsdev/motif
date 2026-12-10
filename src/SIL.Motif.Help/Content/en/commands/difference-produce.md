# Compare a Trial with decisions

`difference produce` compares what the parser did with a [Trial](term:trial) against the decisions FieldWorks already records for one Text: approved and disapproved analyses, and words marked as misspelled. It saves the result, so later reads do not depend on the Trial's working files.

Pass the Proposal with `--proposal`, the Text with `--text` and, optionally, a specific completed Trial with `--job`. Without `--job` the newest completed Trial is used. The command reads stored evidence only; it does not run the parser. If the project was captured again after the Trial, it refuses with `difference.baseline-changed` because the recorded decisions may no longer be the ones the Trial was measured against. Trial the Proposal again.

Each listed word is a short row: the word, its places in the Text, its state before and after, what changed and its categories; a source-validated row names at most 3 evidence items and counts the rest in `evidenceNotShown`. With no `--limit` a page holds as many rows as fit the 8 KB read budget after the summary and says how many words match; `nextCursor` (`--cursor`) pages to every word once. A `--limit` given is exact and is not fitted to the budget. A cursor names the Difference it came from: once the Difference was made again (a newer Trial, a changed Baseline) a cursor from the old one is refused with `difference.superseded`; read again without `--cursor`.

`--word <word>` returns that one word in full instead: its parse facts, which analyses it gained and lost, and its places in the Text a page at a time, without the summary. When the facts would not fit the 8 KB budget, each list is cut and `detailNotShown` counts the items left out by list; the places page with `--cursor`. A word the Difference does not hold is refused with `difference.word-not-found`; read without `--word` to list the words.

The summary names the first 5 saved Differences of the Proposal and the first 5 unreadable ones. `savedNext` says when more are left; `--saved` lists every saved Difference of the Proposal instead of the words, a page at a time with `--cursor`. The MCP tool `motif_difference_produce` takes the same `cursor`, `limit`, `word` and `saved`.

Each word is placed in one state before and after the Proposal: no parse, parse without an approved match, approved match with alternatives, or one approved match. A word with no approved decision shows only how its parses changed. Words that gained, lost or changed readings, or that gained a misspelling or a disapproved reading, are listed as could be bad. Words that gained an approved match or lost a disapproved or misspelled parse are listed as improved. These are advice: they never decide whether a Proposal can be applied.

Every word is counted, but only words that changed or fall in a category are saved as rows, and each before and after pair, category and limitation keeps its best 100 words, those with the most places in the Text first and the spelling breaking a tie. Each saved word keeps at most 10 of its places, the first in reading order; the word's count of places is always the whole Text's. A word that did not change and is in no category is counted and not listed, so the saved comparison stays a few megabytes however long the Text is. `proposal trial` says how many words are counted but not listed.

By default the decisions are the ones people made in FieldWorks. With `--reference source-validated` the parses are read instead against the decisions a named program staged from cited sources through Applied Proposals. They are not a person's decisions, and the summary says so. If staged agents disagree about an analysis, the word is marked `conflicting-decisions` and neither opinion counts as approved. A typo or ill-formed record makes a word form count as incorrect for this reference only; a person's spelling decision is never changed. Each listed word names the evidence tier and agent behind it; `evidence show` gives the full record. A Proposal keeps one comparison per Text and reference, so a comparison against each sits beside the other; producing again replaces only the one for the same Text and reference.

Only Applied Proposals count; the compared Proposal's own staged decisions never do. An Applied Proposal that cannot be read is named in a warning and left out, and the rest still count. The MCP tool `motif_difference_produce` takes the same `reference` argument.

A token in the Text is counted as unmatched, never guessed, when it cannot be tied to exactly one measured word.

Running the command again for the same Trial, Text and reference returns the saved one, unless the saved word rows can no longer be read, in which case it makes the comparison again; a different Trial replaces it, and comparisons for other Texts or the other reference are left alone. The saved summary names the parser, grammar, Selection and tokeniser of both sides, so it stays readable after the Assessments behind it are removed. A parser or tokeniser that differs between the two sides is shown as a warning, not a refusal.

Once the Proposal is applied, rejected, withdrawn, superseded or deferred, the word list is deleted and only the small summary stays. For an applied, rejected, withdrawn or superseded Proposal the command then returns the saved summary, and refuses with `difference.proposal-decided` if there is none for that Trial. A deferred Proposal is set aside rather than decided, so the command makes the comparison again, which brings its words back until the Proposal next changes status.

```powershell
motif difference produce --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --proposal <proposalId> --text <textGuid> --json
```
