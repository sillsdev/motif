# Trial and gate

1. Cheap check of one word: `motif explain --word <word> --project <p>.fwdata --max-paths 16 [--at <proposalId>]` shows where a
   failed parse stops. MCP `motif_explain` (default). For the first failing constraint against the morphs you
   expected: `motif explain --word <word> --project <p>.fwdata --expect <morphs>`; the same MCP tool.
2. `motif dry-run --project <p>.fwdata <proposalId> --wait`. Read the effects and any refusal before going on.
   MCP `motif_dry_run` (default).
3. `motif trial --project <p>.fwdata <proposalId> --words work.tsv --wait` with representative positive words
   and, when available, attested negatives. MCP `motif_trial` (default). Refused with `baseline.missing`:
   `motif baseline capture --project <p>.fwdata`, then run the Trial again.
4. Read the report with `motif proposal trial --project <p>.fwdata <proposalId> --detail failures`: red flags,
   Incomplete evidence, limitations, named losses. No red flags means only not bad, never good. An incomplete
   search is not a rejection. Page with `--cursor` and `--limit`.
5. Page failures and retained cases, unchanged ones included: `motif proposal trial delta` for Reading changes;
   `motif difference produce --project <p>.fwdata --proposal <id> --text <guid>` against FieldWorks decisions, then
   `motif difference show`. MCP `motif_trial` with action `read` (default). Request a case trace only when it would help, and
   keep that diagnostic apart from batch evidence.
6. Measure a word list against the Baseline: `motif assess <p>.fwdata --words work.tsv`. MCP `motif_assess` (default).
7. Parse gates and corpus counts (MCP `motif_query_corpus_forms`): `motif query --corpus <words.tsv> forms --group-by parse.state --sum tokens
   --grammar <p>.fwdata --project <p>.fwdata`.
