# Stage expected-ambiguity evidence

`wordform expect stage <form>... --guide <GDR-n>[,<GDR-n>...] --project <fwdata> [--note <text>] [--dry-run] [--draft <name>]` says that these words legitimately have more than one Reading, and which Grammar Guide sections say so. It stages the evidence as a Draft change; nothing reaches the FieldWorks project until a person applies the Draft, and it approves no word.

The evidence lives in FieldWorks, beside the section that says so. Applying the Draft adds one evidence sub-item under the first cited section: an item of the Guide whose text is a fenced `motif-evidence` block listing the words, who staged them, as a person or an agent, and when. The words and the sections in it are `silfw://` links, so FieldWorks follows them. The section's own text is never changed, and the sub-item is not a Guide section: `guide list`, `guide show` and the sync check do not show it.

- Every call cites at least one section with `--guide` (`evidence.guide-missing`). A section that does not exist is refused (`evidence.guide-unresolved`).
- A section needs a typed source, a link to an item of the "Guide Sources" list, or it is refused (`evidence.source-missing`).
- A word that already has the same evidence is reported `unchanged`. A word that already has other evidence gets a newer batch; the older row stays, as superseded, until someone clears it.
- `--note` is one line of at most 500 characters. A form with a line break, tab or `|` is refused (`evidence.form-invalid`).
- The recorded `by` is plain text attribution, not proof of who staged the words: a hand edit, a merge or a caller that names itself differently changes it. Nothing, a later gate included, may treat it as evidence of authorship.
- `--dry-run` reports what would be staged and writes nothing.

```text
motif wordform expect stage kitabu vitabu --guide GDR-12 --project Koro.fwdata
motif wordform expect stage mtoto --guide GDR-12,GDR-14 --note "two readings by design" --dry-run --project Koro.fwdata
```

The `--json` answer carries `staged`, `unchanged`, `refused`, `batches` (the sub-items the Draft creates), `refusals` and `draftName`. After Apply, run `baseline capture --project <fwdata>`: `wordform expect list` and `show` read the Baseline.
