# Clear word type dispositions

`wordform undispose` stages word-level withdrawal paragraphs into a Draft's Decisions Text so the word types you name are analysed like any other word again once the Draft is applied. Earlier Notes stay in the type's history.

## Example

```text
motif wordform undispose okay --project <fwdata> --draft decisions --reason "attested as a vernacular word"
```

`--draft <name>` is required. `--source <id>` names the Source whose Decisions Text receives the withdrawals; left out, it uses `project` (`Motif · Decisions · project`). A type that has no standing disposition is reported as `not-recorded` and left alone. `--by <name>` sets whether the Note names an agent or a person; over MCP the tool `motif_wordform_undispose` (`draft_name`, `forms`, `reason`, `source`) always records the Motif assistant as the recorder. A person's withdrawal also takes back an agent's earlier decision. See the earlier Notes of a type with [disposition show](cmd:disposition%20show).

## Related commands

- [Give word types a disposition](cmd:wordform%20dispose) stages one.
