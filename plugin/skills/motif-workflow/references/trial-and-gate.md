# Trial and gate

1. Cheap check of one word: `motif explain --word <word> --project <p>.fwdata --max-paths 16 [--at <proposalId>]` shows where a
   failed parse stops. MCP `motif_explain` (default). For the first failing constraint against the morphs you
   expected: `motif explain --word <word> --project <p>.fwdata --expect <morphs>`; the same MCP tool.
2. `motif dry-run --project <p>.fwdata <proposalId>`. Read the effects and any refusal before going on.
   MCP `motif_dry_run` (default).
3. `motif trial --project <p>.fwdata <proposalId>` runs until it ends and measures the Proposal's Affected Set and a seeded canary, or the whole
   corpus when the project's figures say finding the set costs more than it saves (`screen-skipped:cost`);
   `--scope affected` always finds the set and `--scope all` measures the whole corpus. MCP `motif_trial` (default). Refused with `baseline.missing`:
   `motif baseline capture --project <p>.fwdata`, then run the Trial again.
4. Read the report with `motif proposal trial --project <p>.fwdata <proposalId>`. As text it is one page: what needs a
   decision, then what the change does; give a linguist that page as it is, and write no script to re-count it.
   `Nothing needs you.` means `apply` run by you now would pass its checks; any other heading is not ready to Apply.
   Other new second readings appear before second readings that split a listed word (`splitListedWords`); accept the
   splits-a-listed-word group together with `--expect-split-listed "<reason>"` (MCP `expect_split_listed`) after checking them.
   When a Proposal removes an entry/sense or drops a gloss part, `changes` includes an informational line (and the full report carries `meaningLosses`) naming affected words across Texts and `dictionary examples`, marking `nowhereElse` words where no surviving reading supplies that gloss part; it never gates Trial or Apply.
   `--json` adds it as `page` to an 8 KB summary (red flags, Incomplete evidence, limitations, named losses). No red flags means only not bad, never good. An incomplete
   search is not a rejection. `--out <file.jsonl>` writes every list and word to a file; `--limit` sizes the summary lists.
5. Page failures and retained cases, unchanged ones included: `motif query readings --project <p>.fwdata --in trial:<jobId> --at trial:<jobId> --vs baseline` for Reading changes.
   MCP `motif_proposal_trial` (default). Trace a lost word with `motif explain --project <p>.fwdata --word <word> --at <proposalId> --vs baseline` only when it would help, and
   keep that diagnostic apart from batch evidence.
6. Measure a word list against the Baseline: `motif assess <p>.fwdata --words work.tsv`. MCP `motif_assess` (default).
7. Parse gates and corpus counts (MCP `motif_query` with `from: "words"`): `motif query words --in corpus:<words.tsv> --group parse.state
   --at file:<p>.fwdata --project <p>.fwdata`.
