# 0042. Typed sources are items of a Guide Sources list, and a section cites one by link

**Status:** Accepted, 2026-12-05. Second slice of the Guide work in #1275 (issue #1280); the shape follows the plan on #1275 and the earlier expected-ambiguity evidence design, whose commands required a typed source.

A Guide section should name what it rests on: a published grammar, a dictionary, a corpus, an outside analyser, an article or a person. FieldWorks has no bibliography type, and a custom field cannot be added to a possibility item from the FLEx interface (ADR 0003 D1), so the source is data the project can already hold.

## Decisions

### D1. A source is an item of the "Guide Sources" list

The list is a custom possibility list named `Guide Sources`, unowned, made with the properties FieldWorks gives a list made in Tools, Configure, Custom Lists (the same as the Guide list). The kind is the parent item (Published grammar, Dictionary, Corpus, Morphological analyser, Article, Person); the source is a child of its kind, named by its title. The item's Discussion is a fenced `motif-source` block, one paragraph per line: `version`, `by`, `class` (`agent` or `person`), `at` (UTC) and the typed fields that were given, `author`, `citation`, `edition`, `url`, `repo`, `revision`, `license`. No field is invented: every part is a list, an item, a name or a Discussion that FieldWorks already has. Authors are kept as an `author:` line, not as researcher records, so the slice writes no object FLEx has to merge beyond the item.

The kind decides what is required: an analyser needs `repo` and `revision` so it can be run again; a grammar, dictionary, corpus or article needs a citation or a URL; a person needs a citation.

### D2. A section cites a source by a linked citation line

Applying `guide source link` appends one paragraph to the section's Discussion, `Source: <link>, at: <locator>`. The link is the `silfw://` run FieldWorks stores for an item of a custom list, the same structure `GdrEvidenceReader.HasTypedSource` reads. No other paragraph is touched. The locator is per citation, so it lives on this line and not on the source.

### D3. One operation writes a source; only it may change one

`guide/source/create` makes the list and the kind item when the project lacks them (every object gets a random guid, as FieldWorks gives a new list and item; the list's guid is chosen when the change is staged and kept in its payload as `listEntity`, so Trial and Apply make the same list, and a Draft staged without one is refused, with a message to remove it and stage it again, when the list has to be made; an existing kind item of that name is used instead) and the source with its block. Every other operation that resolves a target in the list, or the list itself, is refused with "is a Guide source": name and abbreviation writes, text and custom-field writes, unused-object deletes and the list's own creates. A citation is an ordinary Discussion edit and is not guarded, because it links to a source that exists and fabricates none. Each route has a test.

### D4. The index is derived, per Baseline

`guide source list` scans the Baseline's list and the Guide's links. No Motif table or cache holds a source, so a deleted and rebuilt store lists the same sources and citations.

### D5. Agents stage, people apply

`guide source add` and `link` are Draft-class: an agent may stage them, a person applies them. A source records what a section rests on and approves no word. The recorded `class` and `by` come from the caller identity at staging, never from an argument, and are attribution, not proof ([ADR 0044](0044-an-ambiguity-pattern-is-a-guide-item-with-one-child-item-per-concurrent-form.md) D11).

## Consequences

- The list has a random guid, as every list and item FieldWorks creates does; nothing in it is derived from its name or content. Two clones that each create a list make two lists, because identity-by-name would make Send/Receive merge their kind items into one list's subtree and lose one side's sources. FieldWorks does not require list names to be unique, so after Send/Receive the project holds several lists named `Guide Sources`. Every reader reads all of them, merged, and each response carries a warning that names each extra list's guid and how to merge it in FieldWorks. New sources go to the canonical list: the earliest `DateCreated`, ties by guid ordinal, the same in every clone.
- The same rule holds at Apply: the writer picks the canonical list when it runs, so a list that arrived between staging and Apply does not refuse the write.
- Authors are an `author:` text line, not FLEx Researchers (CmPerson), so the slice writes no object beyond the item. This deviates from the issue text, which names Researchers. A `person` source is cited by its `citation` text, so it is not joined to a Researcher.
- A source made by hand in FieldWorks has no block. It is listed with a problem and still counts as typed for the evidence commands, which only ask for the link.
- The gate warning for a section without a typed source (open question 1 on #1275) is a later slice; the evidence commands already refuse such a section.
