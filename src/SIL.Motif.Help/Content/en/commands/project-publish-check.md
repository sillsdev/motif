# Check a copy before publishing

`project publish-check` reads a project file and reports which issues it holds, and whether any holds more than number, title, status and description.

```text
motif project publish-check --project <fwdata> [--json]
```

A copy made by `project publish` without `--keep-label` holds 0 issues. A record is an issue when it has any Motif issue field or the type `Motif issue`; the result also counts those without a number. It lists at most 50 issues, those holding other fields first, with titles cut at 80 characters. It refuses with `project.publish-unsafe` when the issue fields are declared incompatibly or twice. It does not read the sentences, Guide or other records for issue text that a person copied there.

The command is not an MCP tool.
