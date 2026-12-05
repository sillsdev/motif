# Stage a typed source

`guide source add --project <fwdata> --kind <grammar|dictionary|corpus|analyser|article|person> --title <text> [--citation <text>] [--url <url>] [--repo <url>] [--revision <rev>] [--author <text>] [--edition <text>] [--license <text>] [--draft <name>]` stages a source a Guide section can rest on. It is a Draft change; nothing reaches the FieldWorks project until a person applies the Draft, and it approves nothing.

The source is an item of the project's "Guide Sources" list in FieldWorks, under the item for its kind (Published grammar, Dictionary, Corpus, Morphological analyser, Article, Person). One operation also makes the list and the kind item when the project lacks them. The item's Discussion holds a fenced `motif-source` block with the fields, who staged it as a person or an agent, and when. FieldWorks owns it, so a deleted and rebuilt Motif store lists the same sources.

- An analyser needs `--repo` and `--revision`, so the exact analyser can be run again (`guide-source.field-missing`).
- A grammar, dictionary, corpus or article needs `--citation` or `--url`; a person needs `--citation`.
- A title is one line of at most 200 characters, a field one line of at most 500 (`guide-source.invalid`).
- A source of the same kind and title already in the Baseline or the pending changes is refused (`guide-source.exists`); cite that one.
- `--kind` must be one of the six (`guide-source.kind-unknown`).

```text
motif guide source add --kind grammar --title "A Grammar of Koro" --citation "Smith 1998, 2nd ed." --project Koro.fwdata
motif guide source add --kind analyser --title "Koro finite-state analyser" --repo https://example.org/koro-fst --revision 4f2a9c1 --project Koro.fwdata
```

After Apply, run `baseline capture --project <fwdata>`: `guide source list` reads the Baseline. Cite the source from a section with `guide source link`.
