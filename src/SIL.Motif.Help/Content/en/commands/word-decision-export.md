# Export word decisions to a file

`word-decision export <file.jsonl> --from store` writes the standing dispositions and word opinions of Motif's store in the format [word-decision import](cmd:word-decision%20import) reads, so a person can review them before they go into the project.

## Example

```text
motif word-decision export decisions.jsonl --project <fwdata> --from store
```

Each row keeps its date and reason. A reason is exported word for word, so it should hold no names. A row is a person's only when the store records a person. A row recorded under a name is exported as an agent's, and the name is not written, because Motif cannot tell whether a person made it and the file may be published. Names and loans are exported so they can be read, and an import lists them as not a decision. Ended rows are counted and not written.

## Sentences

A row gets a sentence only where it cannot show another reading than the row's: a row without a reading, or a word with one decided reading that is also the only reading its stored parse gives and the only one a person approved in FieldWorks. The row then has `source`, `sentence`, `place` and `"picked": true`: the first sentence of 3 to 30 words that holds the word in that form, else the first of any length, from the Scripture and corpus Sources in the Source list's order. A Removed Source is not read. Other rows stay bare and are counted as "no sentence"; give their Source with `--source` on import. A sentence does not replace one a row already has in the project.
