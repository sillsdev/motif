# Trial and gate

1. Cheap check of one word: `motif explain --word <word> --project <p>.fwdata --max-paths 16 [--at <proposalId>]` shows where a
   failed parse stops. MCP `motif_explain` (default). For the first failing constraint against the morphs you
   expected: `motif explain --word <word> --project <p>.fwdata --expect <morphs>`; the same MCP tool.
2. `motif dry-run --project <p>.fwdata <proposalId> --wait`. Read the effects and any refusal before going on.
   MCP `motif_dry_run` (default).
3. `motif trial --project <p>.fwdata <proposalId> --wait` measures the Proposal's Affected Set and a seeded canary;
   `--scope all` measures the whole corpus. MCP `motif_trial` (default). Refused with `baseline.missing`:
   `motif baseline capture --project <p>.fwdata`, then run the Trial again.
4. Read the report with `motif proposal trial --project <p>.fwdata <proposalId>` (an 8 KB summary: red flags,
   Incomplete evidence, limitations, named losses). No red flags means only not bad, never good. An incomplete
   search is not a rejection. `--out <file.jsonl>` writes every list and word to a file; `--limit` sizes the summary lists.
   For the whole change in one page (grammar change, words gained, lost and changed, parser work, warnings) run `motif proposal report --project <p>.fwdata <proposalId>`; `--words N` caps the lists, `--parsimony` adds the Parsimony section.
5. Page failures and retained cases, unchanged ones included: `motif query readings --project <p>.fwdata --in trial:<jobId> --at trial:<jobId> --vs baseline` for Reading changes (`--out <dir> --format manifests` writes the four manifest files);
   `motif difference produce --project <p>.fwdata --proposal <id> --text <guid>` against FieldWorks decisions.
   MCP `motif_proposal_trial` (default). Trace a lost word with `motif explain --project <p>.fwdata --word <word> --at <proposalId> --vs baseline` only when it would help, and
   keep that diagnostic apart from batch evidence.
6. Measure a word list against the Baseline: `motif assess <p>.fwdata --words work.tsv`. MCP `motif_assess` (default).
7. Parse gates and corpus counts (MCP `motif_query` with `from: "words"`): `motif query words --in corpus:<words.tsv> --group parse.state
   --at file:<p>.fwdata --project <p>.fwdata`.
