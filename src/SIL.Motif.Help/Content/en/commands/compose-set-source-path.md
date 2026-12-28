# Set or clear a Source's path

Stage where a corpus, word-list or non-word Source keeps its material. A relative path is read from the project's corpora folder and travels with the project. An absolute path works on this machine only. An empty string clears the stored path, so it is not published with the project.

```sh
motif compose-set-source-path --project language.fwdata --draft pending --intent '{"source":"STORIES","path":"stories"}'
```

A removed Source keeps its path until you clear it. An Active Source with no path cannot be read, so finalize refuses a Draft that leaves one: give it a new path, or set it Removed with [Remove or restore a Source](cmd:compose-set-source-status) in the same Draft. A Paratext Source stores no path in the project; use `source set-folder`.

The old path can still be in Motif's store, restore points and Baseline copies. Publish the project file, not those folders.
