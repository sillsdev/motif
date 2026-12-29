# Make several issue changes at once

Each write of an issue loads and saves the whole project, which takes a while on a large one. When you have several changes to make, put them in one file: the project is loaded once and saved once. It is for changes you are making now, not for importing an old export.

## Example

```text
motif issue batch --project <fwdata> --file changes.jsonl --interpretation "Filed the plan for the noun classes."
```

```json
{"verb": "add", "title": "Noun classes", "ref": "epic"}
{"verb": "add", "title": "Class 1 prefix", "parent": "@epic", "label": ["layer:morphology"]}
{"verb": "comment", "issue": "BI-4", "text": "Covered by the new epic."}
{"verb": "close", "issue": "BI-5", "drop": "Replaced.", "superseded-by": "@epic"}
```

The file holds one JSON object per line. `verb` is `add`, `edit`, `comment`, `close`, `label-add`, `label-remove`, `link` or `unlink`, and the other keys are that command's options under their own names, without `--project`; `issue` names the issue the command takes first, and `label` holds the labels of `label-add` and `label-remove`. A switch such as `done` is `true`. A list is a JSON list or text with commas. Over MCP, `changes` is the same objects in an array.

A later line can use an issue an earlier line added: by its `number` when the line gave one, or by the name its `ref` gave it, written `@name`. The answer gives the BI-n number of each line.

Every line follows the rules of its command, including that an agent changes only its own issues. A line's `interpretation` and `person` win over the ones given to the whole file.

One refused line writes nothing. The refusal `issue.batch-refused` names each refused line, its issue and why. `--dry-run` checks every line and saves nothing; the numbers it shows are the ones a write made then would give.
