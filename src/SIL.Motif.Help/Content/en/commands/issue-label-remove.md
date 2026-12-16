# Unlabel an issue

Takes one or more labels off an issue.

## Example

```text
motif issue label remove BI-12 tier:small --project <fwdata>
```

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).
