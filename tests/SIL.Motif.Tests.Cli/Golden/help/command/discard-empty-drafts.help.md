# Discard empty drafts

`discard-empty-drafts` removes every Draft that was never finalized and holds no changes, such as the ones a failed compose leaves after a `new`. A Draft with changes, the pending changes and any Draft that was finalized or reopened are left alone. A Draft with a Rationale or Comments, or one that cannot be discarded, is kept and listed with the reason.

Over MCP a caller may discard only a Draft it created; another caller's Draft is refused with `proposal.not-yours`, naming its creator.

## Example

```text
motif discard-empty-drafts --project <fwdata> --prefix probe-
```

## Related commands

- [Discard a Draft](cmd:discard-draft) deletes one named Draft.
