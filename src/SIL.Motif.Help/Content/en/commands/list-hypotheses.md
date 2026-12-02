# List the hypotheses

`list hypotheses` lists hypotheses in id order with their tests, Proposals, Guide link and graded numbers, or shows one by id.

## Example

```text
motif list hypotheses --project <fwdata> --status passed
motif list hypotheses --project <fwdata> --id H-12 --json
```

Pages are `--limit` at a time (1 to 200, default 50). `--id` shows one hypothesis in full.

## Related commands

- [Check a change's neighbours](cmd:hypothesis%20neighbours) is the check that runs before any new object.

The MCP tool `motif_list_hypotheses` takes `status`, `id`, `cursor` and `limit` and returns the `--json` document.
