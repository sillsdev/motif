# Label an issue

Puts one or more labels on an issue.

## Example

```text
motif issue label add BI-12 area:noun,tier:small --project <fwdata>
```

A label is a free token without spaces or commas; there is no list to define it in.

Agents (MCP and `--autonomous`) must add `--interpretation <text>`: one line on how they read the request and what they did. It is kept as a dated note on the issue and a call without it is refused with `issue.interpretation-required`. A person's CLI call needs none.

## Related commands

- [List issues](cmd:issue%20list) and [show one](cmd:issue%20show).
