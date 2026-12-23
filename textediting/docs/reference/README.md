# Reference

How SIL.TextEditing works, for developers who host it or change it. What is planned is in the README's [Roadmap](../../README.md#roadmap). The formats it reads and writes are in
[docs/formats](../formats/README.md); the decisions behind it are in [docs/adr](../adr).

| Page | What it covers |
|---|---|
| [Projects and tests](projects.md) | Every project in detail, the test projects, the build environment, record export and import. |
| [The run model](run-model.md) | `Run`, `Paragraph`, `RunList`, the property bag, change notices, threading, work counters. |
| [The LCModel adapter](lcmodel.md) | `TsStringConversion`. |
| [The Markdown library](markdown.md) | Integrating `MarkdownConverter` and record files: host interfaces, robustness, AOT, net48 binding redirects, tests. |
