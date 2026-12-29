# Import word decisions from a file

`word-decision import <file.jsonl>` writes decisions about words into the project: a reading is right or wrong, a word is misspelled, foreign, an abbreviation, a numeral or not a word, or a reading is withdrawn. Each decision is a paragraph in the Text "Motif · Decisions · <Source>", with a tag on the word, a Note that says who decided, and for a reading the decider's approval or disapproval of the analysis.

## Example

```text
motif word-decision import decisions.jsonl --project <fwdata> --source GEN
motif word-decision import decisions.jsonl --project <fwdata> --source GEN --draft decisions
```

Without `--draft` it only says what each row comes to, and writes nothing to the project or Motif's store. With `--draft` it adds the operations to that Draft. Then it is a change like any other: give it a Rationale and a Black record (`proposal black <draft> --not-applicable word-decision`), finalize it, Dry Run it and apply it.

## The file

One JSON object a line, UTF-8, at most 50,000 rows or 20 MB.

- `kind`: `right-reading`, `wrong-reading`, `misspelled`, `foreign-word`, `abbreviation`, `numeral`, `non-word` or `withdrawn`. Rows of kind `name`, `loan`, `doubtful`, `duplicate` or `sense` are listed as not a decision.
- `word`, `by` (`agent` or `person`) and `when` (ISO-8601 with `Z` or an offset) are required.
- `reading`: `[{"form":id,"msa":id,"inflType":id,"guessed":text}]`, required for a right or wrong reading. An id that is not in the project is never guessed.
- `sentence` (the decision is written in it, else as the bare word), `occurrence` (from 0), `picked` (Motif chose the sentence, the decider did not read it; one FieldWorks splits into words differently is left out and counted), `place`, `intended`, `reason`, `source`, `id`.

Without an `id`, a decision is told apart by its kind, word, reading, intended form, decider and time. The same decision with another sentence, place or reason is already there. An `id` belongs to one word, decision and decider: given to two rows of a file about different ones it refuses both, and a row taking the `id` of an applied decision about another is refused and needs a new one.

A `reason` is written into the project word for word, so it should hold no names.

## Sources

Every row must name a Source in the project's Source list, in its own `source` or with `--source`. A text kept back for testing must not be registered as a Source or used for decisions.

One file may hold rows of several Sources. A row that names its own `source` and is not `picked` gets a paragraph in that Source. Any other row is already there when a decision Text of any Source records the same kind, word, reading, intended form, decider and time. A decider still has one approval or disapproval per analysis: when Sources differ, the newest row sets it, at one time the later row, and the older rows are listed with "another Source decided differently".

## Who decided

A person's rows are taken only when a person runs the command; from an agent they are held and listed. An agent's decision never becomes a person's, and never replaces a person's.

## Changed and deleted

What a person changed in FieldWorks is left as it is. A decision Text taken out of the Genre "Motif" still counts as recorded, and an import that would write into it is refused (`text.motif-genre-missing`). A paragraph a person removed is not written again. If a whole decision Text was deleted, Motif knows that only from the Proposals its store still holds: with an empty store the decisions are written again. Removing a line from the file takes back no decision that was already written. To withdraw a right or wrong reading, import a `withdrawn` row for the word and reading; do not delete the Text. To withdraw another kind, delete its tag or paragraph in FieldWorks, and set a misspelled word's spelling status back there.

## Output

The counts, then the first 50 rows that are not written or have something to say. `--report <file.jsonl>` writes one line per row to a new file; a file that is already there is refused. `--strict` stages nothing when any row is refused or held. The command exits 2 when a row is refused.

## Related commands

- [Export word decisions to a file](cmd:word-decision%20export) writes what Motif's store holds in this format.
