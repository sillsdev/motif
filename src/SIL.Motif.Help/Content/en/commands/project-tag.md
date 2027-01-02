# Read a project tag

Read the tag Motif stores for this project on this machine. For a project without a tag, Motif uses its vernacular language code when that code is available. If the code is already used, Motif uses the folder name (lowercased, other characters turned into '-', cut to 10 characters, and numbered when that clashes). If a valid folder name is also already taken, Motif uses the language code numbered (such as `swh-2`, `swh-3`).

```text
motif project tag --project <fwdata>
```

Use `--json` to receive the tag as structured output. If Motif cannot choose a valid, unused tag, choose one with `project tag --set`. Any tag must start with a lowercase letter, use only lowercase letters, digits and `-`, and be at most 10 characters long.
