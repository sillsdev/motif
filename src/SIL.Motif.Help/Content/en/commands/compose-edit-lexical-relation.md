# Add or remove a lexical relation

Add or remove a lexical relation link (`ILexReference`) between two lexical entries or senses under an existing lexical relation type (`ILexRefType`, such as Synonym, Antonym, Compare, or Part-Whole).

```sh
motif compose-edit-lexical-relation --project language.fwdata --draft my-draft \
  --intent '{"action":"add","relationType":"<type-id>","from":"<entry-or-sense-id>","to":"<entry-or-sense-id>"}'
```

List available relation types and existing links before editing:

```sh
motif query lexical-relation-types --project language.fwdata
motif query lexical-relations --project language.fwdata --where "targets has <entry-or-sense-id>"
```

- `action` is required: `add` or `remove`.
- `relationType` is required and must be an `ILexRefType` under the project's lexical references list (`LexDb.References`).
- `from` and `to` are required and must be distinct existing lexical entries or senses compatible with the relation type's mapping type (sense-only, entry-only, or entry-or-sense).
- Symmetric types (collections and symmetric pairs) treat `(from, to)` and `(to, from)` as the same link; directed types (asymmetric pairs, trees, unidirectional links, and sequences) treat order as significant.
- `add` refuses duplicates with `lexical-relation.already-exists` and creates a two-target `ILexReference`.
- `remove` deletes a matching two-target `ILexReference`, or removes `to` from a multi-target `ILexReference`; if no matching relation exists it refuses with `lexical-relation.not-found`.

Lexical relations are parse-neutral metadata and do not require a parser Trial. The CLI and MCP both stage a Draft; MCP cannot Apply it.
