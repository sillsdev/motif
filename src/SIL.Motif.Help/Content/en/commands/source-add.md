# Add a Source

`source add` stages a new Source in the pending changes. Every corpus is a Source: a Paratext project, a folder of plain-text or JSONL Documents, a word list or a list of non-words. `--kind` is `paratext` (the default), `corpus`, `word-list` or `non-word`.

- A Paratext Source needs `--name`, `--versification` and `--context`. With `--folder` its folder is recorded on this machine at once, because it never reaches the project.
- Any other Source needs `--name` and `--path`, the folder or file of its material relative to the project's `corpora` folder. `--origin` and `--licence` are optional. `--filter` is refused with `source.filter-not-applied`: reads do not apply a Source's filter yet, and a filter that is stored but ignored would mislead; narrow a read with `--where`.
- An absolute `--path` is allowed and makes a machine-local Source: it is not copied with the project and every other machine needs the same path. The result carries the diagnostic `source.machine-local-path`. To make a Source travel, copy the file into `corpora` and pass the relative path. A read that finds a Source's file missing is refused with `source.file-missing`, whose facts are `sourceId`, `path` and `machineLocal`.
- A corpus Source also takes the provenance flags `--uri`, `--tokeniser`, `--tokeniser-version`, `--tokeniser-notes`, `--may-derive`, `--may-redistribute`, `--may-use-commercially`, `--requires-attribution` and `--licence-basis`. They are kept in the Source's corpus sidecar, and an unknown permission stays unknown.

- A corpus Source also takes `--bundle <bundle.json>`, the bundle a fetching tool writes. Its Documents and provenance are taken in, and the bundle's corpus id must be the Source id (a bundle for another corpus is refused as `corpus.bundle-invalid`). Each Document keeps its own licence. Give `--path` too: it is the Source's file or folder.

Add `--apply` to apply every pending change straight after staging. If that Apply is refused, the command takes back what it staged and says so; changes staged earlier stay. The refusal's `staged` fact says what is left: `none`, `left` (its change is still staged because the pending changes held more than it staged; `remove-operations --draft pending-changes` takes it out) or `unknown` (the store could not be read). A Proposal that only registers or edits Sources needs no Trial, even in Autonomous mode ([`apply --proposal`](cmd:apply%20--proposal) lists every such Proposal). The first Apply that needs them adds the Source's custom fields to the project.

## Example

```text
motif source add --project Koro.fwdata WEB --name "World English Bible" --versification English --context MAT-JHN --folder /data/Paratext/WEB --apply
motif source add --project Koro.fwdata stories --name "Folktales" --kind corpus --path stories --origin "Published folktales" --licence CC-BY-4.0 --apply
motif source add --project Koro.fwdata stories --name "Folktales" --kind corpus --path stories --bundle ./handoff/bundle.json --apply
```

## Related commands

- [Read the Sources](cmd:source%20list) shows the result once it is applied.
- [Apply the pending changes](cmd:apply%20--all-pending) writes the staged change to the project.
