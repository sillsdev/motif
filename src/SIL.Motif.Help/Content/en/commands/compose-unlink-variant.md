# Unlink a variant

Remove an existing variant reference (`LexEntryRef` with `RefType=0`) from its entry, or remove one component from a multi-component variant reference.

```sh
motif compose-unlink-variant --project language.fwdata --draft my-draft \
  --intent '{"target":"<variant-reference-id>","expectedComponents":[]}'
```

To remove a specific target from a single- or multi-component variant reference, pass `component` (and optionally `expectedComponents` to guard against drift):

```sh
motif compose-unlink-variant --project language.fwdata --draft my-draft \
  --intent '{"target":"<variant-reference-id>","component":"<old-main-entry-or-sense-id>","expectedComponents":["<old-main-entry-or-sense-id>"]}'
```

- `target` is required and must be a variant reference owned by an entry.
- `component` is optional. When provided on a multi-component reference, only that component is removed; when provided on a single-component reference, it is checked against the reference before deleting the reference. Omit it to delete the whole reference (including empty variant references with no components).
- `expectedComponents` is optional and asserts the reference's current component ids in order (use `[]` to assert an empty variant reference).
- `allowSenseless` is optional (default `false`). Removing a variant reference that would leave its owning entry with neither a sense nor any remaining variant or complex-form link is refused with `variant.unlink-leaves-senseless` unless `allowSenseless` is `true`.

To repoint an existing variant reference to another main entry or sense, use [Link a variant](cmd:compose-link-variant). The CLI and MCP both stage a Draft; MCP cannot Apply it.
