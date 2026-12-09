# Build a hypothesis working set

Run `motif workset build --project <fwdata> --hypothesis <H-n>` to get the words one hypothesis is tested on, in four labelled parts, so a Trial or Assessment runs on a few hundred types instead of a hand-built list or the whole corpus. The MCP tool `motif_workset_build` takes `project`, `hypothesis_id`, `max`, `sanity` and `seed`. It reads the hypothesis ledger and a saved copy of the project and never writes either.

The parts fill in this order:

1. **cluster**: the forms the hypothesis predicts, as recorded in the ledger. The part says how many are word types of the Texts.
2. **negatives**: the controls. Each predicted form has its gained letters swapped for one of up to five control letters of the same class (vowel or consonant, then the same place or manner, then the most frequent in the Texts). A swap that is itself a word of the Texts is evidence, not a control, and is left out.
3. **siblings**: Texts words that share a stem with a cluster word, or share its two-letter ending, found with the same engine as `group`.
4. **sanity**: a sample of word types whose parse state is parsed (a parse exists and none is approved), picked by a seed so the same hypothesis gives the same sample.

The cluster and the negatives are never dropped. The siblings and the sanity sample are trimmed to fit `--max`; the siblings take what is left after the sanity sample is set aside, so a large sibling pool cannot empty it. When anything is trimmed, or the cluster and negatives alone exceed the cap, the result has `capped: true`, the `shortfall` (the siblings and sanity words left out), each part's `trimmed` count and a note. Nothing is dropped silently.

- `--max N` is the most words in the set, 1 to 5000; the default is 500.
- `--sanity N` is the sanity sample size, 0 to 1000; the default is 100.
- `--seed N` picks the sanity sample. The default is a stable hash of the hypothesis id, so one hypothesis gives one set.
- `--out <words.tsv>` writes the words, one per line in UTF-8, which `trial --words` and `assess --words` read.
- `--json` returns `{hypothesis_id, parts: [{name, count, source, trimmed}], total, capped, shortfall, seed, notes, words}`; the text output is one line per part.

An unknown hypothesis refuses with `hypothesis.not-found`; a cap or sample size out of range refuses with `workset.request-invalid`.

This command does not yet add the words a Proposal's change touches (#385); those join the set in a later slice, and a set built now does not contain them.

## Example

```text
motif workset build --project <fwdata> --hypothesis H-3 --out words.tsv
motif trial --project <fwdata> <id> --words words.tsv
```

## Related commands

- [Group words by stem](cmd:group) is the engine behind the siblings.
- [List the hypotheses](cmd:list%20hypotheses) shows the ids and their predicted forms.

An agent (MCP, or the CLI with `--autonomous`) may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`), the `motif-out` folder of the system temp folder or the project's trial-exports folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. An existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`). A person at the CLI may write anywhere.
